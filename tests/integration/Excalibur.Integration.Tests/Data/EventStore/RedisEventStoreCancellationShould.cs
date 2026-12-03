// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Redis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(RedisEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Cancellation")]
public sealed class RedisEventStoreCancellationShould(RedisEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("load")]
    [InlineData("suffix")]
    [InlineData("append")]
    [InlineData("empty")]
    [InlineData("snapshot-read")]
    [InlineData("snapshot-save")]
    [InlineData("snapshot-delete")]
    [InlineData("snapshot-trim")]
    public async Task RejectPreCancelledOperationsWithoutChangingStoredState(string operation)
    {
        fixture.DockerAvailable.ShouldBeTrue("Cancellation evidence requires real Redis; never skip.");
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = CreateStore(connection);
        var snapshots = CreateSnapshots(connection);
        var id = Guid.NewGuid().ToString("N");
        var snapshot = CreateSnapshot(id, 1);
        await snapshots.SaveSnapshotAsync(snapshot, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var token = cancellation.Token;

        var exception = await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            switch (operation)
            {
                case "load": await store.LoadAsync(id, "Cancellation", token); break;
                case "suffix": await store.LoadAsync(id, "Cancellation", 0, token); break;
                case "append": await store.AppendAsync(id, "Cancellation", [new TestDomainEvent { AggregateId = id }], -1, token); break;
                case "empty": await store.AppendAsync(id, "Cancellation", [], -1, token); break;
                case "snapshot-read": await snapshots.GetLatestSnapshotAsync(id, "Cancellation", token); break;
                case "snapshot-save": await snapshots.SaveSnapshotAsync(CreateSnapshot(id, 2), token); break;
                case "snapshot-delete": await snapshots.DeleteSnapshotsAsync(id, "Cancellation", token); break;
                case "snapshot-trim": await snapshots.DeleteSnapshotsOlderThanAsync(id, "Cancellation", 2, token); break;
            }
        });

        exception.CancellationToken.ShouldBe(token);
        (await store.LoadAsync(id, "Cancellation", CancellationToken.None)).ShouldBeEmpty();
        var retained = await snapshots.GetLatestSnapshotAsync(id, "Cancellation", CancellationToken.None);
        retained.ShouldNotBeNull();
        retained.Version.ShouldBe(1);
        retained.Data.ToArray().ShouldBe(new byte[] { 1 });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ObserveCancellationBeforeAndAfterCallerEnumeration(bool alreadyCancelled)
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = CreateStore(connection);
        using var cancellation = new CancellationTokenSource();
        if (alreadyCancelled) { cancellation.Cancel(); }
        var enumerated = false;
        IEnumerable<EventData> Events()
        {
            enumerated = true;
            cancellation.Cancel();
            yield break;
        }

        var exception = await Should.ThrowAsync<OperationCanceledException>(() =>
            store.AppendAsync(Guid.NewGuid().ToString("N"), "Cancellation", Events(), -1, cancellation.Token).AsTask());
        exception.CancellationToken.ShouldBe(cancellation.Token);
        enumerated.ShouldBe(!alreadyCancelled);
    }

    [Fact]
    public async Task RejectCancellationDuringSerializationBeforeDispatch()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        using var cancellation = new CancellationTokenSource();
        var dispatched = false;
        var store = CreateStore(connection, async evaluate => { dispatched = true; return await evaluate(); });
        var id = Guid.NewGuid().ToString("N");
        var evt = new TestDomainEvent { AggregateId = id, Metadata = new Dictionary<string, object> { ["trigger"] = new CancellingPayload(cancellation) } };

        var exception = await Should.ThrowAsync<OperationCanceledException>(() =>
            store.AppendAsync(id, "Cancellation", [evt], -1, cancellation.Token).AsTask());
        exception.CancellationToken.ShouldBe(cancellation.Token);
        dispatched.ShouldBeFalse();
        (await store.LoadAsync(id, "Cancellation", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PreserveACommitAcknowledgedAfterCancellation()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        using var cancellation = new CancellationTokenSource();
        var store = CreateStore(connection, async evaluate =>
        {
            var reply = await evaluate();
            cancellation.Cancel();
            return reply;
        });
        var id = Guid.NewGuid().ToString("N");
        var result = await store.AppendAsync(id, "Cancellation", [new TestDomainEvent { AggregateId = id }], -1, cancellation.Token);
        result.Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync(id, "Cancellation", CancellationToken.None)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RejectSnapshotCancellationDuringPreparation()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        using var cancellation = new CancellationTokenSource();
        var snapshots = CreateSnapshots(connection);
        var id = Guid.NewGuid().ToString("N");
        var snapshot = CreateSnapshot(id, 1);
        A.CallTo(() => snapshot.Data).ReturnsLazily(() => { cancellation.Cancel(); return new ReadOnlyMemory<byte>([1]); });
        var exception = await Should.ThrowAsync<OperationCanceledException>(() => snapshots.SaveSnapshotAsync(snapshot, cancellation.Token).AsTask());
        exception.CancellationToken.ShouldBe(cancellation.Token);
        (await snapshots.GetLatestSnapshotAsync(id, "Cancellation", CancellationToken.None)).ShouldBeNull();
    }

    private static RedisEventStore CreateStore(ConnectionMultiplexer connection, Func<Func<Task<RedisResult[]?>>, Task<RedisResult[]?>>? interceptor = null) =>
        new(connection, Options.Create(new RedisEventStoreOptions()), NullLogger<RedisEventStore>.Instance, SingleTenantTestContext.Instance)
        { ScriptEvaluateInterceptor = interceptor };

    private static RedisSnapshotStore CreateSnapshots(ConnectionMultiplexer connection) =>
        new(connection, Options.Create(new RedisSnapshotStoreOptions()), NullLogger<RedisSnapshotStore>.Instance, SingleTenantTestContext.Instance);

    private static ISnapshot CreateSnapshot(string id, long version)
    {
        var snapshot = A.Fake<ISnapshot>();
        A.CallTo(() => snapshot.SnapshotId).Returns(Guid.NewGuid().ToString("N"));
        A.CallTo(() => snapshot.AggregateId).Returns(id);
        A.CallTo(() => snapshot.AggregateType).Returns("Cancellation");
        A.CallTo(() => snapshot.Version).Returns(version);
        A.CallTo(() => snapshot.CreatedAt).Returns(DateTimeOffset.UtcNow);
        A.CallTo(() => snapshot.Data).Returns(new ReadOnlyMemory<byte>([1]));
        A.CallTo(() => snapshot.TenantId).Returns(null);
        A.CallTo(() => snapshot.Metadata).Returns(null);
        return snapshot;
    }

    private sealed class CancellingPayload(CancellationTokenSource cancellation)
    {
        public string Value { get { cancellation.Cancel(); return "cancel-during-serialization"; } }
    }
}
