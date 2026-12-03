// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Oracle;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(OracleEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Regression")]
public sealed class OracleAppendRetryWitnessShould(OracleEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("A", "C")]
    [InlineData("C", "B")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real Oracle is required; unavailable infrastructure is not a pass.");
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        IDomainEvent[] attempted = second is null ? [E(stream, first)] : [E(stream, first), E(stream, second)];
        (await store.AppendAsync(stream, "Retry", attempted, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Select(e => e.EventId).ShouldBe([stream + "A", stream + "B"]);
    }

    [Fact]
    public async Task PreserveExactReceiptAfterLaterAppend()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        var original = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        original.Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "C")], 1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.NextExpectedVersion.ShouldBe(original.NextExpectedVersion);
        retry.FirstEventPosition.ShouldBe(original.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(original.LastEventPosition);
    }

    [Fact]
    public async Task RejectCombiningIndependentCommits()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task DistinguishTheOriginalAppendKind(int originalKind, int retryKind)
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        IDomainEvent[] events = [E(stream, "A"), E(stream, "B")];
        var callbacks = 0;
        ValueTask<AppendResult> Append(int kind) => kind switch
        {
            0 => store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None),
            1 => store.AppendWithOutboxStagingAsync(stream, "Retry", events, -1,
                (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None),
            _ => store.AppendWithProjectionsAsync(stream, "Retry", events, -1,
                (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None),
        };
        (await Append(originalKind)).Outcome.ShouldBe(AppendOutcome.Committed);
        var before = callbacks;
        var result = await Append(retryKind);
        result.Outcome.ShouldBe(originalKind != retryKind ? AppendOutcome.ConcurrencyConflict
            : retryKind == 2 ? AppendOutcome.Unknown : AppendOutcome.AlreadyCommitted);
        callbacks.ShouldBe(before, "recognized or conflicting retries must not rerun callbacks");
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task PreserveOneWitnessAcrossArrayBindChunks()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        var events = Enumerable.Range(0, 205).Select(i => E(stream, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        var original = await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None);
        original.Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.FirstEventPosition.ShouldBe(original.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(original.LastEventPosition);
        (await store.AppendAsync(stream, "Retry", events.Take(100), -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task RejectEvidenceFromAnotherAggregateType()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Other", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "X")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task PreserveUnknownWhenTheWitnessCannotBeRead()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var view = "RETRY_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Fixture validates schema; table is constant and view suffix is generated hexadecimal.
        command.CommandText = $"CREATE VIEW {fixture.Schema}.{view} AS SELECT EVENTID, AGGREGATEID, AGGREGATETYPE, TENANTID, VERSION, POSITION FROM {fixture.Schema}.{fixture.TableName}";
        await command.ExecuteNonQueryAsync();
        try
        {
            var unreadable = new OracleEventStore(fixture.CreateConnection, NullLogger<OracleEventStore>.Instance,
                SingleTenantTestContext.Instance, schema: fixture.Schema, table: view);
            (await unreadable.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Unknown);
            (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(1);
        }
        finally
        {
            command.CommandText = $"DROP VIEW {fixture.Schema}.{view}";
            await command.ExecuteNonQueryAsync();
        }
#pragma warning restore CA2100
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeverClassifyAnUnrelatedUniqueViolationAsAVersionConflict(bool failReread)
    {
        _ = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        var index = "RETRY_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Fixture validates schema, table is constant, stream/index are generated hexadecimal.
        command.CommandText = $"CREATE UNIQUE INDEX {fixture.Schema}.{index} ON {fixture.Schema}.{fixture.TableName}(CASE WHEN AGGREGATEID = '{stream}' THEN EVENTTYPE ELSE NULL END)";
        await command.ExecuteNonQueryAsync();
        try
        {
            var opened = 0;
            var store = new OracleEventStore(() =>
            {
                opened++;
                if (failReread && opened == 2)
                {
                    throw new OperationFailedException("read", "injected witness connection failure");
                }
                return fixture.CreateConnection();
            }, NullLogger<OracleEventStore>.Instance, SingleTenantTestContext.Instance,
                schema: fixture.Schema, table: fixture.TableName);
            var result = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
            result.Outcome.ShouldBe(AppendOutcome.Failed);
            result.IsConcurrencyConflict.ShouldBeFalse();
            opened.ShouldBe(2, "the failure classifier must attempt the fresh version read");
            (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
        }
        finally
        {
            command.CommandText = $"DROP INDEX {fixture.Schema}.{index}";
            await command.ExecuteNonQueryAsync();
        }
#pragma warning restore CA2100
    }

    [Fact]
    public async Task CaptureTheTenantBeforeConsumerEnumeration()
    {
        _ = await StoreAsync();
        var tenant = new MutableTenant { TenantId = "original" };
        var store = new OracleEventStore(fixture.CreateConnection, NullLogger<OracleEventStore>.Instance,
            tenant, schema: fixture.Schema, table: fixture.TableName);
        var stream = Guid.NewGuid().ToString("N");
        // Encoded up front: the store must capture the tenant before it enumerates its own input.
        var encoded = new IDomainEvent[] { E(stream, "A"), E(stream, "B") }.ToEventData(stream, "Retry");
        IEnumerable<EventData> Events()
        {
            tenant.TenantId = "other";
            foreach (var e in encoded) { yield return e; }
        }
        (await store.AppendAsync(stream, "Retry", Events(), -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
        tenant.TenantId = "original";
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(2);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
    }

    private sealed class MutableTenant : ITenantContext
    {
        public string? TenantId { get; set; }
        public bool HasTenant => true;
    }

    private async Task<OracleEventStore> StoreAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Real Oracle is required; infrastructure absence is not a pass.");
        await fixture.EnsureInitializedAsync();
        return new OracleEventStore(fixture.CreateConnection, NullLogger<OracleEventStore>.Instance,
            SingleTenantTestContext.Instance, schema: fixture.Schema, table: fixture.TableName);
    }

    private static IDomainEvent E(string stream, string id) => new TestDomainEvent { AggregateId = stream, EventId = stream + id, Data = id };
}
