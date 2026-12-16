// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Transactions;

using Excalibur.Data.SqlServer;

using Microsoft.Data.SqlClient;

using SqlStore = Excalibur.Cdc.BackfillVerification.SqlServerCdcBackfillCutoverExercise.Store;

namespace Excalibur.Cdc.BackfillVerification;

/// <summary>Real SQL helper contract checks shared by the integration suite and the published native probe.</summary>
[SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "One shared provider/native exercise binds SQL schema, independently blocked sessions, typed mappings, and observable target outcomes; no simulated provider replaces these boundaries.")]
internal static class SqlServerBackfillStoreExercise
{
    internal const int ExpectedChecks = 66;

    internal static async Task<int> RunAsync(string masterConnectionString, CancellationToken cancellationToken)
    {
        var database = "BackfillStoreProbe" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var master = new SqlStore(masterConnectionString);
        await master.ExecuteAsync($"CREATE DATABASE [{database}];", cancellationToken).ConfigureAwait(false);
        try
        {
            await master.ExecuteAsync($"ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON;", cancellationToken).ConfigureAwait(false);
            var sql = new SqlStore(new SqlConnectionStringBuilder(masterConnectionString)
            {
                InitialCatalog = database,
                ApplicationName = database,
            }.ConnectionString);
            var proof = new Proof(sql);
            await sql.ExecuteAsync("""
                CREATE TABLE dbo.Coverage(
                    TenantId nvarchar(32) COLLATE Latin1_General_100_CI_AS NOT NULL,
                    Id int NOT NULL, Payload nvarchar(80) NULL,
                    IsDeleted bit NOT NULL,
                    CONSTRAINT PK_Coverage PRIMARY KEY(TenantId,Id),
                    CONSTRAINT CK_Coverage_Payload CHECK(Payload<>N'reject'));
                CREATE UNIQUE INDEX UX_Coverage_Payload ON dbo.Coverage(Payload) WHERE Payload IS NOT NULL;
                INSERT dbo.Coverage VALUES(N'Tenant-A',1,N'newer',0),(N'Tenant-A',2,NULL,1);
                """, cancellationToken).ConfigureAwait(false);
            var target = await CreateAsync(sql, "Coverage", cancellationToken).ConfigureAwait(false);
            await VerifyCoverageAsync(proof, target, cancellationToken).ConfigureAwait(false);
            await VerifyRacesAsync(proof, target, cancellationToken).ConfigureAwait(false);
            await VerifyErrorsAsync(proof, target, cancellationToken).ConfigureAwait(false);
            await VerifySchemaAsync(proof, cancellationToken).ConfigureAwait(false);
            await VerifyTypedKeysAsync(proof, cancellationToken).ConfigureAwait(false);
            await VerifyLeastPrivilegeAsync(proof, master, database, cancellationToken).ConfigureAwait(false);
            return proof.Checks;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];", cleanup.Token)
                .ConfigureAwait(false);
        }
    }

    private static SqlServerBackfillOptions<Row> Options(string table, int batchSize = 256) => new("dbo", table, "IsDeleted",
        [new("TenantId", SqlDbType.NVarChar, static row => row.TenantId, size: 32), new("Id", SqlDbType.Int, static row => row.Id)],
        [new("Payload", SqlDbType.NVarChar, static row => row.Payload, size: 80)], batchSize: batchSize);

    private static Task<SqlServerBackfillStore<Row>> CreateAsync(SqlStore sql, string table, CancellationToken cancellationToken) =>
        SqlServerBackfillStore<Row>.CreateAsync(() => new SqlConnection(sql.ConnectionString), Options(table), cancellationToken);

    private static async Task VerifyCoverageAsync(Proof proof, SqlServerBackfillStore<Row> target, CancellationToken cancellationToken)
    {
        proof.Check(await target.ExistsAsync(new("Tenant-A", 1, null), cancellationToken).ConfigureAwait(false), "live coverage");
        proof.Check(await target.ExistsAsync(new("Tenant-A", 2, null), cancellationToken).ConfigureAwait(false), "tombstone coverage");
        proof.Check(!await target.ExistsAsync(new("Tenant-B", 1, null), cancellationToken).ConfigureAwait(false), "composite tenant isolation");
        proof.Check((await target.ExistsBatchAsync([], cancellationToken).ConfigureAwait(false)).Count == 0, "empty coverage");
        Row[] shuffled = [new("Tenant-B", 1, null), new("tenant-a", 2, null), new("Tenant-A ", 1, null),
            new("Tenant-A", 9, null), new("Tenant-A", 2, null), new("Tenant-B", 1, null)];
        var covered = await target.ExistsBatchAsync(shuffled, cancellationToken).ConfigureAwait(false);
        proof.Check(covered.SequenceEqual(new[] { false, true, true, false, true, false }), "SQL collation, padding, duplicate positions and order");
        var many = Enumerable.Range(0, 1105).Select(static index => new Row(index % 3 == 0 ? "Tenant-B" : "Tenant-A", index % 2 + 1, null)).ToArray();
        var largeBatch = await SqlServerBackfillStore<Row>.CreateAsync(() => new SqlConnection(proof.Sql.ConnectionString),
            Options("Coverage", batchSize: 1500), cancellationToken).ConfigureAwait(false);
        var chunked = await largeBatch.ExistsBatchAsync(many, cancellationToken).ConfigureAwait(false);
        proof.Check(chunked.Count == many.Length && chunked.Select(static (value, index) => value == (index % 3 != 0)).All(static matches => matches),
            "composite batch crosses the 2000-parameter boundary without losing positions");
        proof.Check(!await target.TryInsertIfMissingAsync(new("Tenant-A", 1, "stale"), cancellationToken).ConfigureAwait(false), "existing insert outcome");
        proof.Check(await proof.Sql.CountAsync("SELECT COUNT(*) FROM dbo.Coverage WHERE TenantId=N'Tenant-A' AND Id=1 AND Payload=N'newer' AND IsDeleted=0;",
            cancellationToken).ConfigureAwait(false) == 1, "existing payload preserved");
        proof.Check(!await target.TryInsertIfMissingAsync(new("Tenant-A", 2, "resurrection"), cancellationToken).ConfigureAwait(false), "tombstone insert outcome");
        proof.Check(await target.TryInsertIfMissingAsync(new("Tenant-B", 1, "other-tenant"), cancellationToken).ConfigureAwait(false), "other tenant insert applies");
        proof.Check(!await target.TryInsertIfMissingAsync(new("Tenant-B", 1, "repeat"), cancellationToken).ConfigureAwait(false), "retry is covered");
        await target.MarkDeletedAsync(new("Tenant-A", 1, "ignored-delete-payload"), cancellationToken).ConfigureAwait(false);
        proof.Check(await proof.Sql.CountAsync("SELECT COUNT(*) FROM dbo.Coverage WHERE TenantId=N'Tenant-A' AND Id=1 AND Payload=N'newer' AND IsDeleted=1;",
            cancellationToken).ConfigureAwait(false) == 1, "delete preserves existing payload");
        await target.MarkDeletedAsync(new("Tenant-A", 99, "must-not-be-inserted"), cancellationToken).ConfigureAwait(false);
        await target.MarkDeletedAsync(new("Tenant-A", 99, null), cancellationToken).ConfigureAwait(false);
        proof.Check(await proof.Sql.CountAsync("SELECT COUNT(*) FROM dbo.Coverage WHERE TenantId=N'Tenant-A' AND Id=99 AND Payload IS NULL AND IsDeleted=1;",
            cancellationToken).ConfigureAwait(false) == 1, "absent delete inserts only key and marker, retry keeps one tombstone");
        await proof.Sql.ExecuteAsync("""
            CREATE TABLE dbo.BinaryCoverage(TenantId nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
                Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id));
            INSERT dbo.BinaryCoverage VALUES(N'Case',1,N'original-case',0);
            """, cancellationToken).ConfigureAwait(false);
        var binary = await CreateAsync(proof.Sql, "BinaryCoverage", cancellationToken).ConfigureAwait(false);
        var binaryCoverage = await binary.ExistsBatchAsync([new("Case", 1, null), new("case", 1, null), new("Case ", 1, null)], cancellationToken)
            .ConfigureAwait(false);
        proof.Check(binaryCoverage.SequenceEqual(new[] { true, false, true }), "BIN2 preserves case distinction and SQL trailing-space padding");
        proof.Check(await binary.TryInsertIfMissingAsync(new("case", 1, "different-case"), cancellationToken).ConfigureAwait(false),
            "BIN2 treats a differently cased key as an independent insertion");
    }

    private static async Task VerifyRacesAsync(Proof proof, SqlServerBackfillStore<Row> target, CancellationToken cancellationToken)
    {
        var stale = new Row("race", 1, "old-history");
        proof.Check(!await target.ExistsAsync(stale, cancellationToken).ConfigureAwait(false), "stale update begins absent");
        await proof.Sql.ExecuteAsync("INSERT dbo.Coverage VALUES(N'race',1,N'new-CDC',0);", cancellationToken).ConfigureAwait(false);
        proof.Check(!await target.TryInsertIfMissingAsync(stale, cancellationToken).ConfigureAwait(false), "stale negative cannot overwrite new write");
        proof.Check(await proof.Sql.CountAsync("SELECT COUNT(*) FROM dbo.Coverage WHERE TenantId=N'race' AND Id=1 AND Payload=N'new-CDC' AND IsDeleted=0;",
            cancellationToken).ConfigureAwait(false) == 1, "stale update final state");
        var deleted = new Row("race", 2, "deleted-history");
        proof.Check(!await target.ExistsAsync(deleted, cancellationToken).ConfigureAwait(false), "stale delete begins absent");
        await target.MarkDeletedAsync(deleted, cancellationToken).ConfigureAwait(false);
        proof.Check(!await target.TryInsertIfMissingAsync(deleted, cancellationToken).ConfigureAwait(false), "stale negative cannot resurrect delete");

        await using var blocker = new SqlConnection(proof.Sql.ConnectionString);
        await blocker.OpenAsync(cancellationToken).ConfigureAwait(false);
        var sessionId = await SessionIdAsync(blocker, cancellationToken).ConfigureAwait(false);
        await using (var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await LockKeyAsync(blocker, transaction, 3, cancellationToken).ConfigureAwait(false);
            var first = target.TryInsertIfMissingAsync(new("race", 3, "winner-one"), cancellationToken);
            var second = target.TryInsertIfMissingAsync(new("race", 3, "winner-two"), cancellationToken);
            await WaitForBlockedAsync(proof.Sql, sessionId, 2, cancellationToken).ConfigureAwait(false);
            proof.Check(!first.IsCompleted && !second.IsCompleted, "both insert competitors reached SQL while lock held");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            var outcomes = await Task.WhenAll(first, second).ConfigureAwait(false);
            proof.Check(outcomes.Count(static value => value) == 1, "exactly one concurrent insert applies");
        }
        proof.Check(await proof.Sql.CountAsync("SELECT COUNT(*) FROM dbo.Coverage WHERE TenantId=N'race' AND Id=3 AND IsDeleted=0;",
            cancellationToken).ConfigureAwait(false) == 1, "concurrent inserts leave one target");
        await using (var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await LockKeyAsync(blocker, transaction, 4, cancellationToken).ConfigureAwait(false);
            var insert = target.TryInsertIfMissingAsync(new("race", 4, "competing-history"), cancellationToken);
            var remove = target.MarkDeletedAsync(new("race", 4, null), cancellationToken);
            await WaitForBlockedAsync(proof.Sql, sessionId, 2, cancellationToken).ConfigureAwait(false);
            proof.Check(!insert.IsCompleted && !remove.IsCompleted, "insert and delete reached SQL while lock held");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(insert, remove).ConfigureAwait(false);
        }
        proof.Check(await proof.Sql.CountAsync("SELECT COUNT(*) FROM dbo.Coverage WHERE TenantId=N'race' AND Id=4 AND IsDeleted=1;",
            cancellationToken).ConfigureAwait(false) == 1, "either concurrent serialization leaves retained tombstone");
        proof.Check(!await target.TryInsertIfMissingAsync(new("race", 4, "retry-history"), cancellationToken).ConfigureAwait(false), "post-race retry cannot resurrect");
        proof.Check(await target.TryInsertIfMissingAsync(new("race", 5, "insert-before-delete"), cancellationToken).ConfigureAwait(false), "reverse ordering starts with live insert");
        await target.MarkDeletedAsync(new("race", 5, null), cancellationToken).ConfigureAwait(false);
        proof.Check(!await target.TryInsertIfMissingAsync(new("race", 5, "later-retry"), cancellationToken).ConfigureAwait(false), "insert then delete remains covered");
    }

    private static async Task VerifyErrorsAsync(Proof proof, SqlServerBackfillStore<Row> target, CancellationToken cancellationToken)
    {
        await ExpectSqlAsync(() => target.TryInsertIfMissingAsync(new("errors", 1, "new-CDC"), cancellationToken), 2601, 2627).ConfigureAwait(false);
        proof.Check(!await target.ExistsAsync(new("errors", 1, null), cancellationToken).ConfigureAwait(false), "unrelated unique violation is an error and rolls back");
        await ExpectSqlAsync(() => target.TryInsertIfMissingAsync(new("errors", 2, "reject"), cancellationToken), 547).ConfigureAwait(false);
        proof.Check(!await target.ExistsAsync(new("errors", 2, null), cancellationToken).ConfigureAwait(false), "check violation is an error and rolls back");
        proof.Check(await target.TryInsertIfMissingAsync(new("errors", 2, "valid-after-error"), cancellationToken).ConfigureAwait(false), "fresh operation succeeds after rollback");
        await ExpectAsync<ArgumentException>(() => target.TryInsertIfMissingAsync(new(null, 3, null), cancellationToken)).ConfigureAwait(false);
        proof.Check(!await target.ExistsAsync(new("errors", 3, null), cancellationToken).ConfigureAwait(false), "null key rejected");
        await ExpectAsync<ArgumentException>(() => target.TryInsertIfMissingAsync(new(new string('x', 33), 4, null), cancellationToken)).ConfigureAwait(false);
        proof.Check(!await target.ExistsAsync(new(new string('x', 32), 4, null), cancellationToken).ConfigureAwait(false), "oversized key not truncated");
        await ExpectAsync<ArgumentException>(() => target.TryInsertIfMissingAsync(new("errors", 5, new string('x', 81)), cancellationToken)).ConfigureAwait(false);
        proof.Check(!await target.ExistsAsync(new("errors", 5, null), cancellationToken).ConfigureAwait(false), "oversized payload not truncated");
        const string hostile = "x'); DROP TABLE dbo.Coverage;--";
        proof.Check(await target.TryInsertIfMissingAsync(new(hostile, 6, "parameter-data"), cancellationToken).ConfigureAwait(false), "hostile string remains parameter data");

        await using var blocker = new SqlConnection(proof.Sql.ConnectionString);
        await blocker.OpenAsync(cancellationToken).ConfigureAwait(false);
        var sessionId = await SessionIdAsync(blocker, cancellationToken).ConfigureAwait(false);
        await using (var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await LockKeyAsync(blocker, transaction, 6, cancellationToken).ConfigureAwait(false);
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pending = target.TryInsertIfMissingAsync(new("race", 6, "canceled-before-write"), canceled.Token);
            await WaitForBlockedAsync(proof.Sql, sessionId, 1, cancellationToken).ConfigureAwait(false);
            await canceled.CancelAsync().ConfigureAwait(false);
            await ExpectCancellationAsync(pending, canceled.Token).ConfigureAwait(false);
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        proof.Check(!await target.ExistsAsync(new("race", 6, null), cancellationToken).ConfigureAwait(false), "cancellation while blocked leaves no committed write");
        proof.Check(await target.TryInsertIfMissingAsync(new("race", 6, "retry-after-cancellation"), cancellationToken).ConfigureAwait(false), "cancellation releases resources for retry");
        await using (var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var insert = SqlStore.Command(blocker, "INSERT dbo.Coverage VALUES(N'race',7,N'uncommitted',0);");
            insert.Transaction = transaction;
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var pendingCoverage = target.ExistsAsync(new("race", 7, null), cancellationToken);
            await WaitForBlockedAsync(proof.Sql, sessionId, 1, cancellationToken).ConfigureAwait(false);
            proof.Check(!pendingCoverage.IsCompleted, "coverage uses locking read even when database has RCSI enabled");
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            proof.Check(!await pendingCoverage.ConfigureAwait(false), "rolled-back row never becomes coverage");
        }
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await ExpectAsync<InvalidOperationException>(() => target.ExistsAsync(new("Tenant-A", 1, null), cancellationToken)).ConfigureAwait(false);
            await ExpectAsync<InvalidOperationException>(() => CreateAsync(proof.Sql, "Coverage", cancellationToken)).ConfigureAwait(false);
        }
        proof.Check(await target.ExistsAsync(new("Tenant-A", 1, null), cancellationToken).ConfigureAwait(false), "ambient transactions refused without damaging independent operation");
        await using var open = new SqlConnection(proof.Sql.ConnectionString);
        await open.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExpectAsync<InvalidOperationException>(() => SqlServerBackfillStore<Row>.CreateAsync(() => open, Options("Coverage"), cancellationToken)).ConfigureAwait(false);
        proof.Check(true, "open factory connection refused");
    }

    private static async Task VerifySchemaAsync(Proof proof, CancellationToken cancellationToken)
    {
        await proof.Sql.ExecuteAsync("""
            CREATE TABLE dbo.BadNoUnique(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL);
            CREATE TABLE dbo.BadPartialKey(TenantId nvarchar(32) NOT NULL,Id int NOT NULL UNIQUE,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL);
            CREATE TABLE dbo.BadNullableKey(TenantId nvarchar(32) NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,UNIQUE(TenantId,Id));
            CREATE TABLE dbo.BadFiltered(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL);
            CREATE UNIQUE INDEX UX_BadFiltered ON dbo.BadFiltered(TenantId,Id) WHERE IsDeleted=0;
            CREATE TABLE dbo.BadDisabled(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL);
            CREATE UNIQUE INDEX UX_BadDisabled ON dbo.BadDisabled(TenantId,Id);
            ALTER INDEX UX_BadDisabled ON dbo.BadDisabled DISABLE;
            CREATE TABLE dbo.BadMarkerKey(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id,IsDeleted));
            CREATE TABLE dbo.BadMarker(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted int NOT NULL,PRIMARY KEY(TenantId,Id));
            CREATE TABLE dbo.BadNullableMarker(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NULL,PRIMARY KEY(TenantId,Id));
            CREATE TABLE dbo.BadRequiredPayload(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NOT NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id));
            CREATE TABLE dbo.BadIdentity(TenantId nvarchar(32) NOT NULL,Id int IDENTITY NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id));
            CREATE TABLE dbo.BadComputed(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload AS CONVERT(nvarchar(80),Id),IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id));
            CREATE TABLE dbo.BadIgnoreDuplicates(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id) WITH(IGNORE_DUP_KEY=ON));
            CREATE TABLE dbo.BadExtraIgnore(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id));
            CREATE UNIQUE INDEX UX_BadExtraIgnore ON dbo.BadExtraIgnore(Payload) WITH(IGNORE_DUP_KEY=ON);
            CREATE TABLE dbo.BadTrigger(TenantId nvarchar(32) NOT NULL,Id int NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,PRIMARY KEY(TenantId,Id));
            """, cancellationToken).ConfigureAwait(false);
        await proof.Sql.ExecuteAsync("CREATE TRIGGER dbo.BadTrigger_Insert ON dbo.BadTrigger AFTER INSERT AS BEGIN SET NOCOUNT ON; END;",
            cancellationToken).ConfigureAwait(false);
        foreach (var table in new[] { "BadNoUnique", "BadPartialKey", "BadNullableKey", "BadFiltered", "BadDisabled", "BadMarkerKey", "BadMarker",
            "BadNullableMarker", "BadRequiredPayload", "BadIdentity", "BadComputed", "BadIgnoreDuplicates", "BadExtraIgnore", "BadTrigger" })
        {
            await ExpectAsync<InvalidOperationException>(() => CreateAsync(proof.Sql, table, cancellationToken)).ConfigureAwait(false);
            proof.Check(true, "startup schema refusal: " + table);
        }
        await proof.Sql.ExecuteAsync("DISABLE TRIGGER dbo.BadTrigger_Insert ON dbo.BadTrigger;", cancellationToken).ConfigureAwait(false);
        var disabledTrigger = await CreateAsync(proof.Sql, "BadTrigger", cancellationToken).ConfigureAwait(false);
        proof.Check(await disabledTrigger.TryInsertIfMissingAsync(new("safe", 1, null), cancellationToken).ConfigureAwait(false), "disabled trigger does not prevent valid startup");
    }

    private static async Task VerifyTypedKeysAsync(Proof proof, CancellationToken cancellationToken)
    {
        await proof.Sql.ExecuteAsync("""
            CREATE TABLE dbo.TypedKeys(TenantId uniqueidentifier NOT NULL,Number bigint NOT NULL,Token varbinary(8) NOT NULL,
                Enabled bit NOT NULL,Small smallint NOT NULL,Tiny tinyint NOT NULL,Payload nvarchar(80) NULL,IsDeleted bit NOT NULL,
                PRIMARY KEY(TenantId,Number,Token,Enabled,Small,Tiny));
            """, cancellationToken).ConfigureAwait(false);
        var options = new SqlServerBackfillOptions<TypedRow>("dbo", "TypedKeys", "IsDeleted",
            [new("TenantId", SqlDbType.UniqueIdentifier, static row => row.TenantId), new("Number", SqlDbType.BigInt, static row => row.Number),
                new("Token", SqlDbType.VarBinary, static row => row.Token, size: 8), new("Enabled", SqlDbType.Bit, static row => row.Enabled),
                new("Small", SqlDbType.SmallInt, static row => row.Small), new("Tiny", SqlDbType.TinyInt, static row => row.Tiny)],
            [new("Payload", SqlDbType.NVarChar, static row => row.Payload, size: 80)]);
        var mutateOnFactory = false;
        byte[] bytes = [1, 2, 3];
        SqlConnection Factory()
        {
            if (mutateOnFactory)
            {
                bytes[0] = 9;
            }
            return new SqlConnection(proof.Sql.ConnectionString);
        }
        var target = await SqlServerBackfillStore<TypedRow>.CreateAsync(Factory, options, cancellationToken).ConfigureAwait(false);
        var row = new TypedRow(Guid.NewGuid(), long.MaxValue, bytes, true, short.MinValue, byte.MaxValue, "typed");
        proof.Check(await target.TryInsertIfMissingAsync(row, cancellationToken).ConfigureAwait(false), "exact CLR types retain values");
        mutateOnFactory = true;
        proof.Check(await target.ExistsAsync(row, cancellationToken).ConfigureAwait(false), "binary key snapshot precedes connection factory mutation");
        mutateOnFactory = false;
        proof.Check(!await target.ExistsAsync(row, cancellationToken).ConfigureAwait(false), "mutated binary key is a different identity on next operation");
        var original = row with { Token = [1, 2, 3] };
        await target.MarkDeletedAsync(original, cancellationToken).ConfigureAwait(false);
        proof.Check(!await target.TryInsertIfMissingAsync(original, cancellationToken).ConfigureAwait(false), "typed key tombstone blocks retry");
        proof.Check((await target.ExistsBatchAsync([row, original, original], cancellationToken).ConfigureAwait(false)).SequenceEqual(new[] { false, true, true }),
            "binary composite coverage preserves duplicate positions");
    }

    private static async Task VerifyLeastPrivilegeAsync(Proof proof, SqlStore master, string database, CancellationToken cancellationToken)
    {
        var login = database + "User";
        const string password = "Backfill-Provider-Only@123";
        await master.ExecuteAsync($"CREATE LOGIN [{login}] WITH PASSWORD=N'{password}', CHECK_POLICY=OFF;", cancellationToken).ConfigureAwait(false);
        var limitedConnectionString = new SqlConnectionStringBuilder(proof.Sql.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = login,
            Password = password,
        }.ConnectionString;
        try
        {
            await proof.Sql.ExecuteAsync($"""
                CREATE USER [{login}] FOR LOGIN [{login}];
                GRANT SELECT,INSERT,UPDATE ON OBJECT::dbo.Coverage TO [{login}];
                GRANT SELECT,INSERT,UPDATE ON OBJECT::dbo.BadTrigger TO [{login}];
                GRANT SELECT,INSERT,UPDATE ON OBJECT::dbo.BadIgnoreDuplicates TO [{login}];
                ENABLE TRIGGER dbo.BadTrigger_Insert ON dbo.BadTrigger;
                """, cancellationToken).ConfigureAwait(false);
            var limited = new SqlStore(limitedConnectionString);
            proof.Check(await limited.CountAsync("SELECT HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'VIEW DEFINITION');", cancellationToken).ConfigureAwait(false) == 0,
                "least-privilege login has no database VIEW DEFINITION");
            var target = await CreateAsync(limited, "Coverage", cancellationToken).ConfigureAwait(false);
            proof.Check(await target.ExistsAsync(new("Tenant-A", 1, null), cancellationToken).ConfigureAwait(false), "DML permission exposes sufficient valid schema metadata");
            proof.Check(await target.TryInsertIfMissingAsync(new("limited", 1, "limited-writer"), cancellationToken).ConfigureAwait(false), "least-privilege login writes through validated store");
            await ExpectAsync<InvalidOperationException>(() => CreateAsync(limited, "BadTrigger", cancellationToken)).ConfigureAwait(false);
            proof.Check(true, "least-privilege startup still sees enabled trigger");
            await ExpectAsync<InvalidOperationException>(() => CreateAsync(limited, "BadIgnoreDuplicates", cancellationToken)).ConfigureAwait(false);
            proof.Check(true, "least-privilege startup still sees IGNORE_DUP_KEY");
        }
        finally
        {
            using var pool = new SqlConnection(limitedConnectionString);
            SqlConnection.ClearPool(pool);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await master.ExecuteAsync($"DROP LOGIN [{login}];", cleanup.Token).ConfigureAwait(false);
        }
    }

    private static async Task<int> SessionIdAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = SqlStore.Command(connection, "SELECT @@SPID;");
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task LockKeyAsync(SqlConnection connection, SqlTransaction transaction, int id, CancellationToken cancellationToken)
    {
        await using var command = SqlStore.Command(connection,
            "SELECT COUNT(*) FROM dbo.Coverage WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=N'race' AND Id=@id;", ("@id", id));
        command.Transaction = transaction;
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForBlockedAsync(SqlStore sql, int blockerSessionId, int expected, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (await sql.CountAsync("""
            WITH Blocked AS (
                SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id=@blocker AND wait_type LIKE N'LCK_M_%'
                UNION ALL
                SELECT r.session_id FROM sys.dm_exec_requests r JOIN Blocked b ON r.blocking_session_id=b.session_id
                    WHERE r.wait_type LIKE N'LCK_M_%'
            ) SELECT COUNT(*) FROM Blocked OPTION(MAXRECURSION 16);
            """, cancellationToken, ("@blocker", blockerSessionId)).ConfigureAwait(false) < expected)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new InvalidOperationException($"Expected {expected} independently blocked SQL operations; concurrency was not established.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false); // delay-ok: Poll the blocked-session witness; the 15s retry budget refuses continued absence.
        }
    }

    private static async Task ExpectAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException("The named refusal did not occur: " + typeof(TException).Name);
    }

    private static async Task ExpectCancellationAsync(Task pending, CancellationToken requestedCancellation)
    {
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestedCancellation.IsCancellationRequested)
        {
            Console.WriteLine("SQL_BACKFILL_CANCELLATION type=OperationCanceledException requested=true");
            return;
        }
        catch (SqlException exception) when (requestedCancellation.IsCancellationRequested && IsPinnedSqlCancellation(exception))
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"SQL_BACKFILL_CANCELLATION type=SqlException requested=true errors={exception.Errors.Count} number={exception.Number} state={exception.State} class={exception.Class}"));
            return;
        }
        throw new InvalidOperationException("The command observed blocking in SQL did not fail after requested cancellation.");
    }

    private static bool IsPinnedSqlCancellation(SqlException exception)
    {
        // SqlClient 7.1.1 TdsParser emits Number=0/State=0/Class=11 for attention acknowledgement.
        // Upstream tracks the SqlException versus OperationCanceledException behavior at dotnet/SqlClient#26.
        // Require the observed cancellation marker too: a general severe error with the same numeric shape is insufficient.
        var cancellationMarker = false;
        foreach (SqlError error in exception.Errors)
        {
            if (error.Number != 0 || error.State != 0 || error.Class != 11)
            {
                return false;
            }
            cancellationMarker |= string.Equals(error.Message, "Operation cancelled by user.", StringComparison.Ordinal);
        }
        return cancellationMarker;
    }

    private static async Task ExpectSqlAsync(Func<Task> action, params int[] numbers)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (SqlException exception) when (numbers.Contains(exception.Number))
        {
            return;
        }
        throw new InvalidOperationException("The expected SQL constraint violation did not propagate.");
    }

    private sealed record Row(string? TenantId, int Id, string? Payload);
    private sealed record TypedRow(Guid TenantId, long Number, byte[] Token, bool Enabled, short Small, byte Tiny, string? Payload);

    private sealed class Proof(SqlStore sql)
    {
        internal SqlStore Sql { get; } = sql;
        internal int Checks { get; private set; }

        internal void Check(bool condition, string name)
        {
            if (!condition)
            {
                throw new InvalidOperationException("SQL backfill helper acceptance failed: " + name);
            }
            Checks++;
        }
    }
}
