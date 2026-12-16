// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.Dispatch;
using Excalibur.Inbox;
using Excalibur.Inbox.Postgres;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Npgsql;

using Shouldly;

using Tests.Shared.Helpers;

using Xunit;

#pragma warning disable CA2100 // SQL strings use compile-time-const columns + Guid-generated table names in a test fixture.

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Real-Postgres lock for the Design-A <b>column-agnostic-per-deployment</b> tenant contract on
/// <see cref="PostgresInboxStore"/> (guide §RULING 2A): the MULTI-TENANT isolation dimension plus the
/// deployment-mode ↔ physical-schema fail-closed handshake.
/// </summary>
/// <remarks>
/// <para>
/// The NON-MT (single-tenant) pair-key dimension — a non-MT claim degrades <c>ON CONFLICT</c> to the pair
/// target and deduplicates — is already owned by <see cref="PostgresInboxStoreNonMultiTenantConflictTargetShould"/>
/// (the S887 lock, still valid under Design A), so this lock does not repeat it (<c>karpathy</c> — every arm
/// traces to a distinct property). It adds the two dimensions that lock has no coverage of: cross-tenant
/// isolation under the triple key, and the mode↔schema handshake.
/// </para>
/// <para>
/// Isolation is asserted through the store's <em>public</em> claim API rather than a mechanism: tenant B's
/// first claim on the <em>same</em> <c>(message_id, handler_type)</c> must SUCCEED, because under the triple
/// key it lands in B's own partition — it would return <see langword="false"/> (deduplicated against A's row)
/// only if the tenant term were dropped from the <c>ON CONFLICT</c> target. That success is the safety signal,
/// and B's second claim deduplicating is its liveness partner (<c>testing-patterns §3</c>). Fixtures mirror the
/// shipped <c>001_CreateInboxSchema[.MultiTenant].sql</c> columns on per-test isolated tables (<c>f5</c>). Real
/// infrastructure is a hard requirement — never skipped (<c>Infra=Required</c>).
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Database", "Postgres")]
[Trait("Infra", "Required")]
public sealed class PostgresInboxStoreDeploymentModeShould : IClassFixture<PostgresInboxStoreContainerFixture>
{
    private const string SchemaName = "public";
    private const string HandlerType = "TestHandler";
    private const string TenantA = "tenant-A";
    private const string TenantB = "tenant-B";

    // Shipped column set shared by both schemas (mirrors 001_CreateInboxSchema[.MultiTenant].sql; the triple
    // schema adds tenant_id NOT NULL). Kept in lockstep with the shipped DDL — see the F-5 sweep.
    private const string SharedColumns =
        "message_id TEXT NOT NULL, handler_type TEXT NOT NULL, message_type TEXT NOT NULL, " +
        "payload BYTEA NOT NULL, metadata JSONB NOT NULL DEFAULT '{}'::jsonb, " +
        "received_at TIMESTAMPTZ NOT NULL, processed_at TIMESTAMPTZ NULL, status INT NOT NULL DEFAULT 0, " +
        "retry_count INT NOT NULL DEFAULT 0, last_error TEXT NULL, last_attempt_at TIMESTAMPTZ NULL, " +
        "recovery_disposition INTEGER NOT NULL DEFAULT 0, " +
        "lease_token VARCHAR(32) NULL, lease_expires_at TIMESTAMPTZ NULL, correlation_id TEXT NULL, source TEXT NULL";

    private readonly PostgresInboxStoreContainerFixture _fixture;

    public PostgresInboxStoreDeploymentModeShould(PostgresInboxStoreContainerFixture fixture) =>
        _fixture = fixture;

    // ─────────────────────────── MT isolation (triple schema) ───────────────────────────

    /// <summary>
    /// SAFETY + LIVENESS — under multi-tenancy, tenant B's claim on the same message id lands in B's own
    /// partition (SUCCEEDS) rather than deduplicating against tenant A's row, and B's own duplicate still dedups.
    /// A dropped tenant term in the <c>ON CONFLICT</c> target would make B's first claim return
    /// <see langword="false"/> — this arm reddens exactly there.
    /// </summary>
    [Fact]
    public async Task Isolate_Claims_By_Tenant_On_The_Triple_Schema()
    {
        var table = await NewTripleTableAsync().ConfigureAwait(false);
        var storeA = CreateStore(table, requireTenant: true, new FixedTenantContext(TenantA));
        var storeB = CreateStore(table, requireTenant: true, new FixedTenantContext(TenantB));
        const string messageId = "msg-shared-id";

        var aFirst = await storeA.TryMarkAsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false);
        aFirst.ShouldBeTrue("tenant A wins its first claim (LIVENESS).");

        var bFirst = await storeB.TryMarkAsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false);
        bFirst.ShouldBeTrue(
            "tenant B's first claim on the SAME (message_id, handler_type) must SUCCEED — under the triple key it " +
            "is a distinct row in B's partition. A false here means the ON CONFLICT target dropped tenant_id and B " +
            "deduplicated against tenant A's row (cross-tenant loss) — fix the store's conflict target, not this line.");

        var bSecond = await storeB.TryMarkAsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false);
        bSecond.ShouldBeFalse("tenant B's genuine duplicate must deduplicate within its own partition (isolation must not disable dedup).");
    }

    // ─────────────────────── Startup handshake (fail-closed) ───────────────────────

    /// <summary>
    /// SAFETY — a multi-tenant store constructed against the <em>pair</em> schema (no <c>tenant_id</c> column)
    /// fails closed on first use, rather than running tenant-blind. The check fires lazily on first connection
    /// open, so the assertion is on the observable throw.
    /// </summary>
    [Fact]
    public async Task Fail_Closed_When_A_Multi_Tenant_Store_Runs_The_Pair_Schema()
    {
        var pairTable = await NewPairTableAsync().ConfigureAwait(false);
        var mtStore = CreateStore(pairTable, requireTenant: true, new FixedTenantContext(TenantA));

        _ = await Should.ThrowAsync<InvalidOperationException>(
            async () => await mtStore.TryMarkAsProcessedAsync("msg-mode-mismatch-mt", HandlerType, CancellationToken.None)
                .ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// SAFETY — a non-MT store constructed against the <em>triple</em> schema (a <c>tenant_id NOT NULL</c> column
    /// it cannot populate) fails closed on first use.
    /// </summary>
    [Fact]
    public async Task Fail_Closed_When_A_Non_Multi_Tenant_Store_Runs_The_Triple_Schema()
    {
        var tripleTable = await NewTripleTableAsync().ConfigureAwait(false);
        var nonMtStore = CreateStore(tripleTable, requireTenant: false);

        _ = await Should.ThrowAsync<InvalidOperationException>(
            async () => await nonMtStore.TryMarkAsProcessedAsync("msg-mode-mismatch-nonmt", HandlerType, CancellationToken.None)
                .ConfigureAwait(false)).ConfigureAwait(false);
    }

    // ─────────────────────────── helpers ───────────────────────────

    // Mode is RequireTenant (the only mode input); emission is driven by the fixture's actual schema (pair vs
    // triple), read at first op. tenantContext supplies the tenant VALUE for the MT isolation arm.
    [Fact]
    [Trait("Pattern", "Inbox")]
    public async Task Reject_A_Schema_Without_The_Ownership_Identity_Column()
    {
        var table = await NewPairTableAsync().ConfigureAwait(false);
        await ExecuteAsync($"ALTER TABLE {SchemaName}.{table} DROP COLUMN lease_token").ConfigureAwait(false);
        var store = CreateStore(table, requireTenant: false);
        var error = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.ValidateSchemaAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        error.Message.ShouldContain("002_AddLeaseToken.sql");
    }

    [Fact]
    [Trait("Pattern", "Inbox")]
    public async Task Reject_A_Schema_Without_The_Recovery_Disposition_Column()
    {
        var table = await NewPairTableAsync(includeRecoveryDisposition: false).ConfigureAwait(false);
        var store = CreateStore(table, requireTenant: false);
        var error = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.ValidateSchemaAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        error.Message.ShouldContain("003_AddRecoveryDisposition.sql");
    }

    [Fact]
    [Trait("Pattern", "Inbox")]
    public async Task Upgrade_Legacy_Recovery_And_Preserve_Acknowledgement_When_Migration_Replays()
    {
        var table = await NewPairTableAsync(includeRecoveryDisposition: false).ConfigureAwait(false);
        await ExecuteAsync($"ALTER TABLE {SchemaName}.{table} DROP COLUMN lease_token").ConfigureAwait(false);
        await ExecuteAsync(
            $"INSERT INTO {SchemaName}.{table} (message_id, handler_type, message_type, payload, metadata, received_at, status, retry_count, last_error, last_attempt_at) " +
            "VALUES ('legacy-recovery', 'TestHandler', 'LegacyMessage', decode('0102ff', 'hex'), '{\"seed\":\"kept\"}'::jsonb, " +
            "TIMESTAMPTZ '2020-01-02 03:04:05+00', 3, 7, 'legacy-failure', NULL)").ConfigureAwait(false);

        await using (var connection = _fixture.CreateConnection())
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await using var read = connection.CreateCommand();
            read.CommandText =
                $"SELECT COUNT(*) FROM {SchemaName}.{table} WHERE message_id = 'legacy-recovery' AND handler_type = 'TestHandler' " +
                "AND status = 3 AND retry_count = 7 AND last_attempt_at IS NULL AND payload = decode('0102ff', 'hex') " +
                "AND metadata = '{\"seed\":\"kept\"}'::jsonb AND received_at = TIMESTAMPTZ '2020-01-02 03:04:05+00'";
            Convert.ToInt32(await read.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture)
                .ShouldBe(1, "the legacy row must exist with its fixed payload, count, reception time and null last-attempt time before upgrading");
        }

        string[] ReadMigration(string name) =>
            [ShippedSchemaScript.Read("src/Excalibur/Excalibur.Inbox.Postgres/Scripts/" + name)
                .Replace("public.inbox_messages", $"{SchemaName}.{table}", StringComparison.Ordinal)];

        var ownershipMigration = ReadMigration("002_AddLeaseToken.sql");
        var recoveryMigration = ReadMigration("003_AddRecoveryDisposition.sql");
        foreach (var sql in ownershipMigration.Concat(recoveryMigration))
        {
            await ExecuteAsync(sql).ConfigureAwait(false);
        }

        var store = CreateStore(table, requireTenant: false);
        await store.ValidateSchemaAsync(CancellationToken.None).ConfigureAwait(false);
        var upgraded = (await store.GetEntryAsync("legacy-recovery", HandlerType, CancellationToken.None)
            .ConfigureAwait(false)).ShouldNotBeNull();
        upgraded.MessageType.ShouldBe("LegacyMessage");
        upgraded.Status.ShouldBe(InboxStatus.Failed);
        upgraded.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.None);
        upgraded.RetryCount.ShouldBe(7);
        upgraded.LastAttemptAt.ShouldBeNull();
        upgraded.LastError.ShouldBe("legacy-failure");
        upgraded.ReceivedAt.ShouldBe(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero));
        upgraded.Payload.ShouldBe(new byte[] { 1, 2, 255 });
        upgraded.Metadata["seed"].ShouldBeOfType<System.Text.Json.JsonElement>().GetString().ShouldBe("kept");
        var olderThan = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var recovery = await store.GetAllTenantsRecoveryEntriesAsync(olderThan, 10, CancellationToken.None).ConfigureAwait(false);
        recovery.ShouldContain(entry => entry.MessageId == upgraded.MessageId && entry.HandlerType == HandlerType);

        // This isolated table has no competing lifecycle writer; admin finalization's exclusion precondition holds.
        (await store.RecordRecoveryDispositionAsync(
            KeyedTenantPartition.FromStoredValue(upgraded.TenantId), upgraded.MessageId, HandlerType, 7,
            InboxRecoveryDisposition.DeadLetterAcknowledged, recordFailure: false, "acknowledged", CancellationToken.None)
            .ConfigureAwait(false)).ShouldBeTrue();

        foreach (var sql in recoveryMigration)
        {
            await ExecuteAsync(sql).ConfigureAwait(false);
        }

        var replayed = (await store.GetEntryAsync(upgraded.MessageId, HandlerType, CancellationToken.None)
            .ConfigureAwait(false)).ShouldNotBeNull();
        replayed.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.DeadLetterAcknowledged);
        replayed.Status.ShouldBe(InboxStatus.Failed);
        replayed.RetryCount.ShouldBe(7);
        replayed.LastAttemptAt.ShouldBeNull();
        replayed.LastError.ShouldBe("acknowledged");
        replayed.ReceivedAt.ShouldBe(upgraded.ReceivedAt);
        replayed.Payload.ShouldBe(upgraded.Payload);
        replayed.Metadata["seed"].ShouldBeOfType<System.Text.Json.JsonElement>().GetString().ShouldBe("kept");
        (await store.GetAllTenantsRecoveryEntriesAsync(olderThan, 10, CancellationToken.None).ConfigureAwait(false))
            .ShouldBeEmpty();

        var fresh = await store.CreateEntryAsync(
            "fresh-recovery", HandlerType, "NewMessage", [4, 5], new Dictionary<string, object>(), CancellationToken.None)
            .ConfigureAwait(false);
        fresh.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.None);
        (await store.GetEntryAsync(fresh.MessageId, HandlerType, CancellationToken.None).ConfigureAwait(false))
            .ShouldNotBeNull().RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.None);
    }

    private PostgresInboxStore CreateStore(string tableName, bool requireTenant, ITenantContext? tenantContext = null)
    {
        _fixture.DockerAvailable.ShouldBeTrue(
            "Postgres container must be available — this deployment-mode boundary lock runs against real " +
            "infrastructure and is never skipped (Infra=Required).");

        var options = new PostgresInboxOptions
        {
            ConnectionString = _fixture.ConnectionString,
            SchemaName = SchemaName,
            TableName = tableName,
        };

        return new PostgresInboxStore(
            () => new NpgsqlConnection(_fixture.ConnectionString),
            options,
            NullLogger<PostgresInboxStore>.Instance,
            tenantContext ?? UntenantedTestTenantContext.Instance,
            Options.Create(new TenantContextOptions { RequireTenant = requireTenant }));
    }

    // Non-MT (single-tenant) shipped shape: pair PK, NO tenant_id column. Mirrors 001_CreateInboxSchema.sql.
    private async Task<string> NewPairTableAsync(bool includeRecoveryDisposition = true)
    {
        var table = "inbox_pair_" + Guid.NewGuid().ToString("N");
        var columns = includeRecoveryDisposition
            ? SharedColumns
            : SharedColumns.Replace("recovery_disposition INTEGER NOT NULL DEFAULT 0, ", string.Empty, StringComparison.Ordinal);
        await ExecuteAsync(
            $"CREATE TABLE {SchemaName}.{table} ({columns}, " +
            $"CONSTRAINT pk_{table} PRIMARY KEY (message_id, handler_type));").ConfigureAwait(false);
        return table;
    }

    // MT shipped shape: triple PK, tenant_id NOT NULL. Mirrors 001_CreateInboxSchema.MultiTenant.sql.
    private async Task<string> NewTripleTableAsync()
    {
        var table = "inbox_triple_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            $"CREATE TABLE {SchemaName}.{table} ({SharedColumns}, " +
            $"tenant_id TEXT NOT NULL, " +
            $"CONSTRAINT pk_{table} PRIMARY KEY (message_id, handler_type, tenant_id));").ConfigureAwait(false);
        return table;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// An <see cref="ITenantContext"/> resolving one fixed tenant, implemented directly against the interface so
    /// the arm binds the contract rather than an inherited convenience (<c>testing-patterns §3</c> fixture-shape).
    /// </summary>
    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;

        public bool HasTenant => !string.IsNullOrWhiteSpace(tenantId);
    }
}
