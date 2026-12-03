// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>The actor blind index against REAL Postgres, on the shipped <c>001_CreateAuditSchema.sql</c>.</summary>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class PostgresAuditActorBlindIndexShould : AuditActorBlindIndexConformance
{
	private const string ShippedScript = "src/Excalibur/Excalibur.AuditLogging.Postgres/Scripts/001_CreateAuditSchema.sql";

	private readonly PostgresFixture _fixture;

	public PostgresAuditActorBlindIndexShould(PostgresFixture fixture) => _fixture = fixture;

	protected override void AssertInfrastructureAvailable() =>
		_fixture.DockerAvailable.ShouldBeTrue("Postgres container must be available — the actor index is never skipped.");

	protected override async Task<string> CreateDatabaseAsync()
	{
		var database = "audit_idx_" + Guid.NewGuid().ToString("N");
		await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
		{
			await connection.OpenAsync().ConfigureAwait(false);
			_ = await connection.ExecuteAsync($"CREATE DATABASE \"{database}\"").ConfigureAwait(false);
		}

		return new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = database }.ConnectionString;
	}

	protected override async Task ApplyShippedSchemaAsync()
	{
		foreach (var statement in ShippedSchemaScript.ReadStatements(ShippedScript))
		{
			await ExecuteAsync(statement).ConfigureAwait(false);
		}
	}

	// The table and its actor index exactly as the previous shipped script created them.
	protected override async Task ApplyPreIndexSchemaAsync()
	{
		await ExecuteAsync("CREATE SCHEMA \"audit\"").ConfigureAwait(false);
		await ExecuteAsync("""
			CREATE TABLE "audit"."audit_events" (
			    sequence_number BIGSERIAL NOT NULL PRIMARY KEY,
			    event_id TEXT NOT NULL UNIQUE,
			    event_type INTEGER NOT NULL,
			    action TEXT NOT NULL,
			    outcome INTEGER NOT NULL,
			    timestamp TIMESTAMPTZ NOT NULL,
			    actor_id TEXT NULL,
			    actor_type TEXT NULL,
			    resource_id TEXT NULL,
			    resource_type TEXT NULL,
			    resource_classification INTEGER NULL,
			    tenant_id VARCHAR(64) NOT NULL DEFAULT '__untenanted__',
			    application_name TEXT NULL,
			    correlation_id TEXT NULL,
			    session_id TEXT NULL,
			    ip_address TEXT NULL,
			    user_agent TEXT NULL,
			    reason TEXT NULL,
			    metadata JSONB NULL,
			    previous_event_hash TEXT NULL,
			    event_hash TEXT NULL)
			""").ConfigureAwait(false);
		await ExecuteAsync("CREATE INDEX ix_audit_events_actor_id_timestamp ON \"audit\".\"audit_events\" (actor_id, timestamp DESC)")
			.ConfigureAwait(false);
	}

	protected override Task InsertPreIndexRowAsync(string eventId, string actorId) =>
		ExecuteAsync(
			"""
			INSERT INTO "audit"."audit_events" (event_id, event_type, action, outcome, timestamp, actor_id, tenant_id, event_hash)
			VALUES (@eventId, 1, 'read', 0, now(), @actorId, '__default__', 'v1:test:pre-index')
			""",
			new { eventId, actorId });

	protected override async Task<(string ActorId, byte[]? ActorIdHash)> ReadStoredActorAsync(string eventId)
	{
		await using var connection = new NpgsqlConnection(ConnectionString);
		return await connection.QuerySingleAsync<(string, byte[]?)>(
			"SELECT actor_id, actor_id_hash FROM \"audit\".\"audit_events\" WHERE event_id = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override async Task<string?> ReadStoredActorKeyIdAsync(string eventId)
	{
		await using var connection = new NpgsqlConnection(ConnectionString);
		return await connection.QuerySingleAsync<string?>(
			"SELECT actor_id_hash_key_id FROM \"audit\".\"audit_events\" WHERE event_id = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override Task ClearActorIndexAsync(string eventId) =>
		ExecuteAsync(
			"UPDATE \"audit\".\"audit_events\" SET actor_id_hash = NULL, actor_id_hash_key_id = NULL WHERE event_id = @eventId",
			new { eventId });

	protected override void AddStore(IServiceCollection services) =>
		_ = services.AddPostgresAuditStore(o => o.ConnectionString = ConnectionString);

	private async Task ExecuteAsync(string sql, object? parameters = null)
	{
		await using var connection = new NpgsqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		_ = await connection.ExecuteAsync(sql, parameters).ConfigureAwait(false);
	}
}
