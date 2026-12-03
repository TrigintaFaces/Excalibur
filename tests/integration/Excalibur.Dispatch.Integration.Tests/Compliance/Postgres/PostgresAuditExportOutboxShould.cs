// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.AuditLogging;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>Durable audit export against REAL Postgres.</summary>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class PostgresAuditExportOutboxShould : AuditExportOutboxConformance
{
	private const string Schema = "audit";
	private const string AuditTable = "audit_events_export";

	private readonly PostgresFixture _fixture;

	public PostgresAuditExportOutboxShould(PostgresFixture fixture) => _fixture = fixture;

	private static string Outbox => $"\"{Schema}\".\"{OutboxTable}\"";

	protected override void AssertInfrastructureAvailable() =>
		_fixture.DockerAvailable.ShouldBeTrue("Postgres container must be available — audit export is never skipped.");

	protected override void AddStore(IServiceCollection services) =>
		_ = services.AddPostgresAuditStore(o =>
		{
			o.ConnectionString = _fixture.ConnectionString;
			o.SchemaName = Schema;
			o.TableName = AuditTable;
		});

	protected override void AddExport(IServiceCollection services, Action<AuditExportOptions> configure) =>
		_ = services.AddPostgresAuditExport(configure);

	protected override async Task EnsureSchemaAsync()
	{
		var outboxDdl = ShippedSchemaScript.Read("src/Excalibur/Excalibur.AuditLogging.Postgres/Scripts/002_CreateAuditExportOutbox.sql")
			.Replace("audit_export_outbox", OutboxTable, StringComparison.Ordinal);
		outboxDdl.ShouldContain($"CREATE TABLE IF NOT EXISTS {Outbox}", Case.Sensitive, "the shipped script must create the outbox table");

		// The audit table mirrors the sibling suites' fixture, suffixed so this class owns its rows.
		await ExecuteAsync($"""
			CREATE SCHEMA IF NOT EXISTS {Schema};
			CREATE TABLE IF NOT EXISTS {Schema}.{AuditTable} (
			    sequence_number         BIGSERIAL PRIMARY KEY,
			    event_id                VARCHAR(64)  NOT NULL UNIQUE,
			    event_type              INT          NOT NULL,
			    action                  VARCHAR(100) NOT NULL,
			    outcome                 INT          NOT NULL,
			    timestamp               TIMESTAMPTZ  NOT NULL,
			    actor_id                VARCHAR(256) NOT NULL,
			    actor_id_hash           BYTEA,
			    actor_id_hash_key_id    TEXT,
			    actor_type              VARCHAR(50),
			    resource_id             VARCHAR(256),
			    resource_type           VARCHAR(100),
			    resource_classification INT,
			    tenant_id               VARCHAR(64),
			    application_name        VARCHAR(256),
			    correlation_id          VARCHAR(64),
			    session_id              VARCHAR(64),
			    ip_address              VARCHAR(45),
			    user_agent              VARCHAR(500),
			    reason                  VARCHAR(1000),
			    metadata                JSONB,
			    previous_event_hash     VARCHAR(512),
			    event_hash              VARCHAR(512) NOT NULL
			);
			""").ConfigureAwait(false);
		await ExecuteAsync(outboxDdl).ConfigureAwait(false);
		await ExecuteAsync($"DELETE FROM {Outbox}; DELETE FROM {Schema}.{AuditTable};").ConfigureAwait(false);
	}

	protected override Task MakeDueAsync() =>
		ExecuteAsync($"UPDATE {Outbox} SET next_attempt_at = now() - interval '1 minute';");

	protected override Task ExpireLeasesAsync() =>
		ExecuteAsync($"UPDATE {Outbox} SET lease_expires_at = now() - interval '1 minute' WHERE lease_expires_at IS NOT NULL;");

	protected override Task CorruptPayloadAsync(string eventId) =>
		ExecuteAsync($"UPDATE {Outbox} SET payload = 'not json' WHERE event_id = '{eventId}';");

	protected override async Task<int> CountIntentsAsync(string eventId)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		return await connection.ExecuteScalarAsync<int>(
			$"SELECT COUNT(*)::int FROM {Outbox} WHERE event_id = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override async Task<int> CountAuditRowsAsync(string eventId)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		return await connection.ExecuteScalarAsync<int>(
			$"SELECT COUNT(*)::int FROM {Schema}.{AuditTable} WHERE event_id = @eventId", new { eventId }).ConfigureAwait(false);
	}

	protected override async Task<IntentRow> ReadIntentAsync(string eventId, string exporter)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		return await connection.QuerySingleAsync<IntentRow>(
			$"SELECT attempts AS Attempts, dead_lettered_at AS DeadLetteredAt, last_error AS LastError FROM {Outbox} " +
			"WHERE event_id = @eventId AND exporter_name = @exporter",
			new { eventId, exporter }).ConfigureAwait(false);
	}

	protected override async Task<IAsyncDisposable> LockIntentsAsync(string eventId)
	{
		var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
		var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);
		_ = await connection.ExecuteAsync(
			$"SELECT outbox_id FROM {Outbox} WHERE event_id = @eventId FOR UPDATE", new { eventId }, transaction)
			.ConfigureAwait(false);
		return new HeldLock(connection, transaction);
	}

	private sealed class HeldLock(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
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
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
		_ = await connection.ExecuteAsync(sql).ConfigureAwait(false);
	}
}
