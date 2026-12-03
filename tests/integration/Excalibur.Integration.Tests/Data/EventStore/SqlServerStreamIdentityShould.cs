// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Contract")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerStreamIdentityShould(SqlServerEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData(false, "case")]
    [InlineData(false, "accent")]
    [InlineData(false, "space")]
    [InlineData(true, "case")]
    [InlineData(true, "accent")]
    [InlineData(true, "space")]
    public async Task KeepIndependentStreamsRetriesAndErasure(bool varyType, string variant)
    {
        await using var database = await CreateDatabaseAsync();
        var store = new SqlServerEventStore(database.ConnectionString, NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
        var (leftId, leftType, rightId, rightType) = Identities(varyType, variant);
        var first = new TestDomainEvent { AggregateId = leftId, Data = "left" };
        var second = new TestDomainEvent { AggregateId = rightId, Data = "right" };
        var committed = await store.AppendAsync(leftId, leftType, [first], -1, CancellationToken.None);
        committed.Outcome.ShouldBe(AppendOutcome.Committed);
        var independent = await store.AppendAsync(rightId, rightType, [second], -1, CancellationToken.None);
        independent.Outcome.ShouldBe(AppendOutcome.Committed, "ordinally distinct stream keys must not conflict under CI/AI database collation");
        (await store.LoadAsync(leftId, leftType, CancellationToken.None)).Select(e => e.EventId).ShouldBe([first.EventId]);
        (await store.LoadAsync(rightId, rightType, CancellationToken.None)).Select(e => e.EventId).ShouldBe([second.EventId]);
        var retry = await store.AppendAsync(leftId, leftType, [first], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.LastEventPosition.ShouldBe(committed.LastEventPosition);
        (await ((IEventStoreErasure)store).EraseEventsAsync(leftId, leftType, Guid.NewGuid(), CancellationToken.None)).ShouldBe(1);
        var survivor = await store.LoadAsync(rightId, rightType, CancellationToken.None);
        survivor.Count.ShouldBe(1);
        ErasedEventMarker.IsErased(survivor[0].EventType).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, "case")]
    [InlineData(false, "accent")]
    [InlineData(false, "space")]
    [InlineData(true, "case")]
    [InlineData(true, "accent")]
    [InlineData(true, "space")]
    public async Task NeverReadAnOrdinallyDifferentStream(bool varyType, string variant)
    {
        await using var database = await CreateDatabaseAsync();
        var store = new SqlServerEventStore(database.ConnectionString, NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
        var (leftId, leftType, rightId, rightType) = Identities(varyType, variant);
        var original = new TestDomainEvent { AggregateId = leftId, Data = "left" };
        (await store.AppendAsync(leftId, leftType, [original], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync(rightId, rightType, CancellationToken.None)).ShouldBeEmpty();
        (await store.GetMaxVersionAsync(rightId, rightType, CancellationToken.None)).ShouldBe(-1);
        var authoritative = SqlServerAuthoritativeEventReader.CreateConfined(() => new SqlConnection(database.ConnectionString),
            "dbo", "EventStoreEvents", SingleTenantTestContext.Instance);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await authoritative.ReadCurrentAsync(tenant, rightId, rightType, original.EventId, 0, CancellationToken.None)).ShouldBeNull();
        (await authoritative.ReadCurrentAsync(tenant, leftId, leftType, original.EventId, 0, CancellationToken.None)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false, "case")]
    [InlineData(false, "accent")]
    [InlineData(false, "space")]
    [InlineData(true, "case")]
    [InlineData(true, "accent")]
    [InlineData(true, "space")]
    public async Task IsolateSnapshotsAndArchivePages(bool varyType, string variant)
    {
        await using var database = await CreateDatabaseAsync();
        var store = new SqlServerEventStore(database.ConnectionString, NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
        var snapshots = new SqlServerSnapshotStore(() => new SqlConnection(database.ConnectionString),
            NullLogger<SqlServerSnapshotStore>.Instance, SingleTenantTestContext.Instance);
        var (leftId, leftType, rightId, rightType) = Identities(varyType, variant);
        await snapshots.SaveSnapshotAsync(new Snapshot("left", leftId, leftType, 0, DateTimeOffset.UtcNow, new byte[] { 1 }, null, "__default__"), CancellationToken.None);
        (await snapshots.GetLatestSnapshotAsync(rightId, rightType, CancellationToken.None)).ShouldBeNull();
        await snapshots.SaveSnapshotAsync(new Snapshot("right", rightId, rightType, 0, DateTimeOffset.UtcNow, new byte[] { 2 }, null, "__default__"), CancellationToken.None);
        (await snapshots.GetLatestSnapshotAsync(leftId, leftType, CancellationToken.None))!.Data.ToArray().ShouldBe(new byte[] { 1 });
        await snapshots.DeleteSnapshotsOlderThanAsync(leftId, leftType, 1, CancellationToken.None);
        (await snapshots.GetLatestSnapshotAsync(leftId, leftType, CancellationToken.None)).ShouldBeNull();
        (await snapshots.GetLatestSnapshotAsync(rightId, rightType, CancellationToken.None))!.Data.ToArray().ShouldBe(new byte[] { 2 });
        await snapshots.DeleteSnapshotsAsync(leftId, leftType, CancellationToken.None);
        (await snapshots.GetLatestSnapshotAsync(rightId, rightType, CancellationToken.None)).ShouldNotBeNull();

        var results = await Task.WhenAll(
            store.AppendAsync(leftId, leftType, [new TestDomainEvent { AggregateId = leftId, OccurredAt = DateTimeOffset.UtcNow.AddDays(-30) }], -1, CancellationToken.None).AsTask(),
            store.AppendAsync(rightId, rightType, [new TestDomainEvent { AggregateId = rightId, OccurredAt = DateTimeOffset.UtcNow.AddDays(-30) }], -1, CancellationToken.None).AsTask());
        results.ShouldAllBe(result => result.Outcome == AppendOutcome.Committed);
        var scanner = new SqlServerArchiveScanner(() => new SqlConnection(database.ConnectionString), "dbo", "EventStoreEvents");
        var policy = new ArchivePolicy { MaxAge = TimeSpan.FromDays(7) };
        var first = await scanner.ScanArchiveCandidatesAsync(policy, 1, null, CancellationToken.None);
        first.Candidates.Count.ShouldBe(1);
        first.Continuation.ShouldNotBeNull();
        var second = await scanner.ScanArchiveCandidatesAsync(policy, 1, first.Continuation, CancellationToken.None);
        second.Candidates.Count.ShouldBe(1);
        second.Continuation.ShouldNotBeNull();
        var keys = first.Candidates.Concat(second.Candidates).Select(c => (c.AggregateId, c.AggregateType)).ToHashSet();
        keys.SetEquals([(leftId, leftType), (rightId, rightType)]).ShouldBeTrue();
        var end = await scanner.ScanArchiveCandidatesAsync(policy, 1, second.Continuation, CancellationToken.None);
        end.Candidates.ShouldBeEmpty();
        end.Continuation.ShouldBeNull();
    }

    [Fact]
    public async Task AcceptMaximumLengthStreamKeys()
    {
        await using var database = await CreateDatabaseAsync();
        var store = new SqlServerEventStore(database.ConnectionString, NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
        var id = new string('I', 255);
        var type = new string('T', 255);
        (await store.AppendAsync(id, type, [new TestDomainEvent { AggregateId = id }], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var snapshots = new SqlServerSnapshotStore(() => new SqlConnection(database.ConnectionString),
            NullLogger<SqlServerSnapshotStore>.Instance, SingleTenantTestContext.Instance);
        await snapshots.SaveSnapshotAsync(new Snapshot("max", id, type, 0, DateTimeOffset.UtcNow, new byte[] { 3 }, null, "__default__"), CancellationToken.None);
        (await snapshots.GetLatestSnapshotAsync(id, type, CancellationToken.None))!.Data.ToArray().ShouldBe(new byte[] { 3 });
    }

    [Theory]
    [InlineData(false, "case")]
    [InlineData(false, "accent")]
    [InlineData(false, "space")]
    [InlineData(true, "case")]
    [InlineData(true, "accent")]
    [InlineData(true, "space")]
    public async Task KeepCursorProjectionAndStreamNamesDistinct(bool varyProjection, string variant)
    {
        await using var database = await CreateDatabaseAsync();
        var store = new SqlServerCursorMapStore(database.ConnectionString,
            NullLogger<SqlServerCursorMapStore>.Instance, SingleTenantTestContext.Instance);
        var (leftStream, leftProjection, rightStream, rightProjection) = Identities(varyProjection, variant);
        await store.SaveCursorMapAsync(leftProjection, new Dictionary<string, long>(StringComparer.Ordinal) { [leftStream] = 10 }, CancellationToken.None);
        if (varyProjection)
        {
            (await store.GetCursorMapAsync(rightProjection, CancellationToken.None)).ShouldBeEmpty();
        }
        await store.SaveCursorMapAsync(rightProjection, new Dictionary<string, long>(StringComparer.Ordinal) { [rightStream] = 20 }, CancellationToken.None);
        var left = await store.GetCursorMapAsync(leftProjection, CancellationToken.None);
        left[leftStream].ShouldBe(10);
        var right = await store.GetCursorMapAsync(rightProjection, CancellationToken.None);
        right[rightStream].ShouldBe(20);
        left.Count.ShouldBe(varyProjection ? 1 : 2);
        await store.SaveCursorMapAsync(leftProjection, new Dictionary<string, long>(StringComparer.Ordinal) { [leftStream] = 30 }, CancellationToken.None);
        (await store.GetCursorMapAsync(leftProjection, CancellationToken.None))[leftStream].ShouldBe(30);
        (await store.GetCursorMapAsync(rightProjection, CancellationToken.None))[rightStream].ShouldBe(20);
        await store.ResetCursorMapAsync(leftProjection, CancellationToken.None);
        (await store.GetCursorMapAsync(leftProjection, CancellationToken.None)).ShouldBeEmpty();
        if (varyProjection)
        {
            (await store.GetCursorMapAsync(rightProjection, CancellationToken.None))[rightStream].ShouldBe(20);
        }
    }

    [Fact]
    public async Task AcceptMaximumLengthCursorKeys()
    {
        await using var database = await CreateDatabaseAsync();
        var store = new SqlServerCursorMapStore(database.ConnectionString,
            NullLogger<SqlServerCursorMapStore>.Instance, SingleTenantTestContext.Instance);
        var projection = new string('P', 256);
        var stream = new string('S', 256);
        await store.SaveCursorMapAsync(projection, new Dictionary<string, long> { [stream] = 42 }, CancellationToken.None);
        (await store.GetCursorMapAsync(projection, CancellationToken.None))[stream].ShouldBe(42);
        await store.ResetCursorMapAsync(projection, CancellationToken.None);
        (await store.GetCursorMapAsync(projection, CancellationToken.None)).ShouldBeEmpty();
    }

    private sealed record Snapshot(string SnapshotId, string AggregateId, string AggregateType,
        long Version, DateTimeOffset CreatedAt, ReadOnlyMemory<byte> Data,
        IDictionary<string, object>? Metadata, string? TenantId) : ISnapshot;

    private static (string LeftId, string LeftType, string RightId, string RightType) Identities(bool varyType, string variant)
    {
        const string left = "Stream";
        var right = variant switch { "case" => "stream", "accent" => "Stréam", _ => "Stream " };
        return varyType ? ("id42", left, "id42", right) : (left, "Order", right, "Order");
    }

    private Task<SqlServerIdentityTestDatabase> CreateDatabaseAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Stream identity requires real SQL Server; never skip.");
        return SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
    }
}
