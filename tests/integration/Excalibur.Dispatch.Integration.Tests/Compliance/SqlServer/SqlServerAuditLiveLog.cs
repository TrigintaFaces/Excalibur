// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.AuditLogging;
using Excalibur.AuditLogging.SqlServer;
using Excalibur.Compliance;
using Excalibur.Dispatch;

using Microsoft.Data.SqlClient;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// The raw-client half of the SQL Server live-log arms: the table, the tampering statements and the lock
/// observations, over whichever database a class points it at.
/// </summary>
internal sealed class SqlServerAuditLiveLog(string connectionString)
{
	public const string Table = "AuditLive";
	public const string GatedView = "AuditLiveGated";

	private const string Columns =
		"EventId, EventType, [Action], Outcome, [Timestamp], ActorId, ActorIdHash, ActorIdHashKeyId, ActorType, "
		+ "ResourceId, ResourceType, ResourceClassification, TenantId, [ApplicationName], CorrelationId, "
		+ "SessionId, IpAddress, UserAgent, Reason, Metadata, PreviousEventHash, EventHash";

	private static readonly string[] ColumnNames =
		Columns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

	public string ConnectionString { get; } = connectionString;

	public async Task ResetAsync()
	{
		const string Sql = $"""
			IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = 'audit') EXEC('CREATE SCHEMA [audit]');

			IF OBJECT_ID(N'[audit].[{Table}]', N'U') IS NULL
			BEGIN
				CREATE TABLE [audit].[{Table}] (
					[SequenceNumber] BIGINT IDENTITY(1,1) NOT NULL,
					[EventId] NVARCHAR(64) NOT NULL,
					[EventType] INT NOT NULL,
					[Action] NVARCHAR(100) NOT NULL,
					[Outcome] INT NOT NULL,
					[Timestamp] DATETIMEOFFSET(7) NOT NULL,
					[ActorId] NVARCHAR(MAX) NOT NULL,
					[ActorIdHash] VARBINARY(32) NULL,
					[ActorIdHashKeyId] NVARCHAR(256) NULL,
					[ActorType] NVARCHAR(50) NULL,
					[ResourceId] NVARCHAR(256) NULL,
					[ResourceType] NVARCHAR(100) NULL,
					[ResourceClassification] INT NULL,
					[TenantId] NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL DEFAULT '__untenanted__',
					[ApplicationName] NVARCHAR(256) NULL,
					[CorrelationId] NVARCHAR(64) NULL,
					[SessionId] NVARCHAR(64) NULL,
					[IpAddress] NVARCHAR(MAX) NULL,
					[UserAgent] NVARCHAR(500) NULL,
					[Reason] NVARCHAR(1000) NULL,
					[Metadata] NVARCHAR(MAX) NULL,
					[PreviousEventHash] NVARCHAR(512) NULL,
					[EventHash] NVARCHAR(512) NOT NULL,
					CONSTRAINT [PK_{Table}] PRIMARY KEY CLUSTERED ([SequenceNumber] ASC),
					CONSTRAINT [UQ_{Table}_EventId] UNIQUE NONCLUSTERED ([EventId])
				);

				SELECT TOP 0 {Columns} INTO [audit].[{Table}Stash] FROM [audit].[{Table}];
				CREATE TABLE [audit].[{Table}Gate] ([Id] INT NOT NULL PRIMARY KEY, [N] INT NOT NULL);
				INSERT INTO [audit].[{Table}Gate] ([Id], [N]) VALUES (1, 0);
				EXEC('CREATE VIEW [audit].[{GatedView}] AS
					SELECT e.* FROM [audit].[{Table}] e
					WHERE EXISTS (SELECT 1 FROM [audit].[{Table}Gate] WITH (READCOMMITTEDLOCK))');
			END;

			TRUNCATE TABLE [audit].[{Table}];
			TRUNCATE TABLE [audit].[{Table}Stash];
			""";

		await using var connection = await OpenAsync().ConfigureAwait(false);
		_ = await connection.ExecuteAsync(Sql).ConfigureAwait(false);
	}

	public SqlServerAuditStore Build(IAuditIntegrityStrategy integrity, string table) =>
		new(
			Microsoft.Extensions.Options.Options.Create(new SqlServerAuditOptions
			{
				ConnectionString = ConnectionString,
				SchemaName = "audit",
				TableName = table,
				CommandTimeoutSeconds = 60,
			}),
			Microsoft.Extensions.Options.Options.Create(new SqlServerAuditAnnotationStoreOptions
			{
				ConnectionString = ConnectionString,
				SchemaName = "audit",
				TableName = "AuditAnnotations",
			}),
			integrity,
			AuditIntegrityTestStrategy.SigningKeys(),
			new TestTenantContext(TenantScope.UntenantedSentinel),
			EnabledTestLogger.Create<SqlServerAuditStore>());

	public async Task<bool> IsAnAppendWaitingForItsChainAsync()
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		return await connection.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT'")
			.ConfigureAwait(false) > 0;
	}

	public async Task<bool> IsWaitingAtGateAsync(bool reader)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		return await connection.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID() AND request_status = 'WAIT' "
			+ "AND resource_type <> 'APPLICATION' AND "
			+ (reader ? "request_mode = 'S'" : "request_mode IN ('U', 'X')"))
			.ConfigureAwait(false) > 0;
	}

	public Task AlterActionAsync(string eventId) =>
		ExactlyAsync(1, $"UPDATE [audit].[{Table}] SET [Action] = 'rewritten' WHERE EventId = @Id", new { Id = eventId });

	public Task DeleteAsync(string eventId) =>
		ExactlyAsync(1, $"DELETE FROM [audit].[{Table}] WHERE EventId = @Id", new { Id = eventId });

	/// <summary>
	/// An identity column cannot be updated, so the two records exchange everything else: afterwards each
	/// stands at the position the other was written at.
	/// </summary>
	public Task SwapPositionsAsync(string firstEventId, string secondEventId) =>
		ExactlyAsync(
			2,
			$"UPDATE t SET {string.Join(", ", ColumnNames.Select(c => "t." + c + " = o." + c))} "
			+ $"FROM [audit].[{Table}] t INNER JOIN [audit].[{Table}] o "
			+ "ON (t.EventId = @First AND o.EventId = @Second) OR (t.EventId = @Second AND o.EventId = @First)",
			new { First = firstEventId, Second = secondEventId });

	public async Task<IReadOnlyList<string>> EventIdsInWriteOrderAsync(string tenantId)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		return (await connection.QueryAsync<string>(
			$"SELECT EventId FROM [audit].[{Table}] WHERE TenantId = @Tenant ORDER BY SequenceNumber",
			new { Tenant = tenantId }).ConfigureAwait(false)).ToList();
	}

	public async Task<InFlightAppend> ReopenAsInFlightAsync(string eventId)
	{
		await ExactlyAsync(
			1,
			$"DELETE FROM [audit].[{Table}] OUTPUT {string.Join(", ", ColumnNames.Select(c => "deleted." + c))} "
			+ $"INTO [audit].[{Table}Stash] ({Columns}) WHERE EventId = @Id",
			new { Id = eventId }).ConfigureAwait(false);

		var inFlight = new InFlightAppend(await OpenAsync().ConfigureAwait(false));
		inFlight.Transaction = (SqlTransaction)await inFlight.Connection.BeginTransactionAsync().ConfigureAwait(false);

		// The same bytes, at a new position, uncommitted: the record's own tag still verifies.
		var inserted = await inFlight.Connection.ExecuteAsync(
			$"INSERT INTO [audit].[{Table}] ({Columns}) SELECT {Columns} FROM [audit].[{Table}Stash] WHERE EventId = @Id",
			new { Id = eventId },
			inFlight.Transaction).ConfigureAwait(false);
		inserted.ShouldBe(1);

		return inFlight;
	}

	public async Task<InFlightAppend> ReopenAsInFlightHoldingItsChainAsync(string eventId, string tenantId, string application)
	{
		await ExactlyAsync(
			1,
			$"DELETE FROM [audit].[{Table}] OUTPUT {string.Join(", ", ColumnNames.Select(c => "deleted." + c))} "
			+ $"INTO [audit].[{Table}Stash] ({Columns}) WHERE EventId = @Id",
			new { Id = eventId }).ConfigureAwait(false);

		var inFlight = new InFlightAppend(await OpenAsync().ConfigureAwait(false));
		inFlight.Transaction = (SqlTransaction)await inFlight.Connection.BeginTransactionAsync().ConfigureAwait(false);

		// The turn on the chain first, as an appending instance takes it, then the record.
		var taken = await inFlight.Connection.ExecuteScalarAsync<int>(
			$"""
			DECLARE @Lock NVARCHAR(255) = CONCAT(N'excalibur-audit-chain:', OBJECT_ID(N'[audit].[{Table}]'), N':', @Partition);
			DECLARE @Result INT;
			EXEC @Result = sp_getapplock @Resource = @Lock, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0;
			SELECT @Result;
			""",
			new { Partition = AuditChainLock.Name(tenantId, application) },
			inFlight.Transaction).ConfigureAwait(false);
		taken.ShouldBe(0, "the turn on the chain must have been free");

		var inserted = await inFlight.Connection.ExecuteAsync(
			$"INSERT INTO [audit].[{Table}] ({Columns}) SELECT {Columns} FROM [audit].[{Table}Stash] WHERE EventId = @Id",
			new { Id = eventId },
			inFlight.Transaction).ConfigureAwait(false);
		inserted.ShouldBe(1);

		return inFlight;
	}

	public async Task<SqlConnection> OpenAsync()
	{
		var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		return connection;
	}

	private async Task ExactlyAsync(int expected, string sql, object args)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		(await connection.ExecuteAsync(sql, args).ConfigureAwait(false))
			.ShouldBe(expected, "the records must exist, or the arm tampered with nothing");
	}

	internal sealed class InFlightAppend(SqlConnection connection) : IAsyncDisposable
	{
		public SqlConnection Connection { get; } = connection;

		public SqlTransaction? Transaction { get; set; }

		public async ValueTask DisposeAsync()
		{
			if (Transaction is not null)
			{
				await Transaction.DisposeAsync().ConfigureAwait(false);
			}

			await Connection.DisposeAsync().ConfigureAwait(false);
		}
	}
}
