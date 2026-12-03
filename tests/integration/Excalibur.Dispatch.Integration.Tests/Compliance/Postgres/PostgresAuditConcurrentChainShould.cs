// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Dapper;

using Excalibur.AuditLogging.Postgres;
using Excalibur.Compliance;

using Npgsql;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>
/// Concurrent writes through ONE store instance, against REAL Postgres: a trail nobody touched must not be
/// reported as tampered merely because it was written by a busy process.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect.</b> <c>StoreAsync</c> takes the chain lock, reads the head of the chain partition,
/// computes this record's tag against it, and RELEASES — and only then builds its parameters and executes
/// the insert. The insert is outside the lock. Two threads in one process therefore both read the same head
/// tag and both write records naming it, forking the chain. A later verification walk finds a record whose
/// stored predecessor is not the record actually preceding it and reports removal, insertion or reordering.
/// </para>
/// <para>
/// <b>Why that is severe rather than untidy.</b> The verdict is emitted by a compliance artifact to an
/// auditor, and it says the trail was tampered with. It is a false accusation, and the second-order cost is
/// worse than the first: once a violations verdict can be produced by an ordinarily busy store, a genuine
/// tamper becomes deniable. The control stops being evidence of anything.
/// </para>
/// <para>
/// <b>The SQL Server store is the design.</b> It holds the same lock across its insert and returns from
/// inside the guarded block, and its own comments state the invariant in terms — the lock must span from
/// hash computation through INSERT. That comment does not exist in the Postgres file. The two providers
/// express one intent with opposite results, and the divergence is a refactoring artifact: SQL Server
/// duplicates its insert call to keep the lock spanning both the chained and unchained paths, Postgres
/// factors the insert out so both paths share one call site, and that de-duplication is what moved it
/// outside the lock. The cleaner-looking code is the broken one, which is why reading either file alone
/// makes it look correct.
/// </para>
/// <para>
/// <b>This is the third instance of this class on this seam</b>, and the sibling range-verification class
/// records the previous two — which both providers carried independently. A false accusation of tampering
/// is the recurring failure here, not a missing record.
/// </para>
/// <para>
/// <b>Why the arms are paired.</b> "No violation is reported" is satisfied perfectly by a verifier that
/// reports nothing at all, which is how this class of fix hides. The second arm pins that a genuinely
/// rewritten record is STILL detected after the same concurrent write, so an implementation that simply
/// stopped reporting fails rather than looks fixed.
/// </para>
/// <para>
/// <b>Writer count.</b> The window between the release and the insert spans parameter construction, a
/// connection open and a round trip, so it is wide. The count is set well above the point where serial
/// execution would be a coincidence rather than tuned to the defect — an arm that needs a precise count to
/// go red is measuring the scheduler, not the code.
/// </para>
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class PostgresAuditConcurrentChainShould : IAsyncLifetime
{
	/// <summary>Fixed rather than relative to now: the verification window is derived from it.</summary>
	private static readonly DateTimeOffset TrailStart = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

	/// <summary>Concurrent writers through one store. See the writer-count note in the class remarks.</summary>
	private const int Writers = 24;

	/// <summary>Its own table: the sibling classes truncate theirs on init and must not race this one.</summary>
	private const string TableName = "audit_concurrent_chain";

	private readonly PostgresFixture _fixture;

	public PostgresAuditConcurrentChainShould(PostgresFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	public async ValueTask InitializeAsync()
	{
		// Never skip-gated. An arm that quietly does not run is how a false accusation reached a shipped
		// compliance surface twice already on this seam.
		_fixture.DockerAvailable.ShouldBeTrue(
			"Postgres container must be available — audit chain concurrency is never skipped.");

		await EnsureSchemaAsync().ConfigureAwait(false);
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	/// <summary>
	/// THE ARM THIS CLASS EXISTS FOR. A trail written by concurrent writers through one store, which nobody
	/// touched, verifies clean.
	/// </summary>
	[Fact]
	public async Task ReportAConcurrentlyWrittenTrailVerified_WhenNobodyTouchedIt()
	{
		var store = CreateStore();

		await WriteConcurrentlyAsync(store).ConfigureAwait(false);

		var result = await store
			.VerifyChainIntegrityAsync(At(1), At(Writers), CancellationToken.None)
			.ConfigureAwait(false);

		result.Outcome.ShouldBe(
			AuditIntegrityOutcome.Verified,
			"a trail nobody touched must not be reported as tampered because the process writing it was "
			+ "busy. First violation: " + (result.FirstViolationEventId ?? "<none>")
			+ "; description: " + (result.ViolationDescription ?? "<none>"));

		result.EventsVerified.ShouldBe(
			Writers,
			"every record must be examined — a clean verdict over a short walk is not a clean trail");
	}

	/// <summary>
	/// The paired arm. Concurrency must not cost the detection the chain exists for: a genuinely rewritten
	/// record is still caught after the same concurrent write.
	/// </summary>
	[Fact]
	public async Task StillDetectARewrittenRecord_AfterTheSameConcurrentWrite()
	{
		var store = CreateStore();

		var ids = await WriteConcurrentlyAsync(store).ConfigureAwait(false);

		// A record in the middle of the trail by SEQUENCE, which concurrency decides rather than the
		// writer index -- so the target is read back from the store rather than assumed.
		var target = await MiddleEventIdBySequenceAsync().ConfigureAwait(false);
		target.ShouldNotBeNull("the trail must contain the records the previous arm wrote");
		ids.ShouldContain(target!, "the record chosen must be one of this arm's own writes");

		await RewriteEventHashAsync(target!).ConfigureAwait(false);

		var result = await store
			.VerifyChainIntegrityAsync(At(1), At(Writers), CancellationToken.None)
			.ConfigureAwait(false);

		result.Outcome.ShouldBe(
			AuditIntegrityOutcome.ViolationsDetected,
			"a rewritten record must still be detected -- otherwise the arm above is satisfied by a "
			+ "verifier that reports nothing");
	}

	/// <summary>Drives <see cref="Writers"/> concurrent stores through one store instance.</summary>
	/// <returns>The event ids written.</returns>
	private static async Task<IReadOnlyList<string>> WriteConcurrentlyAsync(IAuditStore store)
	{
		var ids = new string[Writers];
		var writes = new Task[Writers];

		for (var i = 0; i < Writers; i++)
		{
			var index = i + 1;
			ids[i] = "concurrent-chain-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

			// Task.Run rather than invoking StoreAsync inline: the calls must be able to interleave at the
			// release-before-insert window, and a loop awaiting each one in turn cannot produce that.
			writes[i] = Task.Run(() => store.StoreAsync(
				new AuditEvent
				{
					EventId = ids[index - 1],
					EventType = AuditEventType.DataAccess,
					Action = "action-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
					Outcome = AuditOutcome.Success,
					Timestamp = At(index),
					ActorId = "actor-1",
					TenantId = null
				},
				CancellationToken.None));
		}

		await Task.WhenAll(writes).ConfigureAwait(false);
		return ids;
	}

	private static DateTimeOffset At(int minute) => TrailStart.AddMinutes(minute);

	private IAuditStore CreateStore() =>
		new PostgresAuditStore(
			Microsoft.Extensions.Options.Options.Create(new PostgresAuditOptions
			{
				ConnectionString = _fixture.ConnectionString,
				SchemaName = "audit",
				TableName = TableName,
				CommandTimeoutSeconds = 30,
				EnableHashChain = true
			}),
			AuditIntegrityTestStrategy.Create(), AuditIntegrityTestStrategy.SigningKeys(),
			new TestTenantContext(TenantScope.UntenantedSentinel),
			EnabledTestLogger.Create<PostgresAuditStore>());

	/// <summary>Reads back the event id sitting in the middle of the trail by sequence.</summary>
	private async Task<string?> MiddleEventIdBySequenceAsync()
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);

		return await connection.ExecuteScalarAsync<string?>(
			new CommandDefinition(
				$"SELECT event_id FROM audit.{TableName} ORDER BY sequence_number OFFSET @Skip LIMIT 1",
				new { Skip = Writers / 2 },
				cancellationToken: CancellationToken.None)).ConfigureAwait(false);
	}

	/// <summary>Rewrites a record's own MAC, which is a content alteration rather than a linkage one.</summary>
	private async Task RewriteEventHashAsync(string eventId)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);

		var affected = await connection.ExecuteAsync(
			new CommandDefinition(
				$"UPDATE audit.{TableName} SET event_hash = @Hash WHERE event_id = @EventId",
				new { Hash = new string('0', 64), EventId = eventId },
				cancellationToken: CancellationToken.None)).ConfigureAwait(false);

		affected.ShouldBe(1, "the record to rewrite must exist, or this arm proves nothing");
	}

	/// <summary>
	/// Creates this class's own audit table and clears it. <c>tenant_id</c> is NULLABLE, matching what the
	/// store writes.
	/// </summary>
	private async Task EnsureSchemaAsync()
	{
		var createSchemaAndTableSql = $"""
			CREATE SCHEMA IF NOT EXISTS audit;

			CREATE TABLE IF NOT EXISTS audit.{TableName} (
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

			TRUNCATE TABLE audit.{TableName} RESTART IDENTITY;
			""";

		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
		_ = await connection.ExecuteAsync(createSchemaAndTableSql).ConfigureAwait(false);
	}
}
