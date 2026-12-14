// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc;
using Excalibur.Cdc.SqlServer;
using Excalibur.Data;
using Excalibur.Domain;

using Microsoft.Extensions.Logging.Abstractions;
using System.Threading.Channels;
using Polly;

namespace Excalibur.Data.Tests.SqlServer.Cdc;

[Trait("Category", "Unit")]
[Trait("Component", "Data.SqlServer")]
[Trait("Pattern", "CDC")]
public sealed class CdcBackfillCutoverShould
{
    [Fact]
    public async Task UseTheOperationIdentityForDedupeAsWellAsCheckpoints()
    {
        var (manager, _, _, options) = Create();
        var filter = new RecordingFilter();
        var policy = A.Fake<IDataAccessPolicyFactory>();
        A.CallTo(() => policy.GetComprehensivePolicy()).Returns(Policy.NoOpAsync());
        var applier = new CdcChangeApplier(options, policy, manager, new OrderedEventProcessor(),
            NullLogger.Instance, null, filter);
        var channel = Channel.CreateUnbounded<DataChangeEvent>();
        channel.Writer.TryWrite(new DataChangeEvent
        {
            TableName = "dbo_items", Lsn = [5], SeqVal = [1], CommitTime = DateTime.UtcNow,
            ChangeType = DataChangeType.Insert, Changes = [],
        });
        channel.Writer.Complete();
        await applier.ConsumerLoopAsync(channel.Reader, (_, _) => Task.CompletedTask,
            static () => false, static () => false, static () => true, CancellationToken.None);
        var identity = new CdcConsumerIdentity(Cutover(options).CheckpointIdentifier, options.DatabaseName);
        filter.Probed.ShouldBe([identity]);
        filter.Marked.ShouldBe([identity]);
    }

    private sealed class RecordingFilter : ICdcIdempotencyFilter
    {
        internal List<CdcConsumerIdentity> Probed { get; } = [];
        internal List<CdcConsumerIdentity> Marked { get; } = [];
        public Task<bool> IsProcessedAsync(string tableName, byte[] lsn, byte[] seqVal,
            CdcConsumerIdentity consumer, CancellationToken cancellationToken)
        {
            Probed.Add(consumer);
            return Task.FromResult(false);
        }
        public Task MarkProcessedAsync(string tableName, byte[] lsn, byte[] seqVal,
            CdcConsumerIdentity consumer, CancellationToken cancellationToken)
        {
            Marked.Add(consumer);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StartAtTheCutoverWithoutWritingADeliveryCheckpoint()
    {
        var (manager, _, state, options) = Create();
        await manager.InitializeTrackingAsync(CancellationToken.None);
        manager.GetTracking("dbo_items")!.Lsn.ShouldBe(new byte[] { 4 });
        A.CallTo(() => state.GetLastProcessedPositionAsync(Cutover(options).CheckpointIdentifier, "source", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => state.UpdateLastProcessedPositionAsync(A<string>._, A<string>._, A<string>._,
            A<byte[]>._, A<byte[]?>._, A<DateTime?>._, A<long?>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ResumeDeliveredProgressWhenTheOriginalFenceHasExpired()
    {
        var (manager, repository, state, _) = Create();
        A.CallTo(() => repository.GetMinPositionAsync("dbo_items", A<CancellationToken>._)).Returns(new byte[] { 6 });
        A.CallTo(() => state.GetLastProcessedPositionAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Returns(new[] { new CdcProcessingState { TableName = "dbo_items", LastProcessedLsn = [7], LastProcessedSequenceValue = [3] } });
        await manager.InitializeTrackingAsync(CancellationToken.None);
        manager.GetTracking("dbo_items")!.Lsn.ShouldBe(new byte[] { 7 });
        manager.GetTracking("dbo_items")!.SequenceValue.ShouldBe(new byte[] { 3 });
    }

    [Fact]
    public async Task RejectExpiredHistoryDespiteAnOrdinaryFallbackPolicy()
    {
        var (manager, repository, _, _) = Create();
        A.CallTo(() => repository.GetMinPositionAsync("dbo_items", A<CancellationToken>._)).Returns(new byte[] { 6 });
        await Should.ThrowAsync<SqlServerCdcStalePositionException>(() => manager.InitializeTrackingAsync(CancellationToken.None));
        manager.GetTracking("dbo_items").ShouldBeNull();
    }

    [Fact]
    public async Task RefuseAnUnavailableSourceWindowForAnInitializedOperation()
    {
        var (manager, repository, _, _) = Create();
        A.CallTo(() => repository.GetMaxPositionAsync(A<CancellationToken>._)).Returns(new byte[10]);
        await Should.ThrowAsync<InvalidOperationException>(() => manager.InitializeTrackingAsync(CancellationToken.None));
        manager.TrackingCount.ShouldBe(0);
    }

    [Fact]
    public async Task WriteOnlyTheOperationCheckpointNamespace()
    {
        var (manager, _, state, options) = Create();
        await manager.UpdateTableLastProcessedAsync("dbo_items", [7], [3], null, CancellationToken.None);
        A.CallTo(() => state.UpdateLastProcessedPositionAsync(Cutover(options).CheckpointIdentifier, "source", "dbo_items",
            A<byte[]>._, A<byte[]?>._, null, null, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public void KeepDifferentOperationsAndLegacyProgressSeparate()
    {
        var (_, _, _, first) = Create();
        var (_, _, _, second) = Create();
        Cutover(first).CheckpointIdentifier.ShouldNotBe(Cutover(second).CheckpointIdentifier);
        Cutover(first).CheckpointIdentifier.ShouldNotBe(first.DatabaseConnectionIdentifier);
        var legacy = new DatabaseOptions("source", Cutover(first).CheckpointIdentifier, "state");
        Should.Throw<ArgumentException>(() => DatabaseOptionsSnapshot.Capture(legacy));
    }

    [Fact]
    public void RejectChangedSourceAndCaptureSetBeforePolling()
    {
        var (_, _, _, options) = Create();
        options.DatabaseName = "different";
        Should.Throw<InvalidOperationException>(() => DatabaseOptionsSnapshot.Capture(options));
        options.DatabaseName = "source";
        options.Tables.Add(new CdcTableConfig { TableName = "dbo.other", CaptureInstance = "dbo_other" });
        Should.Throw<InvalidOperationException>(() => DatabaseOptionsSnapshot.Capture(options));
    }

    [Fact]
    public void SnapshotAnImmutableFenceAndDisableRecoveryReset()
    {
        var (_, _, _, options) = Create();
        var snapshot = DatabaseOptionsSnapshot.Capture(options);
        Cutover(options).InitialPosition[0] = 9;
        snapshot.Cutover!.InitialPosition.ShouldBe(new byte[] { 4 });
        snapshot.RecoveryOptions!.RecoveryStrategy.ShouldBe(StalePositionRecoveryStrategy.Throw);
        options.UseCutover(new SqlServerCdcCutover(new BackfillWindow(Guid.NewGuid(), DateTimeOffset.UtcNow),
            options.DatabaseConnectionIdentifier, options.DatabaseName, "dbo_items", "UTC", [8]));
        snapshot.Cutover.InitialPosition.ShouldBe(new byte[] { 4 });
    }

    [Fact]
    public void PreserveTheAttachedCutoverWhenReplacementValidationFails()
    {
        var (_, _, _, options) = Create();
        var original = Cutover(options);
        var other = new SqlServerCdcCutover(original.Window, "other-source", options.DatabaseName,
            "dbo_items", "UTC", [9]);
        Should.Throw<InvalidOperationException>(() => options.UseCutover(other));
        Cutover(options).ShouldBeSameAs(original);
        Should.Throw<ArgumentNullException>(() => options.UseCutover(null!));
        Cutover(options).ShouldBeSameAs(original);
    }

    private static SqlServerCdcCutover Cutover(DatabaseOptions options) => ((ISqlServerCdcCutoverOptions)options).GetCutover()!;

    [Fact]
    public void NormalizeAndValidateTheHistoricalWindow()
    {
        var cutoff = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(3));
        var window = new BackfillWindow(Guid.NewGuid(), cutoff, cutoff.AddDays(-7));
        window.CutoffUtc.Offset.ShouldBe(TimeSpan.Zero);
        window.CutoffUtc.ShouldBe(cutoff);
        Should.Throw<ArgumentException>(() => new BackfillWindow(Guid.Empty, cutoff));
        Should.Throw<ArgumentOutOfRangeException>(() => new BackfillWindow(Guid.NewGuid(), cutoff, cutoff));
    }

    private static (CdcCheckpointManager Manager, ICdcRepository Repository, ISqlServerCdcStateStore State, DatabaseOptions Options) Create()
    {
        var options = new DatabaseOptions("source", "source-connection", "state")
        {
            Tables = [new CdcTableConfig { TableName = "dbo.items", CaptureInstance = "dbo_items" }],
            RecoveryOptions = new CdcRecoveryOptions { RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToLatest },
        };
        options.UseCutover(new SqlServerCdcCutover(new BackfillWindow(Guid.NewGuid(), DateTimeOffset.UtcNow),
            options.DatabaseConnectionIdentifier, options.DatabaseName, "dbo_items", "UTC", [4]));
        var repository = A.Fake<ICdcRepository>();
        var state = A.Fake<ISqlServerCdcStateStore>();
        A.CallTo(() => repository.GetMaxPositionAsync(A<CancellationToken>._)).Returns(new byte[] { 10 });
        A.CallTo(() => repository.GetMinPositionAsync(A<string>._, A<CancellationToken>._)).Returns(new byte[] { 1 });
        A.CallTo(() => state.GetLastProcessedPositionAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Returns(Array.Empty<CdcProcessingState>());
        return (new CdcCheckpointManager(options, repository, state, NullLogger.Instance), repository, state, options);
    }
}
