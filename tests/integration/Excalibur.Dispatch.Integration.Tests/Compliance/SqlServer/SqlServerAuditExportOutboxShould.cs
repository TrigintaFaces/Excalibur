// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.AuditLogging;
using Excalibur.Compliance;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>Durable audit export against REAL SQL Server.</summary>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class SqlServerAuditExportOutboxShould : AuditExportOutboxConformance
{
	private const string Schema = "audit";
	private const string AuditTable = "AuditEvents_Export";

	private readonly SqlServerFixture _fixture;

	public SqlServerAuditExportOutboxShould(SqlServerFixture fixture) => _fixture = fixture;

	/// <summary>
	/// The claim runs on a pooled connection whose previous user ran a SERIALIZABLE transaction. SQL Server keeps
	/// that isolation level on the connection after the transaction ends and through the pool, and refuses a
	/// READPAST hint under it, so a host that uses a serializable transaction anywhere on the same connection
	/// string would otherwise stop exporting. RED input: the claim relying on the connection's inherited level.
	/// </summary>
	[Fact]
	public async Task Claim_on_a_pooled_connection_whose_last_transaction_was_serializable()
	{
		var exporter = new RecordingExporter("healthy");
		await using var provider = BuildProvider(exporter);
		_ = await provider.GetRequiredService<IAuditStore>().StoreAsync(NewEvent("export-isolation-1"), CancellationToken.None).ConfigureAwait(false);

		// Several at once, so whichever pooled connection the claim is handed has been through one.
		var poisoned = new List<SqlConnection>();
		for (var i = 0; i < 8; i++)
		{
			var connection = new SqlConnection(_fixture.ConnectionString);
			await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
			await using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
			_ = await connection.ExecuteScalarAsync<int>("SELECT 1", transaction: transaction).ConfigureAwait(false);
			await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
			poisoned.Add(connection);
		}

		foreach (var connection in poisoned)
		{
			await connection.DisposeAsync().ConfigureAwait(false);
		}

		_ = await Forwarder(provider).RunOnceAsync(CancellationToken.None).ConfigureAwait(false);

		exporter.Received.Count.ShouldBe(1, "the claim must not depend on the isolation level the pooled connection last ran at");
	}

	protected override void AssertInfrastructureAvailable() =>
		_fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available — audit export is never skipped.");

	protected override void AddStore(IServiceCollection services) =>
		_ = services.AddSqlServerAuditStore(o =>
		{
			o.ConnectionString = _fixture.ConnectionString;
			o.SchemaName = Schema;
			o.TableName = AuditTable;
		});

	protected override void AddExport(IServiceCollection services, Action<AuditExportOptions> configure) =>
		_ = services.AddSqlServerAuditExport(configure);

	protected override async Task EnsureSchemaAsync()
	{
		var outboxDdl = ShippedSchemaScript.Read("src/Excalibur/Excalibur.AuditLogging.SqlServer/Scripts/002_CreateAuditExportOutbox.sql")
			.Replace("AuditExportOutbox", OutboxTable, StringComparison.Ordinal);
		outboxDdl.ShouldContain($"CREATE TABLE [{Schema}].[{OutboxTable}]", Case.Sensitive, "the shipped script must create the outbox table");

		// The audit table mirrors the sibling suites' fixture, suffixed so this class owns its rows.
		await ExecuteAsync($"""
			IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = '{Schema}') EXEC('CREATE SCHEMA [{Schema}]');
			IF OBJECT_ID(N'[{Schema}].[{AuditTable}]', N'U') IS NULL
			CREATE TABLE [{Schema}].[{AuditTable}] (
				[SequenceNumber] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
				[EventId] NVARCHAR(64) NOT NULL UNIQUE,
				[EventType] INT NOT NULL,
				[Action] NVARCHAR(100) NOT NULL,
				[Outcome] INT NOT NULL,
				[Timestamp] DATETIMEOFFSET(7) NOT NULL,
				[ActorId] NVARCHAR(256) NOT NULL,
				[ActorIdHash] VARBINARY(32) NULL,
				[ActorIdHashKeyId] NVARCHAR(256) NULL,
				[ActorType] NVARCHAR(50) NULL,
				[ResourceId] NVARCHAR(256) NULL,
				[ResourceType] NVARCHAR(100) NULL,
				[ResourceClassification] INT NULL,
				[TenantId] NVARCHAR(64) NULL,
				[ApplicationName] NVARCHAR(256) NULL,
				[CorrelationId] NVARCHAR(64) NULL,
				[SessionId] NVARCHAR(64) NULL,
				[IpAddress] NVARCHAR(45) NULL,
				[UserAgent] NVARCHAR(500) NULL,
				[Reason] NVARCHAR(1000) NULL,
				[Metadata] NVARCHAR(MAX) NULL,
				[PreviousEventHash] NVARCHAR(512) NULL,
				[EventHash] NVARCHAR(512) NOT NULL);
			""").ConfigureAwait(false);
		await ExecuteAsync(outboxDdl).ConfigureAwait(false);
		await ExecuteAsync($"DELETE FROM [{Schema}].[{OutboxTable}]; DELETE FROM [{Schema}].[{AuditTable}];").ConfigureAwait(false);
	}

	protected override Task MakeDueAsync() =>
		ExecuteAsync($"UPDATE [{Schema}].[{OutboxTable}] SET NextAttemptAt = DATEADD(MINUTE, -1, SYSDATETIMEOFFSET());");

	protected override Task ExpireLeasesAsync() =>
		ExecuteAsync($"UPDATE [{Schema}].[{OutboxTable}] SET LeaseExpiresAt = DATEADD(MINUTE, -1, SYSDATETIMEOFFSET()) WHERE LeaseExpiresAt IS NOT NULL;");

	protected override Task CorruptPayloadAsync(string eventId) =>
		ExecuteAsync($"UPDATE [{Schema}].[{OutboxTable}] SET Payload = N'not json' WHERE EventId = '{eventId}';");

	protected override async Task<int> CountIntentsAsync(string eventId)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		return await connection.ExecuteScalarAsync<int>(
			$"SELECT COUNT(*) FROM [{Schema}].[{OutboxTable}] WHERE EventId = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override async Task<int> CountAuditRowsAsync(string eventId)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		return await connection.ExecuteScalarAsync<int>(
			$"SELECT COUNT(*) FROM [{Schema}].[{AuditTable}] WHERE EventId = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override async Task<IntentRow> ReadIntentAsync(string eventId, string exporter)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		return await connection.QuerySingleAsync<IntentRow>(
			$"SELECT Attempts, DeadLetteredAt, LastError FROM [{Schema}].[{OutboxTable}] WHERE EventId = @eventId AND ExporterName = @exporter",
			new { eventId, exporter }).ConfigureAwait(false);
	}

	protected override async Task<IAsyncDisposable> LockIntentsAsync(string eventId)
	{
		var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
		var transaction = connection.BeginTransaction();
		_ = await connection.ExecuteAsync(
			$"UPDATE [{Schema}].[{OutboxTable}] WITH (ROWLOCK) SET LastError = LastError WHERE EventId = @eventId",
			new { eventId }, transaction).ConfigureAwait(false);
		return new HeldLock(connection, transaction);
	}

	private sealed class HeldLock(SqlConnection connection, SqlTransaction transaction) : IAsyncDisposable
	{
		public async ValueTask DisposeAsync()
		{
			await transaction.RollbackAsync().ConfigureAwait(false);
			await transaction.DisposeAsync().ConfigureAwait(false);
			await connection.DisposeAsync().ConfigureAwait(false);
		}
	}

	private async Task ExecuteAsync(string sql)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
		_ = await connection.ExecuteAsync(sql).ConfigureAwait(false);
	}
}
