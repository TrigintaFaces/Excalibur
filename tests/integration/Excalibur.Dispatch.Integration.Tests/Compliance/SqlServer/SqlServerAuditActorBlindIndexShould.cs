// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>The actor blind index against REAL SQL Server, on the shipped <c>001_CreateAuditSchema.sql</c>.</summary>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class SqlServerAuditActorBlindIndexShould : AuditActorBlindIndexConformance
{
	private const string ShippedScript = "src/Excalibur/Excalibur.AuditLogging.SqlServer/Scripts/001_CreateAuditSchema.sql";

	private readonly SqlServerFixture _fixture;

	public SqlServerAuditActorBlindIndexShould(SqlServerFixture fixture) => _fixture = fixture;

	protected override void AssertInfrastructureAvailable() =>
		_fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available — the actor index is never skipped.");

	protected override async Task<string> CreateDatabaseAsync()
	{
		var database = "audit_idx_" + Guid.NewGuid().ToString("N");
		await using (var connection = new SqlConnection(_fixture.ConnectionString))
		{
			await connection.OpenAsync().ConfigureAwait(false);
			_ = await connection.ExecuteAsync($"CREATE DATABASE [{database}]").ConfigureAwait(false);
		}

		return new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = database }.ConnectionString;
	}

	protected override async Task ApplyShippedSchemaAsync()
	{
		foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(ShippedScript))
		{
			await ExecuteAsync(batch).ConfigureAwait(false);
		}
	}

	// The table and the two indexes over ActorId exactly as the previous shipped script created them: the
	// indexes are what block widening the column, so the upgrade must be proven with them present.
	protected override async Task ApplyPreIndexSchemaAsync()
	{
		await ExecuteAsync("CREATE SCHEMA [audit]").ConfigureAwait(false);
		await ExecuteAsync("""
			CREATE TABLE [audit].[AuditEvents] (
				[SequenceNumber] BIGINT IDENTITY(1,1) NOT NULL,
				[EventId] NVARCHAR(64) NOT NULL,
				[EventType] INT NOT NULL,
				[Action] NVARCHAR(100) NOT NULL,
				[Outcome] INT NOT NULL,
				[Timestamp] DATETIMEOFFSET(7) NOT NULL,
				[ActorId] NVARCHAR(256) NOT NULL,
				[ActorType] NVARCHAR(50) NULL,
				[ResourceId] NVARCHAR(256) NULL,
				[ResourceType] NVARCHAR(100) NULL,
				[ResourceClassification] INT NULL,
				[TenantId] NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL DEFAULT '__untenanted__',
				[ApplicationName] NVARCHAR(256) NULL,
				[CorrelationId] NVARCHAR(64) NULL,
				[SessionId] NVARCHAR(64) NULL,
				[IpAddress] NVARCHAR(45) NULL,
				[UserAgent] NVARCHAR(500) NULL,
				[Reason] NVARCHAR(1000) NULL,
				[Metadata] NVARCHAR(MAX) NULL,
				[PreviousEventHash] NVARCHAR(512) NULL,
				[EventHash] NVARCHAR(512) NOT NULL,
				CONSTRAINT [PK_AuditEvents] PRIMARY KEY CLUSTERED ([SequenceNumber] ASC),
				CONSTRAINT [UQ_AuditEvents_EventId] UNIQUE NONCLUSTERED ([EventId]));
			CREATE NONCLUSTERED INDEX [IX_AuditEvents_Timestamp] ON [audit].[AuditEvents] ([Timestamp] DESC)
				INCLUDE ([EventId], [EventType], [ActorId], [Outcome]);
			CREATE NONCLUSTERED INDEX [IX_AuditEvents_ActorId_Timestamp] ON [audit].[AuditEvents] ([ActorId], [Timestamp] DESC)
				INCLUDE ([EventType], [Action], [ResourceId]);
			""").ConfigureAwait(false);
	}

	protected override Task InsertPreIndexRowAsync(string eventId, string actorId) =>
		ExecuteAsync(
			"""
			INSERT INTO [audit].[AuditEvents] (EventId, EventType, [Action], Outcome, [Timestamp], ActorId, TenantId, EventHash)
			VALUES (@eventId, 1, N'read', 0, SYSDATETIMEOFFSET(), @actorId, N'__default__', N'v1:test:pre-index')
			""",
			new { eventId, actorId });

	protected override async Task<(string ActorId, byte[]? ActorIdHash)> ReadStoredActorAsync(string eventId)
	{
		await using var connection = new SqlConnection(ConnectionString);
		return await connection.QuerySingleAsync<(string, byte[]?)>(
			"SELECT ActorId, ActorIdHash FROM [audit].[AuditEvents] WHERE EventId = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override async Task<string?> ReadStoredActorKeyIdAsync(string eventId)
	{
		await using var connection = new SqlConnection(ConnectionString);
		return await connection.QuerySingleAsync<string?>(
			"SELECT ActorIdHashKeyId FROM [audit].[AuditEvents] WHERE EventId = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override Task ClearActorIndexAsync(string eventId) =>
		ExecuteAsync(
			"UPDATE [audit].[AuditEvents] SET ActorIdHash = NULL, ActorIdHashKeyId = NULL WHERE EventId = @eventId",
			new { eventId });

	protected override void AddStore(IServiceCollection services) =>
		_ = services.AddSqlServerAuditStore(o => o.ConnectionString = ConnectionString);

	private async Task ExecuteAsync(string sql, object? parameters = null)
	{
		await using var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		_ = await connection.ExecuteAsync(sql, parameters).ConfigureAwait(false);
	}
}
