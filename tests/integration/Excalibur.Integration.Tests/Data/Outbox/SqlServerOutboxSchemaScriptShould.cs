// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.RegularExpressions;

using Microsoft.Data.SqlClient;

using Tests.Shared.Helpers;

#pragma warning disable CA2100 // Object names in the statements below are constants, not user input.

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Applies the outbox schema script the package ships the way a consumer applies it: through a plain
/// connection, with none of our tooling in the path.
/// </summary>
/// <remarks>
/// <para>
/// Every other SQL Server fixture provisions its schema through <see cref="ShippedSchemaScript"/>, which
/// resolves sqlcmd variables and strips client meta-commands before a driver ever sees the file. That is
/// correct for a fixture, and it is invisible to a consumer, who has no such helper — so for as long as the
/// shipped script needed one, our suites were green while a consumer using SSMS, Azure Data Studio, DbUp,
/// Flyway, or a connection of their own could not create the tables at all. The outbox delivers nothing
/// without those tables, which put a provisioning obstacle in front of the at-least-once guarantee on any
/// host with no sqlcmd.
/// </para>
/// <para>
/// So this reads the file with <see cref="File.ReadAllTextAsync(string, CancellationToken)"/> and splits it
/// only on <c>GO</c>, which every SQL Server runner does. Anything a helper would have removed reaches the
/// server here and fails the run, which is the point: these arms are RED against the script as it stood,
/// where the first batch dies with <c>Incorrect syntax near ':'</c>.
/// </para>
/// </remarks>
[Collection(SqlServerOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Pattern", "Schema")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerOutboxSchemaScriptShould : IClassFixture<SqlServerOutboxStoreContainerFixture>
{
	private const string ScriptPath =
		"src/Excalibur/Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql";

	private static readonly Regex BatchSeparator =
		new(@"^[ \t]*GO[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

	private readonly SqlServerOutboxStoreContainerFixture _fixture;

	/// <summary>Initializes a new instance of the <see cref="SqlServerOutboxSchemaScriptShould"/> class.</summary>
	/// <param name="fixture">The SQL Server container fixture.</param>
	public SqlServerOutboxSchemaScriptShould(SqlServerOutboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	[Fact]
	public async Task PreserveTheExpiryFloorOnRerunAndRefuseToReseedMissingHistory()
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync();
		await ApplyShippedScriptAsync(connection);
		await ScalarAsync(connection, "UPDATE dbo.OutboxSubmissions SET AdmissionExpiresAt='2099-01-01' WHERE RecordKind=0;");
		await ApplyShippedScriptAsync(connection);
		((DateTimeOffset)(await ScalarAsync(connection, "SELECT AdmissionExpiresAt FROM dbo.OutboxSubmissions WHERE RecordKind=0"))!)
			.ShouldBe(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
		await ScalarAsync(connection, "DELETE FROM dbo.OutboxSubmissions WHERE RecordKind=0;");
		var error = await Should.ThrowAsync<SqlException>(() => ApplyShippedScriptAsync(connection));
		error.Number.ShouldBe(51002);
		(await ScalarAsync(connection, "SELECT COUNT(*) FROM dbo.OutboxSubmissions WHERE RecordKind=0")).ShouldBe(0);
	}

	[Fact]
	public async Task RollBackFreshReceiptProvisioningWhenTheSeedFails()
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync();
		var script = await File.ReadAllTextAsync(ShippedSchemaScript.Resolve(ScriptPath), TestContext.Current.CancellationToken);
		var creation = BatchSeparator.Split(script).Single(batch => batch.Contains("CREATE TABLE [dbo].[OutboxSubmissions]", StringComparison.Ordinal));
		var injected = creation.Replace("VALUES (0,CONVERT", "VALUES (2,CONVERT", StringComparison.Ordinal);
		injected.ShouldNotBe(creation); // An invalid discriminator fails the shipped CHECK during seeding.
		await ScalarAsync(connection, "SET XACT_ABORT OFF;");
		(await Should.ThrowAsync<SqlException>(() => ExecuteAsync(connection, injected))).Number.ShouldBe(547);
		(await ScalarAsync(connection, "SELECT OBJECT_ID(N'[dbo].[OutboxSubmissions]',N'U')")).ShouldBe(DBNull.Value);
		(await ScalarAsync(connection, "SELECT @@TRANCOUNT")).ShouldBe(0);
		await ApplyShippedScriptAsync(connection);
		(await ScalarAsync(connection, "SELECT COUNT(*) FROM dbo.OutboxSubmissions WHERE RecordKind=0")).ShouldBe(1);
	}

	[Fact]
	public async Task RefuseAnOldReceiptSchemaWithoutInventingExpiryHistory()
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync();
		await ScalarAsync(connection, "CREATE TABLE dbo.OutboxSubmissions (ReceiptKey BINARY(32) NOT NULL PRIMARY KEY);");
		await Should.ThrowAsync<SqlException>(() => ApplyShippedScriptAsync(connection));
		(await ScalarAsync(connection, "SELECT COL_LENGTH('dbo.OutboxSubmissions','RecordKind')")).ShouldBe(DBNull.Value);
		(await ScalarAsync(connection, "SELECT COUNT(*) FROM dbo.OutboxSubmissions")).ShouldBe(0);
	}

	/// <summary>
	/// Provisions every object the outbox needs, from the shipped file, through a plain driver.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	[Fact]
	public async Task Provision_TheWholeSchema_ThroughAPlainDriver()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - the shipped-script lock is never skipped. A skipped "
			+ "arm is how a script no consumer can run stays green through a release.");

		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);

		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);

		foreach (var table in new[] { "OutboxMessages", "OutboxFence", "OutboxMessageTransports", "DeadLetterQueue", "OutboxSubmissions" })
		{
			(await ScalarAsync(connection, $"SELECT OBJECT_ID(N'[dbo].[{table}]', N'U')").ConfigureAwait(false))
				.ShouldNotBe(
					DBNull.Value,
					$"[dbo].[{table}] is created by the shipped script, and the outbox does not run without it.");
		}

		// The tenant column is what most of the script's length exists to get right, and its shape decides
		// whether a tenant predicate can fail open. Assert what landed, not that a statement ran.
		foreach (var table in new[] { "OutboxMessages", "OutboxMessageTransports", "DeadLetterQueue" })
		{
			var shape = await ScalarAsync(
				connection,
				"SELECT CONCAT(ty.name COLLATE DATABASE_DEFAULT, '|', c.max_length, '|', c.is_nullable, '|', "
				+ "c.collation_name COLLATE DATABASE_DEFAULT) "
				+ "FROM sys.columns c "
				+ "JOIN sys.types ty ON ty.user_type_id = c.user_type_id "
				+ $"WHERE c.object_id = OBJECT_ID(N'[dbo].[{table}]', N'U') AND c.name = N'TenantId'")
				.ConfigureAwait(false);

			shape.ShouldBe(
				"nvarchar|128|0|Latin1_General_BIN2",
				$"[dbo].[{table}].TenantId must land as NVARCHAR(64) NOT NULL in a binary collation. A "
				+ "case-insensitive collation lets 'Acme' match 'acme', so the tenant predicate fails open; "
				+ "a nullable column lets an unreachable row exist. max_length is in bytes, so 64 is 128.");
		}

		// LIVENESS for the indexes: a script that created every table and silently skipped every index would
		// satisfy the arms above while leaving the claim predicate to scan.
		foreach (var (table, index) in new[]
		{
			("OutboxMessages", "IX_OutboxMessages_Status_CreatedAt"),
			("OutboxMessages", "IX_OutboxMessages_Claim"),
			("DeadLetterQueue", "IX_DeadLetterQueue_EnqueuedAt"),
		})
		{
			(await ScalarAsync(
				connection,
				$"SELECT name FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[{table}]', N'U') "
				+ $"AND name = N'{index}'").ConfigureAwait(false))
				.ShouldBe(index, $"'{index}' backs a predicate the store issues on every drain.");
		}

		(await ScalarAsync(
			connection,
			"SELECT name FROM sys.key_constraints WHERE parent_object_id = "
			+ "OBJECT_ID(N'[dbo].[DeadLetterQueue]', N'U') AND name = N'PK_DeadLetterQueue'")
			.ConfigureAwait(false))
			.ShouldBe(
				"PK_DeadLetterQueue",
				"The dead-letter key is (Id, TenantId), which is what makes a replay re-enter the tenant it "
				+ "came from rather than collide with another one.");

		(await ScalarAsync(
			connection,
			"SELECT name FROM sys.foreign_keys WHERE name = N'FK_OutboxMessageTransports_OutboxMessages'")
			.ConfigureAwait(false))
			.ShouldBe(
				"FK_OutboxMessageTransports_OutboxMessages",
				"A transport row without its parent message is a delivery record for nothing.");
	}

	/// <summary>
	/// Re-applies the shipped script, which a consumer does on every deploy, and finds the schema unchanged.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Apply_Twice_WithoutChangingTheSchema(bool incompatibleSessionOptions)
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - the idempotency lock is never skipped.");

		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);

        if (incompatibleSessionOptions)
        {
            await ExecuteAsync(connection, "SET QUOTED_IDENTIFIER OFF; SET ANSI_WARNINGS OFF; SET ARITHABORT OFF; SET NUMERIC_ROUNDABORT ON;").ConfigureAwait(false);
        }
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
        (await ScalarAsync(connection, "SELECT SESSIONPROPERTY('QUOTED_IDENTIFIER')").ConfigureAwait(false)).ShouldBe(1);
        (await ScalarAsync(connection, "SELECT SESSIONPROPERTY('NUMERIC_ROUNDABORT')").ConfigureAwait(false)).ShouldBe(0);
		var afterFirst = await FingerprintAsync(connection).ConfigureAwait(false);

		// The script both creates and upgrades, so a consumer runs it against a database it has already
		// provisioned. An unguarded upgrade block throws here rather than in theirs.
        if (incompatibleSessionOptions)
        {
            await ExecuteAsync(connection, "SET QUOTED_IDENTIFIER OFF; SET ANSI_WARNINGS OFF; SET ARITHABORT OFF; SET NUMERIC_ROUNDABORT ON;").ConfigureAwait(false);
        }
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		var afterSecond = await FingerprintAsync(connection).ConfigureAwait(false);

		afterFirst.ShouldNotBeNullOrWhiteSpace(
			"An empty fingerprint would let two empty schemas compare equal, so the arm below would pass "
			+ "over a script that created nothing.");
		afterSecond.ShouldBe(afterFirst, "Re-applying the shipped script must leave the schema untouched.");
	}

	[Fact]
	public async Task UpgradeAlreadyBinaryDeadLetterKeyAndRetainBothTenantIdentities()
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await ExecuteAsync(connection, """
			ALTER TABLE dbo.DeadLetterQueue DROP CONSTRAINT PK_DeadLetterQueue;
			ALTER TABLE dbo.DeadLetterQueue DROP COLUMN TenantIdLength;
			ALTER TABLE dbo.DeadLetterQueue ADD CONSTRAINT PK_DeadLetterQueue PRIMARY KEY (Id, TenantId);
			INSERT INTO dbo.DeadLetterQueue (Id,TenantId,MessageType,Payload,Reason)
			VALUES ('00000000-0000-0000-0000-000000000001', N'tenant', N'type', 0x01, 1);
			""").ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await ExecuteAsync(connection, """
			INSERT INTO dbo.DeadLetterQueue (Id,TenantId,MessageType,Payload,Reason)
			VALUES ('00000000-0000-0000-0000-000000000001', N'tenant ', N'type', 0x02, 1);
			""").ConfigureAwait(false);
		(await ScalarAsync(connection, "SELECT COUNT(*) FROM dbo.DeadLetterQueue").ConfigureAwait(false)).ShouldBe(2);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		(await ScalarAsync(connection, "SELECT COUNT(DISTINCT TenantIdLength) FROM dbo.DeadLetterQueue").ConfigureAwait(false)).ShouldBe(2);
	}

	[Fact]
	public async Task RollBackDeadLetterKeyUpgradeWhenTenantDataCannotFit()
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await ExecuteAsync(connection, """
			ALTER TABLE dbo.DeadLetterQueue DROP CONSTRAINT PK_DeadLetterQueue;
			ALTER TABLE dbo.DeadLetterQueue DROP COLUMN TenantIdLength;
			ALTER TABLE dbo.DeadLetterQueue ALTER COLUMN TenantId NVARCHAR(255) COLLATE Latin1_General_BIN2 NOT NULL;
			ALTER TABLE dbo.DeadLetterQueue ADD CONSTRAINT PK_DeadLetterQueue PRIMARY KEY (Id, TenantId);
			INSERT INTO dbo.DeadLetterQueue (Id,TenantId,MessageType,Payload,Reason)
			VALUES (NEWID(), REPLICATE(N't', 65), N'type', 0x01, 1);
			""").ConfigureAwait(false);
		var before = await FingerprintAsync(connection).ConfigureAwait(false);
		await Should.ThrowAsync<SqlException>(() => ApplyShippedScriptAsync(connection)).ConfigureAwait(false);
		(await FingerprintAsync(connection).ConfigureAwait(false)).ShouldBe(before);
		(await ScalarAsync(connection, "SELECT DATALENGTH(TenantId) FROM dbo.DeadLetterQueue").ConfigureAwait(false)).ShouldBe(130);
		(await ScalarAsync(connection, "SELECT @@TRANCOUNT").ConfigureAwait(false)).ShouldBe(0);
	}

	[Fact]
	public async Task RejectAnUntrustedExistingTenantLengthColumnWithoutChangingItsKey()
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await ExecuteAsync(connection, """
			ALTER TABLE dbo.DeadLetterQueue DROP CONSTRAINT PK_DeadLetterQueue;
			ALTER TABLE dbo.DeadLetterQueue DROP COLUMN TenantIdLength;
			ALTER TABLE dbo.DeadLetterQueue ADD TenantIdLength AS LEN(TenantId) PERSISTED NOT NULL;
			ALTER TABLE dbo.DeadLetterQueue ADD CONSTRAINT PK_DeadLetterQueue PRIMARY KEY (Id, TenantId, TenantIdLength);
			""").ConfigureAwait(false);
		var before = await FingerprintAsync(connection).ConfigureAwait(false);
		(await Should.ThrowAsync<SqlException>(() => ApplyShippedScriptAsync(connection)).ConfigureAwait(false)).Number.ShouldBe(51000);
		(await FingerprintAsync(connection).ConfigureAwait(false)).ShouldBe(before);
		(await ScalarAsync(connection, "SELECT @@TRANCOUNT").ConfigureAwait(false)).ShouldBe(0);
	}

	[Theory]
	[InlineData("NVARCHAR(128)")]
	[InlineData("VARCHAR(64)")]
	public async Task RepairTenantColumnShapeEvenWhenLengthKeyAlreadyExists(string tenantType)
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await ExecuteAsync(connection, $"""
			ALTER TABLE dbo.DeadLetterQueue DROP CONSTRAINT PK_DeadLetterQueue;
			ALTER TABLE dbo.DeadLetterQueue DROP COLUMN TenantIdLength;
			ALTER TABLE dbo.DeadLetterQueue ALTER COLUMN TenantId {tenantType} COLLATE Latin1_General_BIN2 NOT NULL;
			ALTER TABLE dbo.DeadLetterQueue ADD TenantIdLength AS DATALENGTH(TenantId) PERSISTED NOT NULL;
			ALTER TABLE dbo.DeadLetterQueue ADD CONSTRAINT PK_DeadLetterQueue PRIMARY KEY (Id, TenantId, TenantIdLength);
			""").ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		(await ScalarAsync(connection, "SELECT CONCAT(system_type_id, '|', max_length, '|', is_nullable) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.DeadLetterQueue') AND name=N'TenantId'")
			.ConfigureAwait(false)).ShouldBe("231|128|0");
	}

	[Theory]
	[InlineData("__untenanted__ ", "__untenanted__", "__untenanted__ ")]
	[InlineData("other-tenant", "__untenanted__ ", "__untenanted__ ")]
	public async Task RepairOnlyTheExactUntenantedTransportPartition(string parentTenant, string childTenant, string expectedTenant)
	{
		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await using (var seed = new SqlCommand("""
			INSERT INTO dbo.OutboxMessages (Id, MessageType, Payload, Destination, TenantId)
			VALUES (N'parent', N'type', 0x01, N'destination', @Parent);
			INSERT INTO dbo.OutboxMessageTransports (Id, MessageId, TransportName, TenantId)
			VALUES (N'child', N'parent', N'transport', @Child);
			""", connection))
		{
			_ = seed.Parameters.AddWithValue("@Parent", parentTenant);
			_ = seed.Parameters.AddWithValue("@Child", childTenant);
			_ = await seed.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		(await ScalarAsync(connection, "SELECT TenantId FROM dbo.OutboxMessageTransports WHERE Id=N'child'")
			.ConfigureAwait(false)).ShouldBe(expectedTenant);
	}

	/// <summary>
	/// A table provisioned before the delivery count existed gains it from the shipped script, idempotently,
	/// and the real claim statement then counts every claim without touching the failure-retry column.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	[Fact]
	public async Task AddTheDeliveryCountToAnEarlierTable_AndCountEveryClaim()
	{
		_fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available - this arm is never skipped.");
		var ct = TestContext.Current.CancellationToken;

		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ExecuteAsync(connection, """
			CREATE TABLE dbo.OutboxMessages (
				Id NVARCHAR(255) NOT NULL PRIMARY KEY, MessageType NVARCHAR(500) NOT NULL,
				Payload VARBINARY(MAX) NOT NULL, Destination NVARCHAR(255) NOT NULL);
			INSERT INTO dbo.OutboxMessages (Id, MessageType, Payload, Destination) VALUES (N'old', N'type', 0x01, N'destination');
			""").ConfigureAwait(false);

		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);

		(await ScalarAsync(connection, "SELECT DeliveryCount FROM dbo.OutboxMessages WHERE Id=N'old'").ConfigureAwait(false))
			.ShouldBe(0, "the upgrade must land the column on existing rows, at zero");
		await ExecuteAsync(connection, "DELETE FROM dbo.OutboxMessages;").ConfigureAwait(false);

		var options = new Excalibur.Outbox.SqlServer.SqlServerOutboxOptions
		{
			ConnectionString = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = connection.Database }.ConnectionString,
			Processing = { LeaseTimeoutSeconds = 1 },
		};
		var store = new Excalibur.Outbox.SqlServer.SqlServerOutboxStore(
			Microsoft.Extensions.Options.Options.Create(options),
			Microsoft.Extensions.Logging.Abstractions.NullLogger<Excalibur.Outbox.SqlServer.SqlServerOutboxStore>.Instance);
		var message = new Excalibur.Dispatch.OutboundMessage("type", [1], "destination", new Dictionary<string, object>(StringComparer.Ordinal));
		await store.StageMessageAsync(message, ct).ConfigureAwait(false);

		// Each claim is abandoned, as when the publish takes the process down: nothing is ever recorded.
		(await store.GetUnsentMessagesAsync(10, ct).ConfigureAwait(false)).Single().DeliveryCount.ShouldBe(1);
		await Task.Delay(TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
		(await store.GetUnsentMessagesAsync(10, ct).ConfigureAwait(false)).Single().DeliveryCount.ShouldBe(2);

		(await ScalarAsync(connection, $"SELECT RetryCount FROM dbo.OutboxMessages WHERE Id=N'{message.Id}'").ConfigureAwait(false))
			.ShouldBe(0, "a claim is a delivery, not a recorded failure");
	}

	/// <summary>
	/// Opt-in head-of-line ordering on the shipped schema: sequence 2 of a partition key is not claimed while
	/// sequence 1 of the same key is undelivered; other keys are unaffected; off, both are claimed.
	/// </summary>
	/// <param name="enforce">Whether the option is on.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task HoldSequenceTwoBehindSequenceOne_OnlyWhenPartitionOrderIsEnforced(bool enforce)
	{
		_fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available - this arm is never skipped.");
		var ct = TestContext.Current.CancellationToken;
		await using var connection = await ConnectToAnEmptyDatabaseAsync().ConfigureAwait(false);
		await ApplyShippedScriptAsync(connection).ConfigureAwait(false);

		var options = new Excalibur.Outbox.SqlServer.SqlServerOutboxOptions
		{
			ConnectionString = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = connection.Database }.ConnectionString,
			Processing = { EnforcePartitionOrder = enforce },
		};
		var store = new Excalibur.Outbox.SqlServer.SqlServerOutboxStore(
			Microsoft.Extensions.Options.Options.Create(options),
			Microsoft.Extensions.Logging.Abstractions.NullLogger<Excalibur.Outbox.SqlServer.SqlServerOutboxStore>.Instance);
		foreach (var (id, key, sequence) in new[] { ("k1-s1", "key-1", 1L), ("k1-s2", "key-1", 2L), ("k2-s1", "key-2", 1L) })
		{
			await store.StageMessageAsync(
				new Excalibur.Dispatch.OutboundMessage("type", [1], "destination", new Dictionary<string, object>(StringComparer.Ordinal))
				{ Id = id, PartitionKey = key, SequenceNumber = sequence },
				ct).ConfigureAwait(false);
		}

		var first = (await store.GetUnsentMessagesAsync(10, ct).ConfigureAwait(false)).Select(m => m.Id).ToList();
		if (!enforce)
		{
			first.Count.ShouldBe(3, "with the option off every eligible row is claimed");
			return;
		}

		first.ShouldBe(["k1-s1", "k2-s1"], ignoreOrder: true, "only the head of each key may be claimed");
		(await store.GetUnsentMessagesAsync(10, ct).ConfigureAwait(false))
			.ShouldNotContain(m => m.Id == "k1-s2", "sequence 2 must not overtake a leased sequence 1");

		await store.MarkSentAsync("k1-s1", ct).ConfigureAwait(false);
		(await store.GetUnsentMessagesAsync(10, ct).ConfigureAwait(false))
			.ShouldContain(m => m.Id == "k1-s2", "once sequence 1 is delivered, sequence 2 is claimable");
	}

	private static async Task ExecuteAsync(SqlConnection connection, string sql)
	{
		await using var command = new SqlCommand(sql, connection);
		_ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Reads the shipped file and runs it as a driver-based runner does: no variable substitution, no
	/// directive stripping, split only on the batch separator.
	/// </summary>
	/// <param name="connection">The open connection to provision through.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	private static async Task ApplyShippedScriptAsync(SqlConnection connection)
	{
		var sql = await File.ReadAllTextAsync(
			ShippedSchemaScript.Resolve(ScriptPath),
			TestContext.Current.CancellationToken).ConfigureAwait(false);

		var batches = BatchSeparator.Split(sql)
			.Select(static batch => batch.Trim())
			.Where(static batch => batch.Length > 0)
			.ToList();

		batches.ShouldNotBeEmpty("Splitting the shipped script must leave statements to run.");

		foreach (var batch in batches)
		{
			await using var command = new SqlCommand(batch, connection);
			_ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
		}
	}

	/// <summary>Renders the resulting schema as one stable string, so two applications can be compared.</summary>
	/// <param name="connection">The open connection to read from.</param>
	/// <returns>The schema fingerprint.</returns>
	private static async Task<string> FingerprintAsync(SqlConnection connection)
	{
		var fingerprint = await ScalarAsync(
			connection,
			"SELECT STRING_AGG(CONVERT(NVARCHAR(MAX), line), CHAR(10)) WITHIN GROUP (ORDER BY line) FROM ("
			+ "  SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '.', c.name COLLATE DATABASE_DEFAULT, '|', "
			+ "         ty.name COLLATE DATABASE_DEFAULT, '|', c.max_length, '|', c.is_nullable, '|', "
			+ "         ISNULL(c.collation_name COLLATE DATABASE_DEFAULT, 'n/a')) AS line"
			+ "  FROM sys.columns c"
			+ "  JOIN sys.tables t ON t.object_id = c.object_id"
			+ "  JOIN sys.types ty ON ty.user_type_id = c.user_type_id"
			+ "  UNION ALL"
			+ "  SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '|', i.name COLLATE DATABASE_DEFAULT, '|', "
			+ "         i.type_desc COLLATE DATABASE_DEFAULT)"
			+ "  FROM sys.indexes i"
			+ "  JOIN sys.tables t ON t.object_id = i.object_id"
			+ "  WHERE i.name IS NOT NULL"
			+ "  UNION ALL"
			+ "  SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '|computed|', c.name COLLATE DATABASE_DEFAULT, '|',"
			+ "         c.definition COLLATE DATABASE_DEFAULT, '|', c.is_persisted)"
			+ "  FROM sys.computed_columns c JOIN sys.tables t ON t.object_id = c.object_id"
			+ "  UNION ALL"
			+ "  SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '|key|', i.name COLLATE DATABASE_DEFAULT, '|',"
			+ "         c.name COLLATE DATABASE_DEFAULT, '|', ic.key_ordinal)"
			+ "  FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id"
			+ "  JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id"
			+ "  JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id"
			+ "  WHERE i.is_primary_key = 1 AND ic.key_ordinal > 0"
			+ ") AS shape").ConfigureAwait(false);

		return fingerprint as string ?? string.Empty;
	}

	private static async Task<object> ScalarAsync(SqlConnection connection, string sql)
	{
		await using var command = new SqlCommand(sql, connection);
		return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken).ConfigureAwait(false)
			?? DBNull.Value;
	}

	/// <summary>
	/// Opens a connection to a database this test alone provisions, so it observes the shipped script's own
	/// effect rather than one the shared fixture already applied through the helper.
	/// </summary>
	/// <returns>An open connection to an empty database.</returns>
	private async Task<SqlConnection> ConnectToAnEmptyDatabaseAsync()
	{
		var name = "shipped_script_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

		await using (var admin = new SqlConnection(_fixture.ConnectionString))
		{
			await admin.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
			await using var create = new SqlCommand($"CREATE DATABASE [{name}]", admin);
			_ = await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
		}

		var connection = new SqlConnection(
			new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = name }.ConnectionString);

		await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

		return connection;
	}
}
