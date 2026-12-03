// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Outbox.Postgres;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Npgsql;

using Shouldly;

using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Locks that completing an outbox message refuses a statement matching more than one row, rather than
/// deleting every match.
/// </summary>
/// <remarks>
/// <para>
/// <b>The claim and the completion address rows differently, and only the primary key makes them agree.</b>
/// The claim is one indivisible statement whose updated rows are the rows its own locked CTE selected --
/// addressed positionally, by membership in a row set, which is exact under any schema. The completion is
/// a separate statement in a separate transaction addressing the row BY VALUE, <c>WHERE message_id =
/// @MessageId</c>, which is exact only while the id is a key.
/// </para>
/// <para>
/// <b>The only thing making it a key is a script the consumer applies by hand</b>, and the shipped script
/// argues against itself: it keys the outbox on one column while keying the dead-letter table on
/// <c>(Id, TenantId)</c>. Those encode contradictory beliefs about whether ids collide across tenants, and
/// a consumer who provisions the composite shape -- or who sets message ids themselves, which is public
/// and shipped surface -- gets a table where two rows can share an id.
/// </para>
/// <para>
/// <b>What that cost before this arm.</b> The completion on this provider DELETES the row, and its guard
/// tested <c>deleted == 0</c>. A rowcount of two passed it: both rows were deleted, one of them never
/// handed to a transport, with no dead-letter copy and no row left to explain it. Silent, unrecoverable,
/// and invisible to every other check -- the XML doc one layer above the guard asserted the return was
/// "0 or 1", which is the premise the guard depended on written down as though it were established.
/// </para>
/// <para>
/// <b>Why this arm requires real PostgreSQL and is never skipped.</b> The defect IS a rowcount from a
/// multi-row match under a composite key. No mock can exhibit that -- a faked store returns whatever it
/// was told, and the one value that matters here is the one the database computes.
/// </para>
/// <para>
/// <b>What makes it non-vacuous.</b> Restore the guard to <c>deleted == 0</c> and this arm reddens on its
/// first assertion, because the completion succeeds. The liveness arm below then fails too if the guard is
/// made to refuse everything, which is the other direction and would stop every ordinary completion.
/// </para>
/// </remarks>
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
[Trait("Database", "Postgres")]
public sealed class PostgresCompletionRefusesAMultiRowMatchShould(PostgresOutboxStoreContainerFixture fixture)
{
	/// <summary>
	/// SAFETY: two rows sharing an id means the completion refuses and deletes neither.
	/// </summary>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task RefuseToCompleteWhenTheIdMatchesMoreThanOneRow()
	{
		await PrepareAsync().ConfigureAwait(false);
		await using var connection = await OpenAsync().ConfigureAwait(false);

		var table = $"outbox_composite_{Guid.NewGuid():N}";

		// A real composite-key outbox table: the shape a consumer gets by keying on (message_id,
		// tenant_id), which is how the shipped dead-letter table is keyed.
		_ = await connection.ExecuteAsync(
			$"CREATE TABLE public.{table} (LIKE public.outbox INCLUDING ALL); "
			+ $"ALTER TABLE public.{table} DROP CONSTRAINT {table}_pkey; "
			+ $"ALTER TABLE public.{table} ADD PRIMARY KEY (message_id, tenant_id)").ConfigureAwait(false);

		try
		{
			var store = Store(connection, table);
			var sharedId = Guid.NewGuid().ToString("N");

			// TWO rows, ONE id, different owners -- expressible only because the key is composite.
			await StageAsync(store, sharedId, "tenant-a").ConfigureAwait(false);
			await StageAsync(store, sharedId, "tenant-b").ConfigureAwait(false);

			(await connection.ExecuteScalarAsync<long>(
				$"SELECT count(*) FROM public.{table} WHERE message_id=@Id", new { Id = sharedId })
				.ConfigureAwait(false))
				.ShouldBe(
					2,
					"control: the fixture must actually hold two rows under one id. One row means the "
					+ "composite key did not take, and this arm would be testing the ordinary path.");

			var error = await Should.ThrowAsync<InvalidOperationException>(
				async () => await store.MarkSentAsync(sharedId, CancellationToken.None).ConfigureAwait(false))
				.ConfigureAwait(false);

			error.Message.ShouldContain(
				"keyed on more than message_id",
				Case.Sensitive,
				"the refusal must name the cause. The statement now refuses BEFORE deleting, so it cannot "
				+ "report a rowcount of two -- it reports zero, the same as a genuinely absent row. The "
				+ "message is therefore the only thing that can tell a consumer their table is keyed in a "
				+ "shape this store does not support.");

			(await connection.ExecuteScalarAsync<long>(
				$"SELECT count(*) FROM public.{table} WHERE message_id=@Id", new { Id = sharedId })
				.ConfigureAwait(false))
				.ShouldBe(
					2,
					"NEITHER row may be deleted. This is the whole property: the previous guard deleted "
					+ "both, so a message that was never dispatched vanished with no dead-letter copy and "
					+ "no row left to explain it. Refusing leaves both claimable, and a redelivery is "
					+ "something at-least-once already permits.");
		}
		finally
		{
			_ = await connection.ExecuteAsync($"DROP TABLE public.{table}").ConfigureAwait(false);
		}
	}

	/// <summary>
	/// LIVENESS: an ordinary single-row completion still succeeds and still deletes its row.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by a guard that refuses every completion, which
	/// would leave every message permanently claimable -- an infinite redelivery of everything, which is
	/// far worse than the defect being fixed. This arm runs against the ordinary single-column key.
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task StillCompleteAnOrdinarySingleRowMatch()
	{
		await PrepareAsync().ConfigureAwait(false);
		await using var connection = await OpenAsync().ConfigureAwait(false);

		var store = Store(connection);
		var id = await StageAsync(store, Guid.NewGuid().ToString("N"), tenantId: null).ConfigureAwait(false);

		await store.MarkSentAsync(id, CancellationToken.None).ConfigureAwait(false);

		(await connection.ExecuteScalarAsync<long>(
			"SELECT count(*) FROM public.outbox WHERE message_id=@Id", new { Id = id })
			.ConfigureAwait(false))
			.ShouldBe(
				0,
				"an ordinary completion must still delete its row. A guard that refuses everything would "
				+ "satisfy the safety arm above while leaving every message claimable forever.");
	}

	private PostgresOutboxStore Store(NpgsqlConnection connection, string table = "outbox")
	{
		var db = A.Fake<IDb>();
		_ = A.CallTo(() => db.Connection).Returns(connection);
		return new PostgresOutboxStore(
			db,
			Options.Create(new PostgresOutboxStoreOptions
			{
				OutboxTableName = table,
				ReservationTimeout = 300,
				FailureBackoffFloorSeconds = 30,
			}),
			NullLogger<PostgresOutboxStore>.Instance);
	}

	private static async Task<string> StageAsync(PostgresOutboxStore store, string id, string? tenantId)
	{
		var message = new OutboundMessage("type", new byte[] { 0, 255, 128, 1 }, "destination") { Id = id };

		if (tenantId is not null)
		{
			message.TenantId = tenantId;
		}

		await store.StageMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
		return message.Id;
	}

	private async Task PrepareAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("real provider controls cannot become skipped passes");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await fixture.CleanupTableAsync().ConfigureAwait(false);
	}

	private async Task<NpgsqlConnection> OpenAsync()
	{
		var connection = fixture.CreateConnection();
		try
		{
			await connection.OpenAsync().ConfigureAwait(false);
			return connection;
		}
		catch
		{
			await connection.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}
}
