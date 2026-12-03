// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.AuditLogging;
using Excalibur.AuditLogging.Postgres;
using Excalibur.Compliance;
using Excalibur.Dispatch;

using Npgsql;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>
/// <see cref="AuditLiveLogVerificationArms"/> against real PostgreSQL.
/// </summary>
/// <remarks>
/// The statement gate is a view over the audit table whose filter takes and releases a shared advisory lock,
/// so a statement reading through it waits while the test holds that lock exclusively. PostgreSQL fixes a
/// statement's view of the table when the statement starts, so a statement held at the gate reads the table
/// as it was when it arrived there.
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class PostgresAuditLiveLogVerificationShould : AuditHeldVerificationArms
{
	private const string Table = "audit_live";
	private const string GatedView = "audit_live_gated";
	private const string Stash = "audit_live_stash";
	private const long GateKey = 7_700_001;

	private const string Columns =
		"event_id, event_type, action, outcome, timestamp, actor_id, actor_id_hash, actor_id_hash_key_id, actor_type, "
		+ "resource_id, resource_type, resource_classification, tenant_id, application_name, correlation_id, "
		+ "session_id, ip_address, user_agent, reason, metadata, previous_event_hash, event_hash";

	private readonly PostgresFixture _fixture;
	private string? _instanceConnectionString;
	private readonly NpgsqlConnection[] _gateHolders = new NpgsqlConnection[2];
	private int _holder;

	public PostgresAuditLiveLogVerificationShould(PostgresFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	public override async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Postgres container must be available — verification of a live audit log is never skipped.");

		await base.InitializeAsync().ConfigureAwait(false);

		for (var i = 0; i < _gateHolders.Length; i++)
		{
			_gateHolders[i] = new NpgsqlConnection(_fixture.ConnectionString);
			await _gateHolders[i].OpenAsync().ConfigureAwait(false);
		}
	}

	/// <inheritdoc />
	public override async ValueTask DisposeAsync()
	{
		foreach (var holder in _gateHolders)
		{
			if (holder is not null)
			{
				await holder.DisposeAsync().ConfigureAwait(false);
			}
		}

		await base.DisposeAsync().ConfigureAwait(false);
	}

	/// <summary>
	/// The same two interleavings, on connections whose server-side default isolation is REPEATABLE READ,
	/// where a transaction's view of the table is fixed by its first statement. An append that left the
	/// level to the default would compare against the chain's head as it stood before it waited its turn.
	/// </summary>
	[Fact]
	public async Task Verify_clean_when_the_connection_defaults_to_repeatable_read()
	{
		_instanceConnectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
		{
			Options = "-c default_transaction_isolation=repeatable\\ read",
		}.ConnectionString;

		await using (var probe = new NpgsqlConnection(_instanceConnectionString))
		{
			await probe.OpenAsync();
			(await probe.ExecuteScalarAsync<string>("SHOW default_transaction_isolation"))
				.ShouldBe("repeatable read", "the arm proves nothing unless the default really is changed");
		}

		await Verify_clean_when_an_append_arrives_while_another_is_in_flight_on_its_chain();
		await ResetAsync();
		await Verify_clean_when_two_instances_append_to_one_chain_at_once();
	}

	/// <inheritdoc />
	protected override async Task ResetAsync()
	{
		var sql = $"""
			CREATE SCHEMA IF NOT EXISTS audit;

			CREATE TABLE IF NOT EXISTS audit.{Table} (
				sequence_number         BIGSERIAL   NOT NULL PRIMARY KEY,
				event_id                TEXT        NOT NULL UNIQUE,
				event_type              INTEGER     NOT NULL,
				action                  TEXT        NOT NULL,
				outcome                 INTEGER     NOT NULL,
				timestamp               TIMESTAMPTZ NOT NULL,
				actor_id                TEXT        NULL,
				actor_id_hash           BYTEA       NULL,
				actor_id_hash_key_id    TEXT        NULL,
				actor_type              TEXT        NULL,
				resource_id             TEXT        NULL,
				resource_type           TEXT        NULL,
				resource_classification INTEGER     NULL,
				tenant_id               VARCHAR(64) NOT NULL DEFAULT '__untenanted__',
				application_name        TEXT        NULL,
				correlation_id          TEXT        NULL,
				session_id              TEXT        NULL,
				ip_address              TEXT        NULL,
				user_agent              TEXT        NULL,
				reason                  TEXT        NULL,
				metadata                JSONB       NULL,
				previous_event_hash     TEXT        NULL,
				event_hash              TEXT        NULL
			);

			CREATE TABLE IF NOT EXISTS audit.{Stash} (LIKE audit.{Table});

			CREATE OR REPLACE FUNCTION audit.audit_live_gate() RETURNS boolean LANGUAGE plpgsql VOLATILE AS $$
			BEGIN
				PERFORM pg_advisory_lock_shared({GateKey});
				PERFORM pg_advisory_unlock_shared({GateKey});
				RETURN true;
			END $$;

			CREATE OR REPLACE VIEW audit.{GatedView} AS
				SELECT * FROM audit.{Table} WHERE (SELECT audit.audit_live_gate());

			TRUNCATE TABLE audit.{Table} RESTART IDENTITY;
			TRUNCATE TABLE audit.{Stash};
			""";

		await using var connection = await OpenAsync().ConfigureAwait(false);
		_ = await connection.ExecuteAsync(sql).ConfigureAwait(false);
	}

	/// <inheritdoc />
	protected override IAuditStore CreateInstance(IAuditIntegrityStrategy integrity) => Build(integrity, Table);

	/// <inheritdoc />
	protected override IAuditStore CreateGatedVerifier(IAuditIntegrityStrategy integrity) => Build(integrity, GatedView);

	/// <inheritdoc />
	protected override async Task<bool> IsAnAppendWaitingForItsChainAsync()
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		return await connection.ExecuteScalarAsync<bool>(
			"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objid <> @Gate)",
			new { Gate = (int)GateKey }).ConfigureAwait(false);
	}

	/// <inheritdoc />
	protected override Task AlterActionAsync(string eventId) =>
		ExactlyOneAsync($"UPDATE audit.{Table} SET action = 'rewritten' WHERE event_id = @Id", new { Id = eventId });

	/// <inheritdoc />
	protected override Task DeleteAsync(string eventId) =>
		ExactlyOneAsync($"DELETE FROM audit.{Table} WHERE event_id = @Id", new { Id = eventId });

	/// <inheritdoc />
	protected override async Task SwapPositionsAsync(string firstEventId, string secondEventId)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		var first = await PositionAsync(connection, firstEventId).ConfigureAwait(false);
		var second = await PositionAsync(connection, secondEventId).ConfigureAwait(false);

		var moved = await connection.ExecuteAsync(
			$"""
			UPDATE audit.{Table} SET sequence_number = -1 WHERE event_id = @First;
			UPDATE audit.{Table} SET sequence_number = @FirstPosition WHERE event_id = @Second;
			UPDATE audit.{Table} SET sequence_number = @SecondPosition WHERE event_id = @First;
			""",
			new { First = firstEventId, Second = secondEventId, FirstPosition = first, SecondPosition = second })
			.ConfigureAwait(false);

		moved.ShouldBe(3, "both records must exist, or the arm tampered with nothing");
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<string>> EventIdsInWriteOrderAsync(string tenantId)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		return (await connection.QueryAsync<string>(
			$"SELECT event_id FROM audit.{Table} WHERE tenant_id = @Tenant ORDER BY sequence_number",
			new { Tenant = tenantId }).ConfigureAwait(false)).ToList();
	}

	/// <inheritdoc />
	protected override async Task<IAsyncDisposable> ReopenAsInFlightAsync(string eventId)
	{
		await using (var connection = await OpenAsync().ConfigureAwait(false))
		{
			var stashed = await connection.ExecuteAsync(
				$"""
				WITH moved AS (DELETE FROM audit.{Table} WHERE event_id = @Id RETURNING *)
				INSERT INTO audit.{Stash} SELECT * FROM moved
				""",
				new { Id = eventId }).ConfigureAwait(false);
			stashed.ShouldBe(1);
		}

		var inFlight = new InFlightAppend(await OpenAsync().ConfigureAwait(false));
		inFlight.Transaction = await inFlight.Connection.BeginTransactionAsync().ConfigureAwait(false);

		// The same bytes, at a new position, uncommitted: the record's own tag still verifies.
		var inserted = await inFlight.Connection.ExecuteAsync(
			$"INSERT INTO audit.{Table} ({Columns}) SELECT {Columns} FROM audit.{Stash} WHERE event_id = @Id",
			new { Id = eventId },
			inFlight.Transaction).ConfigureAwait(false);
		inserted.ShouldBe(1);

		return inFlight;
	}

	/// <inheritdoc />
	protected override async Task<IAsyncDisposable> ReopenAsInFlightHoldingItsChainAsync(
		string eventId, string tenantId, string application)
	{
		await using (var connection = await OpenAsync().ConfigureAwait(false))
		{
			var stashed = await connection.ExecuteAsync(
				$"""
				WITH moved AS (DELETE FROM audit.{Table} WHERE event_id = @Id RETURNING *)
				INSERT INTO audit.{Stash} SELECT * FROM moved
				""",
				new { Id = eventId }).ConfigureAwait(false);
			stashed.ShouldBe(1);
		}

		var inFlight = new InFlightAppend(await OpenAsync().ConfigureAwait(false));
		inFlight.Transaction = await inFlight.Connection.BeginTransactionAsync().ConfigureAwait(false);

		// The turn on the chain first, as an appending instance takes it, then the record.
		_ = await inFlight.Connection.ExecuteAsync(
			"SELECT pg_advisory_xact_lock(to_regclass(@Table)::oid::int4, @Partition)::text",
			new { Table = "audit." + Table, Partition = AuditChainLock.Key(tenantId, application) },
			inFlight.Transaction).ConfigureAwait(false);

		var inserted = await inFlight.Connection.ExecuteAsync(
			$"INSERT INTO audit.{Table} ({Columns}) SELECT {Columns} FROM audit.{Stash} WHERE event_id = @Id",
			new { Id = eventId },
			inFlight.Transaction).ConfigureAwait(false);
		inserted.ShouldBe(1);

		return inFlight;
	}

	/// <inheritdoc />
	protected override async Task CommitInFlightAsync(IAsyncDisposable inFlight) =>
		await ((InFlightAppend)inFlight).Transaction!.CommitAsync().ConfigureAwait(false);

	/// <inheritdoc />
	protected override async Task CloseGateAsync() =>
		_ = await _gateHolders[_holder].ExecuteAsync("SELECT pg_advisory_lock(@Key)", new { Key = GateKey }).ConfigureAwait(false);

	/// <inheritdoc />
	protected override async Task<bool> WaitForAStatementAtTheGateAsync(Task verification)
	{
		var waiting = false;
		await WaitUntilAsync(async () =>
		{
			if (verification.IsCompleted)
			{
				return true;
			}

			waiting = await IsWaitingAtGateAsync("ShareLock").ConfigureAwait(false);
			return waiting;
		}).ConfigureAwait(false);

		return waiting;
	}

	/// <inheritdoc />
	protected override async Task LetOneStatementThroughAsync()
	{
		// The other holder queues behind the waiting statement, so when this holder lets go the statement
		// passes and the gate is closed again before the next one can arrive.
		var next = 1 - _holder;
		var closing = _gateHolders[next].ExecuteAsync("SELECT pg_advisory_lock(@Key)", new { Key = GateKey });
		await WaitUntilAsync(() => IsWaitingAtGateAsync("ExclusiveLock")).ConfigureAwait(false);

		_ = await _gateHolders[_holder].ExecuteAsync("SELECT pg_advisory_unlock(@Key)", new { Key = GateKey }).ConfigureAwait(false);
		_ = await closing.ConfigureAwait(false);
		_holder = next;
	}

	/// <inheritdoc />
	protected override async Task OpenGateAsync() =>
		_ = await _gateHolders[_holder].ExecuteAsync("SELECT pg_advisory_unlock(@Key)", new { Key = GateKey }).ConfigureAwait(false);

	private async Task<bool> IsWaitingAtGateAsync(string mode)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		return await connection.ExecuteScalarAsync<bool>(
			"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND objid = @Gate AND NOT granted AND mode = @Mode)",
			new { Gate = (int)GateKey, Mode = mode }).ConfigureAwait(false);
	}

	private static Task<long> PositionAsync(NpgsqlConnection connection, string eventId) =>
		connection.ExecuteScalarAsync<long>(
			$"SELECT sequence_number FROM audit.{Table} WHERE event_id = @Id", new { Id = eventId });

	private async Task ExactlyOneAsync(string sql, object args)
	{
		await using var connection = await OpenAsync().ConfigureAwait(false);
		(await connection.ExecuteAsync(sql, args).ConfigureAwait(false))
			.ShouldBe(1, "the record must exist, or the arm tampered with nothing");
	}

	private async Task<NpgsqlConnection> OpenAsync()
	{
		var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		return connection;
	}

	private PostgresAuditStore Build(IAuditIntegrityStrategy integrity, string table) =>
		new(
			Microsoft.Extensions.Options.Options.Create(new PostgresAuditOptions
			{
				ConnectionString = _instanceConnectionString ?? _fixture.ConnectionString,
				SchemaName = "audit",
				TableName = table,
				CommandTimeoutSeconds = 60,
				EnableHashChain = true,
			}),
			integrity,
			AuditIntegrityTestStrategy.SigningKeys(),
			new TestTenantContext(TenantScope.UntenantedSentinel),
			EnabledTestLogger.Create<PostgresAuditStore>());

	private sealed class InFlightAppend(NpgsqlConnection connection) : IAsyncDisposable
	{
		public NpgsqlConnection Connection { get; } = connection;

		public NpgsqlTransaction? Transaction { get; set; }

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
