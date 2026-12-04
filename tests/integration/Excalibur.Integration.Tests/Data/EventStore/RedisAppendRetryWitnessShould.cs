// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch;
using Excalibur.Data;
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
[Trait("Pattern", "Regression")]
public sealed class RedisAppendRetryWitnessShould(RedisEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("A", "C")]
    [InlineData("C", "B")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real Redis is required; unavailable infrastructure is not a pass.");
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        IDomainEvent[] attempted = second is null ? [E(stream, first)] : [E(stream, first), E(stream, second)];
        (await store.AppendAsync(stream, "Retry", attempted, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task PreserveExactReceiptAfterLaterAppend()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        var original = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        original.Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "C")], 1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.NextExpectedVersion.ShouldBe(original.NextExpectedVersion);
    }

    [Fact]
    public async Task RejectCombiningIndependentCommits()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeverCertifyABatchWithAnAnonymousMember(bool firstAnonymous)
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        IDomainEvent[] events = firstAnonymous ? [E(stream, ""), E(stream, "A")] : [E(stream, "A"), E(stream, "")];
        // A blank event identity cannot be expressed in the serialized append, so the batch never reaches the
        // store and nothing can be certified for it.
        await Should.ThrowAsync<ArgumentException>(() =>
            store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None).AsTask());
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PreserveEscapedIdsWithoutSeparatorAmbiguity()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        // The newline and quote sit INSIDE each id rather than at its end. A stream-key part may not carry
        // leading or trailing whitespace -- it is refused, not trimmed -- and a newline is whitespace, so
        // the old "C\"\n" would now be rejected before the receipt is ever composed and this arm would
        // stop testing escaping at all. Interior whitespace is explicitly legitimate
        // (StreamIdentity: "order 1" round-trips), so the separator and escape ambiguity this arm exists
        // for is unchanged while the ids became legal.
        IDomainEvent[] events = [E(stream, "A|B"), E(stream, "C\"\nD")];
        (await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B|C\"\nD")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
    }

    [Fact]
    public async Task RoundTripTheLargestExactVersionAndRejectCorruptReceiptScores()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        var key = "es:" + TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, "Retry", stream);
        var versionKey = "{" + key + "}:ver";
        var receiptKey = "{" + key + "}:retry:v2";
        var db = connection.GetDatabase();
        const long maximum = 9_007_199_254_740_991;
        // Seed only the counter to exercise numeric representation, not stream hydration semantics.
        _ = await db.StringSetAsync(versionKey, maximum - 1);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], maximum - 1, CancellationToken.None)).NextExpectedVersion.ShouldBe(maximum);
        ((string?)await db.StringGetAsync(versionKey)).ShouldBe(maximum.ToString(System.Globalization.CultureInfo.InvariantCulture));
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], maximum - 1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await store.AppendAsync(stream, "Retry", [E(stream, "B")], maximum, CancellationToken.None));
        var receipts = await db.SortedSetRangeByRankAsync(receiptKey);
        receipts.Length.ShouldBe(1);
        _ = await db.SortedSetAddAsync(receiptKey, receipts[0], 0);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], maximum - 1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Failed);
        (await db.StreamLengthAsync(key)).ShouldBe(1);
    }

    [Fact]
    public async Task RejectUnpairedSurrogatesBeforeWriting()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var store = Store(connection);
        var stream = Guid.NewGuid().ToString("N");
        await Should.ThrowAsync<ArgumentException>(async () => await store.AppendAsync(stream, "Retry", [E(stream, new string((char)0xD800, 1))], -1, CancellationToken.None));
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
    }

    private static RedisEventStore Store(ConnectionMultiplexer connection) => new(connection,
        Options.Create(new RedisEventStoreOptions()), NullLogger<RedisEventStore>.Instance, SingleTenantTestContext.Instance);
    private static IDomainEvent E(string stream, string id) => new TestDomainEvent { AggregateId = stream, EventId = id, Data = id };
}
