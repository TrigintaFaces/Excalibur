// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Excalibur.Dispatch;

using Shouldly;

using Xunit;

namespace Excalibur.Workflows.SqlServer.Tests;

/// <summary>
/// Binds the requirement that the tenant is part of signal identity: one tenant's signal can neither
/// satisfy another tenant's admission check nor appear in another tenant's drain.
/// </summary>
/// <remarks>
/// <para>
/// <b>The suppression arm is the one that matters, and it is not a disclosure.</b> Admission is decided by a
/// unique constraint, not by a <c>WHERE</c> clause. Keyed on <c>(InstanceId, SignalId)</c> alone, a second
/// tenant presenting the same pair raised a unique violation, the store read that as a producer redelivery,
/// and returned "not newly admitted" — so the signal was <em>silently discarded</em>. No row, no exception,
/// no log: the workflow simply waited forever for something the system had received and thrown away. The
/// drain leak is real too, and it exposes <c>PayloadJson</c>, which is producer-authored content — but a
/// disclosure leaves evidence and this does not.
/// </para>
/// <para>
/// <b>Liveness is not optional here, and it has two distinct halves that fail in opposite directions.</b> A
/// store that admitted <em>everything</em> would pass every safety arm below while destroying the
/// exactly-once guarantee the inbox exists to provide; a store that admitted <em>nothing</em> to the second
/// tenant would pass the isolation arms while reproducing the very bug. So each arm asserts both that the
/// foreign signal is kept out AND that the legitimate one still gets in — and
/// <see cref="StillRefuseAGenuineRedeliveryWithinOneTenant"/> is the arm that goes quiet if the key is
/// widened carelessly.
/// </para>
/// <para>
/// <b>verify-against-real-infra-not-mock:</b> real SQL Server (TestContainers), NON-SKIPPED. The property
/// under test is enforced by a UNIQUE constraint evaluated by the engine — there is no code path a mock
/// could stand in for, and a mocked connection would report this inbox isolated while the real one dropped
/// signals.
/// </para>
/// </remarks>
[Collection(SqlServerWorkflowSignalInboxTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "Integration")]
public sealed class SqlServerWorkflowSignalInboxTenantIsolationShould
{
    private const string SignalName = "OrderApproved";

    private readonly SqlServerWorkflowSignalInboxContainerFixture _fixture;

    public SqlServerWorkflowSignalInboxTenantIsolationShould(SqlServerWorkflowSignalInboxContainerFixture fixture)
        => _fixture = fixture;

    /// <summary>
    /// SAFETY: tenant B's signal must not be suppressed by tenant A having admitted the same
    /// <c>(instanceId, signalId)</c>. LIVENESS, same test: B's signal is genuinely readable afterwards, so
    /// the fix is not "return true and drop it".
    /// </summary>
    [Theory]
    [InlineData("tenant-a", "tenant-b")]
    [InlineData("tenant", "Tenant")]
    public async Task AdmitTwoTenantsSignalsThatShareAnInstanceAndSignalId(string? firstTenant, string? secondTenant)
    {
        var ct = TestContext.Current.CancellationToken;
        await EnsureReadyAsync().ConfigureAwait(false);

        var instanceId = $"inst-{Guid.NewGuid():N}";
        const string SignalId = "signal-shared";

        var tenantA = InboxFor(firstTenant);
        var tenantB = InboxFor(secondTenant);

        var admittedForA = await tenantA.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":1}", ct)
            .ConfigureAwait(false);
        admittedForA.ShouldBeTrue("the first admission of a fresh (instanceId, signalId) must succeed");

        // SAFETY: the admission decision must not treat B's signal as a redelivery of A's.
        var admittedForB = await tenantB.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":2}", ct)
            .ConfigureAwait(false);
        admittedForB.ShouldBeTrue(
            "tenant B has never sent this signal; reporting it as already-admitted discards it silently and "
            + "its workflow waits forever for a signal the system received and threw away");

        // LIVENESS: and it was actually stored, not merely reported as admitted.
        var drainedByB = await tenantB.DrainAsync(instanceId, ct).ConfigureAwait(false);
        drainedByB.Count.ShouldBe(1, "tenant B must be able to drain the signal it just admitted");
        drainedByB[0].PayloadJson.ShouldBe("{\"n\":2}", "tenant B must drain its own payload, not tenant A's");
        (await tenantA.DrainAsync(instanceId, ct)).ShouldHaveSingleItem().PayloadJson.ShouldBe("{\"n\":1}");
        (await InboxFor(secondTenant).TryEnqueueAsync(instanceId, SignalId, SignalName, null, ct))
            .ShouldBeFalse("fresh instances must retain deduplication for the exact tenant");
    }

    /// <summary>
    /// SAFETY: a stored row whose tenant differs from the caller's only by trailing whitespace is another
    /// partition. A padded identifier cannot be authored any more, so the padded row is planted with raw SQL,
    /// in both orders. LIVENESS, same test: the unpadded tenant still admits, drains and deduplicates its own.
    /// </summary>
    [Theory]
    [InlineData("tenant", "tenant ", false)]
    [InlineData("tenant", "tenant ", true)]
    [InlineData(null, "__untenanted__ ", false)]
    [InlineData(null, "__untenanted__ ", true)]
    public async Task KeepAStoredPaddedTenantsSignalApartFromTheUnpaddedTenants(
        string? liveTenant, string storedPaddedTenant, bool storedFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await EnsureReadyAsync().ConfigureAwait(false);

        var instanceId = $"inst-{Guid.NewGuid():N}";
        const string SignalId = "signal-shared";
        var live = InboxFor(liveTenant);

        if (storedFirst)
        {
            await PlantStoredSignalAsync(Qualified(_fixture.TableName), storedPaddedTenant, instanceId, SignalId, "{\"n\":1}");
        }

        (await live.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":2}", ct).ConfigureAwait(false))
            .ShouldBeTrue("the stored padded row belongs to another partition and must not suppress this admission");

        if (!storedFirst)
        {
            // The admission key itself must tell the two apart: a unique violation here is the defect.
            await PlantStoredSignalAsync(Qualified(_fixture.TableName), storedPaddedTenant, instanceId, SignalId, "{\"n\":1}");
        }

        (await live.DrainAsync(instanceId, ct).ConfigureAwait(false))
            .ShouldHaveSingleItem().PayloadJson.ShouldBe("{\"n\":2}", "the drain must not merge the padded partition's row");
        (await StoredPayloadsAsync(Qualified(_fixture.TableName), storedPaddedTenant, instanceId))
            .ShouldHaveSingleItem().ShouldBe("{\"n\":1}", "the padded row must still be there, unmodified");
        (await InboxFor(liveTenant).TryEnqueueAsync(instanceId, SignalId, SignalName, null, ct))
            .ShouldBeFalse("fresh instances must retain deduplication for the exact tenant");
    }

    /// <summary>
    /// SAFETY: the drain must not return another tenant's signals — the content-disclosure half, since
    /// <c>PayloadJson</c> is producer-authored. LIVENESS, same test: tenant A still drains its own.
    /// </summary>
    [Fact]
    public async Task NotDrainAnotherTenantsSignalsForTheSameInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        await EnsureReadyAsync().ConfigureAwait(false);

        var instanceId = $"inst-{Guid.NewGuid():N}";

        var tenantA = InboxFor("tenant-a");
        var tenantB = InboxFor("tenant-b");

        _ = await tenantA.TryEnqueueAsync(instanceId, "signal-a1", SignalName, "{\"owner\":\"a\"}", ct)
            .ConfigureAwait(false);
        _ = await tenantA.TryEnqueueAsync(instanceId, "signal-a2", SignalName, "{\"owner\":\"a\"}", ct)
            .ConfigureAwait(false);

        // SAFETY: B has admitted nothing under this instance and must see nothing.
        var drainedByB = await tenantB.DrainAsync(instanceId, ct).ConfigureAwait(false);
        drainedByB.ShouldBeEmpty(
            "tenant B admitted no signal for this instance; returning tenant A's exposes PayloadJson, which "
            + "is producer-authored content");

        // LIVENESS: A still drains its own two, so the isolation is not achieved by returning nothing to
        // anybody — which would satisfy the assertion above and break the inbox entirely.
        var drainedByA = await tenantA.DrainAsync(instanceId, ct).ConfigureAwait(false);
        drainedByA.Count.ShouldBe(2, "tenant A must still drain the signals it admitted");
        drainedByA.Select(entry => entry.SignalId).ShouldBe(["signal-a1", "signal-a2"], ignoreOrder: false);
    }

    /// <summary>
    /// LIVENESS, and the arm that goes silent if the key is widened carelessly: deduplication WITHIN a tenant
    /// must still work. Widening the constraint must make two tenants distinguishable — it must not make a
    /// tenant's own redelivery admissible.
    /// </summary>
    /// <remarks>
    /// This is the arm that fails if someone "fixes" the isolation by dropping the uniqueness constraint, or
    /// by keying it on the tenant alone. Both would pass every safety arm in this file while silently
    /// breaking exactly-once signal delivery — the guarantee the inbox exists to provide.
    /// </remarks>
    [Fact]
    public async Task StillRefuseAGenuineRedeliveryWithinOneTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        await EnsureReadyAsync().ConfigureAwait(false);

        var instanceId = $"inst-{Guid.NewGuid():N}";
        const string SignalId = "signal-redelivered";

        var tenantA = InboxFor("tenant-a");

        var firstAdmit = await tenantA.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":1}", ct)
            .ConfigureAwait(false);
        firstAdmit.ShouldBeTrue("the first admission must succeed");

        var redelivery = await tenantA.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":1}", ct)
            .ConfigureAwait(false);
        redelivery.ShouldBeFalse(
            "the SAME tenant redelivering the SAME (instanceId, signalId) is a duplicate and must still be "
            + "refused; adding the tenant term must distinguish tenants, not weaken deduplication");

        // And it left exactly one row, so "refused" means refused rather than silently upserted.
        var drained = await tenantA.DrainAsync(instanceId, ct).ConfigureAwait(false);
        drained.Count.ShouldBe(1, "a refused redelivery must not have written a second row");
    }

    /// <summary>
    /// LIVENESS for the untenanted partition: a host that never registered multi-tenancy resolves the
    /// reserved sentinel and must work exactly as before — admitting, deduplicating, and draining its own.
    /// </summary>
    /// <remarks>
    /// Without this arm the whole change could be satisfied by a store that only functions for a scoped
    /// tenant, which would silently break every single-tenant consumer — the majority of them.
    /// </remarks>
    [Fact]
    public async Task StillServeAnUntenantedHostAsTheOneCanonicalTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        await EnsureReadyAsync().ConfigureAwait(false);

        var instanceId = $"inst-{Guid.NewGuid():N}";
        const string SignalId = "signal-untenanted";

        // The framework default context: HasTenant is false and the partition resolves to the reserved
        // sentinel rather than to an empty term.
        var untenanted = new SqlServerWorkflowSignalInbox(
            () => _fixture.CreateConnection(),
            CreateOptions(),
            new UntenantedContext());

        (await untenanted.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":1}", ct).ConfigureAwait(false))
            .ShouldBeTrue("an untenanted host must still admit signals");

        (await untenanted.TryEnqueueAsync(instanceId, SignalId, SignalName, "{\"n\":1}", ct).ConfigureAwait(false))
            .ShouldBeFalse("an untenanted host must still deduplicate its own redelivery");

        var drained = await untenanted.DrainAsync(instanceId, ct).ConfigureAwait(false);
        drained.Count.ShouldBe(1, "an untenanted host must drain its own signals");

        // SAFETY: and the untenanted partition is not a wildcard — a scoped tenant does not see its rows.
        (await InboxFor("tenant-a").DrainAsync(instanceId, ct).ConfigureAwait(false))
            .ShouldBeEmpty("the untenanted partition must not be visible to a scoped tenant");
    }

    [Theory]
    [InlineData("superset")]
    [InlineData("filtered")]
    [InlineData("included")]
    [InlineData("disabled")]
    [InlineData("ignored")]
    [InlineData("fake-length")]
    [InlineData("old-key")]
    public async Task RejectMalformedSchemaAtStartupAndDirectOperations(string defect)
    {
        await EnsureReadyAsync();
        var ct = TestContext.Current.CancellationToken;
        var table = $"signal_schema_{Guid.NewGuid():N}";
        var options = CreateOptions();
        options.TableName = table;
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync(ct);
        var length = defect == "fake-length" ? "LEN(TenantId)" : "DATALENGTH(TenantId)";
        var keys = defect switch
        {
            "superset" => "TenantId, TenantIdLength, InstanceId, SignalId, Sequence",
            "included" or "old-key" => "TenantId, InstanceId, SignalId",
            _ => "TenantId, TenantIdLength, InstanceId, SignalId"
        };
        var suffix = defect switch
        {
            "filtered" => "WHERE PayloadJson IS NOT NULL",
            "included" => "INCLUDE (TenantIdLength)",
            "ignored" => "WITH (IGNORE_DUP_KEY = ON)",
            _ => ""
        };
        try
        {
            await connection.ExecuteAsync($"""
                CREATE TABLE [dbo].[{table}] (
                    Sequence BIGINT IDENTITY NOT NULL PRIMARY KEY,
                    TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                    TenantIdLength AS {length} PERSISTED NOT NULL,
                    InstanceId NVARCHAR(200) NOT NULL, SignalId NVARCHAR(200) NOT NULL,
                    SignalName NVARCHAR(200) NOT NULL, PayloadJson NVARCHAR(MAX) NULL);
                CREATE UNIQUE INDEX AdmissionKey ON [dbo].[{table}] ({keys}) {suffix};
                """);
            if (defect == "disabled")
            {
                await connection.ExecuteAsync($"ALTER INDEX AdmissionKey ON [dbo].[{table}] DISABLE;");
            }
            var inbox = new SqlServerWorkflowSignalInbox(_fixture.CreateConnection, options, new FixedTenantContext("tenant"));
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await inbox.TryEnqueueAsync("instance", "signal", SignalName, null, ct));
            await Should.ThrowAsync<InvalidOperationException>(async () => await inbox.DrainAsync("instance", ct));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSqlServerWorkflowSignalInbox(config =>
            {
                config.ConnectionString = options.ConnectionString;
                config.TableName = table;
            });
            await using var provider = services.BuildServiceProvider();
            var guard = provider.GetServices<IHostedService>().Single();
            await Should.ThrowAsync<InvalidOperationException>(() => guard.StartAsync(ct));
            (await connection.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM [dbo].[{table}]")).ShouldBe(0);
        }
        finally
        {
            await connection.ExecuteAsync($"DROP TABLE IF EXISTS [dbo].[{table}];");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SurfaceUnrelatedUniqueViolationInsteadOfDiscardingAnotherTenantsSignal(bool ignoreDuplicates, bool storedPadded)
    {
        await EnsureReadyAsync();
        var ct = TestContext.Current.CancellationToken;
        var table = $"signal_legacy_{Guid.NewGuid():N}";
        var options = CreateOptions();
        options.TableName = table;
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync(ct);
        try
        {
            await connection.ExecuteAsync($"""
                CREATE TABLE [dbo].[{table}] (
                    Sequence BIGINT IDENTITY NOT NULL PRIMARY KEY,
                    TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                    TenantIdLength AS DATALENGTH(TenantId) PERSISTED NOT NULL,
                    InstanceId NVARCHAR(200) NOT NULL, SignalId NVARCHAR(200) NOT NULL,
                    SignalName NVARCHAR(200) NOT NULL, PayloadJson NVARCHAR(MAX) NULL);
                CREATE UNIQUE INDEX AdmissionKey ON [dbo].[{table}] (TenantId, TenantIdLength, InstanceId, SignalId);
                CREATE UNIQUE INDEX LegacyKey ON [dbo].[{table}] (InstanceId, SignalId)
                    WITH (IGNORE_DUP_KEY = {(ignoreDuplicates ? "ON" : "OFF")});
                """);
            var first = new SqlServerWorkflowSignalInbox(_fixture.CreateConnection, options, new FixedTenantContext("tenant"));
            if (storedPadded)
            {
                // The row that owns the legacy key is a stored padded tenant's; "tenant" must not read the
                // violation as its own redelivery merely because SQL equality ignores trailing spaces.
                await PlantStoredSignalAsync(Qualified(table), "tenant ", "instance", "signal", null);
                if (ignoreDuplicates)
                {
                    await Should.ThrowAsync<InvalidOperationException>(async () =>
                        await first.TryEnqueueAsync("instance", "signal", SignalName, null, ct));
                }
                else
                {
                    await Should.ThrowAsync<SqlException>(async () =>
                        await first.TryEnqueueAsync("instance", "signal", SignalName, null, ct));
                }
                (await first.DrainAsync("instance", ct)).ShouldBeEmpty();
                (await StoredPayloadsAsync(Qualified(table), "tenant ", "instance")).Count.ShouldBe(1);
                (await connection.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM [dbo].[{table}]")).ShouldBe(1);
                return;
            }
            var second = new SqlServerWorkflowSignalInbox(_fixture.CreateConnection, options, new FixedTenantContext("Tenant"));
            (await first.TryEnqueueAsync("instance", "signal", SignalName, null, ct)).ShouldBeTrue();
            if (ignoreDuplicates)
            {
                await Should.ThrowAsync<InvalidOperationException>(async () =>
                    await second.TryEnqueueAsync("instance", "signal", SignalName, null, ct));
            }
            else
            {
                await Should.ThrowAsync<SqlException>(async () =>
                    await second.TryEnqueueAsync("instance", "signal", SignalName, null, ct));
            }
            (await second.DrainAsync("instance", ct)).ShouldBeEmpty();
            if (!ignoreDuplicates)
            {
                (await first.TryEnqueueAsync("instance", "signal", SignalName, null, ct)).ShouldBeFalse();
            }
            // A previous success must not cache an attestation for a now-invalid destination.
            await connection.ExecuteAsync($"DROP INDEX AdmissionKey ON [dbo].[{table}];");
            await Should.ThrowAsync<InvalidOperationException>(async () => await first.DrainAsync("instance", ct));
        }
        finally
        {
            await connection.ExecuteAsync($"DROP TABLE IF EXISTS [dbo].[{table}];");
        }
    }

    [Fact]
    public async Task AdmitExactlyOneConcurrentDeliveryPerExactTenant()
    {
        await EnsureReadyAsync();
        var ct = TestContext.Current.CancellationToken;
        var instance = $"concurrent-{Guid.NewGuid():N}";
        // The padded tenant cannot be authored, so its half of the race is raw inserts of stored rows: the
        // admission key must admit exactly one of them and exactly one of the unpadded tenant's deliveries.
        var attempts = Enumerable.Range(0, 16).Select(async index =>
        {
            var tenant = index % 2 == 0 ? "concurrent" : "concurrent ";
            if (index % 2 == 0)
            {
                return (Tenant: tenant, Admitted: await InboxFor(tenant).TryEnqueueAsync(instance, "signal", SignalName, tenant, ct));
            }
            try
            {
                await PlantStoredSignalAsync(Qualified(_fixture.TableName), tenant, instance, "signal", tenant);
                return (Tenant: tenant, Admitted: true);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return (Tenant: tenant, Admitted: false);
            }
        });
        var results = await Task.WhenAll(attempts);
        foreach (var tenant in new[] { "concurrent", "concurrent " })
        {
            results.Count(result => result.Tenant == tenant).ShouldBe(8);
            results.Count(result => result.Tenant == tenant && result.Admitted).ShouldBe(1);
        }
        (await InboxFor("concurrent").DrainAsync(instance, ct)).ShouldHaveSingleItem().PayloadJson.ShouldBe("concurrent");
        (await StoredPayloadsAsync(Qualified(_fixture.TableName), "concurrent ", instance)).ShouldHaveSingleItem().ShouldBe("concurrent ");
    }

    private string Qualified(string table) => $"[{_fixture.SchemaName}].[{table}]";

    // Writes a row as stored data, bypassing every authoring door (which refuse a padded tenant identifier).
    private async Task PlantStoredSignalAsync(string qualifiedTable, string storedTenant, string instanceId, string signalId, string? payload)
    {
        await using var connection = _fixture.CreateConnection();
        (await connection.ExecuteAsync(
            $"INSERT INTO {qualifiedTable} (TenantId, InstanceId, SignalId, SignalName, PayloadJson) VALUES (@storedTenant, @instanceId, @signalId, @SignalName, @payload);",
            new { storedTenant, instanceId, signalId, SignalName, payload })).ShouldBe(1);
    }

    // Exact-partition read: SQL equality ignores trailing spaces, so the byte length is part of the predicate.
    private async Task<IReadOnlyList<string?>> StoredPayloadsAsync(string qualifiedTable, string storedTenant, string instanceId)
    {
        await using var connection = _fixture.CreateConnection();
        return (await connection.QueryAsync<string?>(
            $"SELECT PayloadJson FROM {qualifiedTable} WHERE TenantId = @storedTenant AND TenantIdLength = DATALENGTH(@storedTenant) AND InstanceId = @instanceId;",
            new { storedTenant, instanceId })).ToList();
    }

    private async Task EnsureReadyAsync()
    {
        _fixture.DockerAvailable.ShouldBeTrue(
            "cross-tenant signal suppression discards a delivered signal with no error and no row left "
            + "behind — this real-SqlServer lock must never be skipped");
        await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
    }

    private SqlServerWorkflowSignalInbox InboxFor(string? tenantId) =>
        new(() => _fixture.CreateConnection(), CreateOptions(),
            tenantId is null ? new UntenantedContext() : new FixedTenantContext(tenantId));

    private SqlServerWorkflowSignalInboxOptions CreateOptions() => new()
    {
        ConnectionString = _fixture.ConnectionString,
        SchemaName = _fixture.SchemaName,
        TableName = _fixture.TableName
    };

    /// <summary>
    /// A tenant context fixed to one identity. Two inboxes differing ONLY in this are what make the tenant
    /// the sole variable across the arms above.
    /// </summary>
    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;

        public bool HasTenant => true;
    }

    /// <summary>
    /// The shape a single-tenant host presents: no tenant resolved, which the keyed partition maps onto the
    /// reserved untenanted sentinel rather than onto an empty term.
    /// </summary>
    private sealed class UntenantedContext : ITenantContext
    {
        public string? TenantId => TenantScope.UntenantedSentinel;

        public bool HasTenant => false;
    }
}
