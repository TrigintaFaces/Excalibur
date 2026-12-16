// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.Dispatch;
using Excalibur.Inbox.Oracle;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Oracle.ManagedDataAccess.Client;

using Shouldly;

using Tests.Shared.Helpers;

using Xunit;

#pragma warning disable CA2100 // SQL uses compile-time-const columns + fixed table names in a test fixture.

namespace Excalibur.Inbox.Oracle.Tests;

/// <summary>
/// Real-Oracle lock for the Design-A column-agnostic-per-deployment tenant contract on
/// <see cref="OracleInboxStore"/> (guide §RULING 2A): the single-tenant NON-MT read/claim path on the pair
/// schema plus the deployment-mode ↔ physical-schema fail-closed handshake. The multi-tenant isolation
/// dimension is owned by <see cref="OracleInboxStoreTenantIsolationShould"/> (not repeated here — <c>karpathy</c>).
/// </summary>
/// <remarks>
/// The non-MT read arm is the RED-detection lock for the SELECT-list emission gap: a read path that projects
/// the tenant column unconditionally throws <c>ORA-00904 (invalid identifier)</c> on the no-column default
/// schema. Real infrastructure is a hard requirement — never skipped (<c>Infra=Required</c>).
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Database", "Oracle")]
[Trait("Infra", "Required")]
[Collection(OracleInboxTestCollection.CollectionName)]
public sealed class OracleInboxStoreDeploymentModeShould
{
    private const string HandlerType = "TestHandler";
    private const string TenantA = "tenant-A";
    private const string PairTable = "INBOX_DM_PAIR";
    private const string TripleTable = "INBOX_DM_TRIPLE";

    // Mirrors the shipped INBOX_MESSAGES column set (the triple schema adds TenantId NOT NULL). F-5 backstop.
    private const string SharedColumns =
        "MessageId VARCHAR2(255) NOT NULL, HandlerType VARCHAR2(500) NOT NULL, MessageType VARCHAR2(500), " +
        "Payload BLOB, Metadata CLOB, ReceivedAt TIMESTAMP(7) WITH TIME ZONE NOT NULL, " +
        "ProcessedAt TIMESTAMP(7) WITH TIME ZONE, Status NUMBER(10) DEFAULT 0 NOT NULL, LastError VARCHAR2(4000), " +
        "RetryCount NUMBER(10) DEFAULT 0 NOT NULL, LastAttemptAt TIMESTAMP(7) WITH TIME ZONE, " +
        "RecoveryDisposition NUMBER(10) DEFAULT 0 NOT NULL, " +
        "LeaseToken VARCHAR2(32) NULL, NextAttemptAt TIMESTAMP(7) WITH TIME ZONE, LeaseExpiresAtUtc TIMESTAMP(7) WITH TIME ZONE, " +
        "CorrelationId VARCHAR2(255), Source VARCHAR2(255)";

    private readonly OracleInboxStoreContainerFixture _fixture;

    public OracleInboxStoreDeploymentModeShould(OracleInboxStoreContainerFixture fixture) => _fixture = fixture;

    // ─────────────── NON-MT (pair schema) ───────────────

    /// <summary>
    /// LIVENESS for the non-MT READ path — a single-tenant store reads back its own entry on the pair schema.
    /// RED-detects the SELECT-list emission gap (a projection naming the tenant column on the no-column schema).
    /// </summary>
    [Fact]
    public async Task Read_Back_A_Non_Multi_Tenant_Entry_On_The_Pair_Schema()
    {
        await EnsureTableAsync(PairTable, multiTenant: false).ConfigureAwait(false);
        var store = CreateStore(PairTable, requireTenant: false);
        const string messageId = "msg-nonmt-read";

        _ = await store.CreateEntryAsync(
            messageId, HandlerType, "TestMessage", [1, 2, 3],
            new Dictionary<string, object>(), CancellationToken.None).ConfigureAwait(false);

        var entry = await store.GetEntryAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false);
        entry.ShouldNotBeNull(
            "a single-tenant store must read back its own entry on the pair schema — the read path must not " +
            "project a tenant column the non-MT schema does not have.");
    }

    /// <summary>LIVENESS — a single-tenant store claims and deduplicates on the pair schema.</summary>
    [Fact]
    public async Task Claim_And_Dedup_A_Non_Multi_Tenant_Message_On_The_Pair_Schema()
    {
        await EnsureTableAsync(PairTable, multiTenant: false).ConfigureAwait(false);
        var store = CreateStore(PairTable, requireTenant: false);
        const string messageId = "msg-nonmt-claim";

        var first = await store.TryMarkAsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false);
        var second = await store.TryMarkAsProcessedAsync(messageId, HandlerType, CancellationToken.None).ConfigureAwait(false);

        first.ShouldBeTrue("a single-tenant store must win the first claim on the pair schema.");
        second.ShouldBeFalse("the second claim must deduplicate on the pair key.");
    }

    // ─────────────── Startup handshake (fail-closed) ───────────────

    /// <summary>SAFETY — a multi-tenant store on the pair schema fails closed on first use.</summary>
    [Fact]
    public async Task Fail_Closed_When_A_Multi_Tenant_Store_Runs_The_Pair_Schema()
    {
        await EnsureTableAsync(PairTable, multiTenant: false).ConfigureAwait(false);
        var store = CreateStore(PairTable, requireTenant: true, TenantA);

        _ = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.TryMarkAsProcessedAsync("msg-mismatch-mt", HandlerType, CancellationToken.None)
                .ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>SAFETY — a non-MT store on the triple schema fails closed on first use.</summary>
    [Fact]
    public async Task Fail_Closed_When_A_Non_Multi_Tenant_Store_Runs_The_Triple_Schema()
    {
        await EnsureTableAsync(TripleTable, multiTenant: true).ConfigureAwait(false);
        var store = CreateStore(TripleTable, requireTenant: false);

        _ = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.TryMarkAsProcessedAsync("msg-mismatch-nonmt", HandlerType, CancellationToken.None)
                .ConfigureAwait(false)).ConfigureAwait(false);
    }

    // ─────────────── helpers ───────────────

    [Fact]
    [Trait("Pattern", "Inbox")]
    public async Task Reject_A_Schema_Without_The_Ownership_Identity_Column()
    {
        var table = "INBOX_LEGACY_" + Guid.NewGuid().ToString("N")[..12];
        await EnsureTableAsync(table, multiTenant: false).ConfigureAwait(false);
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"ALTER TABLE {table} DROP COLUMN LeaseToken";
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        var store = CreateStore(table, requireTenant: false);
        var error = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.ValidateSchemaAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        error.Message.ShouldContain("002_AddLeaseToken.sql");
    }

    [Fact]
    [Trait("Pattern", "Inbox")]
    public async Task Reject_A_Schema_Without_The_Recovery_Disposition_Column()
    {
        var table = "INBOX_RECOVERY_" + Guid.NewGuid().ToString("N")[..12];
        await EnsureTableAsync(table, multiTenant: false, includeRecoveryDisposition: false).ConfigureAwait(false);
        var store = CreateStore(table, requireTenant: false);
        var error = await Should.ThrowAsync<InvalidOperationException>(
            async () => await store.ValidateSchemaAsync(CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        error.Message.ShouldContain("003_AddRecoveryDisposition.sql");
    }

    [Fact]
    [Trait("Pattern", "Inbox")]
    public async Task Upgrade_Legacy_Recovery_And_Preserve_Acknowledgement_When_Migration_Replays()
    {
        var table = "INBOX_MIGRATE_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        await EnsureTableAsync(table, multiTenant: false, includeRecoveryDisposition: false).ConfigureAwait(false);
        await ExecuteAsync($"ALTER TABLE {table} DROP COLUMN LeaseToken").ConfigureAwait(false);
        await ExecuteAsync(
            $"INSERT INTO {table} (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, Status, RetryCount, LastError, LastAttemptAt) " +
            "VALUES ('legacy-recovery', 'TestHandler', 'LegacyMessage', TO_BLOB(HEXTORAW('0102FF')), '{\"seed\":\"kept\"}', " +
            "TO_TIMESTAMP_TZ('2020-01-02 03:04:05 +00:00', 'YYYY-MM-DD HH24:MI:SS TZH:TZM'), 3, 7, 'legacy-failure', NULL)").ConfigureAwait(false);

        await using (var connection = _fixture.CreateConnection())
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await using var read = connection.CreateCommand();
            read.CommandText =
                $"SELECT COUNT(*) FROM {table} WHERE MessageId = 'legacy-recovery' AND HandlerType = 'TestHandler' " +
                "AND Status = 3 AND RetryCount = 7 AND LastAttemptAt IS NULL " +
                "AND RAWTOHEX(DBMS_LOB.SUBSTR(Payload, 3, 1)) = '0102FF' AND DBMS_LOB.GETLENGTH(Payload) = 3 " +
                "AND DBMS_LOB.SUBSTR(Metadata, 100, 1) = '{\"seed\":\"kept\"}' " +
                "AND ReceivedAt = TO_TIMESTAMP_TZ('2020-01-02 03:04:05 +00:00', 'YYYY-MM-DD HH24:MI:SS TZH:TZM')";
            Convert.ToInt32(await read.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture)
                .ShouldBe(1, "the legacy row must exist with its fixed payload, count, reception time and null last-attempt time before upgrading");
        }

        string[] ReadMigration(string name) =>
            [.. ShippedSchemaScript.ReadOracleUnits("src/Excalibur/Excalibur.Inbox.Oracle/Scripts/" + name)
                .Select(sql => sql.Replace("INBOX_MESSAGES", table, StringComparison.Ordinal))];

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

    private OracleInboxStore CreateStore(string tableName, bool requireTenant, string? tenantId = null)
    {
        _fixture.DockerAvailable.ShouldBeTrue(
            "Oracle container must be available — this deployment-mode boundary lock runs against real " +
            "infrastructure and is never skipped (Infra=Required).");

        var options = Options.Create(new OracleInboxOptions
        {
            ConnectionString = _fixture.ConnectionString,
            SchemaName = _fixture.SchemaName,
            TableName = tableName,
        });

        return new OracleInboxStore(
            options,
            NullLogger<OracleInboxStore>.Instance,
            // A non-multi-tenant deployment: the reserved untenanted term, which is exactly what this store
            // resolved when no context was registered at all. Byte-identical to the state these arms model.
            tenantId is null
                ? new FixedTenantContext(TenantScope.UntenantedSentinel)
                : new FixedTenantContext(tenantId),
            Options.Create(new TenantContextOptions { RequireTenant = requireTenant }));
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task EnsureTableAsync(string table, bool multiTenant, bool includeRecoveryDisposition = true)
    {
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);

        // Oracle has no DROP TABLE IF EXISTS — swallow ORA-00942 (table or view does not exist).
        try
        {
            await using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP TABLE {table} CASCADE CONSTRAINTS";
            _ = await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (OracleException ex) when (ex.Number == 942)
        {
            // nothing to drop.
        }

        var tenantColumn = multiTenant ? ", TenantId VARCHAR2(255) NOT NULL" : string.Empty;
        var key = multiTenant ? "(MessageId, HandlerType, TenantId)" : "(MessageId, HandlerType)";
        var columns = includeRecoveryDisposition
            ? SharedColumns
            : SharedColumns.Replace("RecoveryDisposition NUMBER(10) DEFAULT 0 NOT NULL, ", string.Empty, StringComparison.Ordinal);

        await using var create = connection.CreateCommand();
        create.CommandText =
            $"CREATE TABLE {table} ({columns}{tenantColumn}, CONSTRAINT PK_{table} PRIMARY KEY {key})";
        _ = await create.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId => tenantId;

        public bool HasTenant => !string.IsNullOrWhiteSpace(tenantId);
    }
}
