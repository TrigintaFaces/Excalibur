// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Dapper;

using Excalibur.Cdc.Postgres;

using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Postgres;

/// <summary>
/// Locks that a large column PostgreSQL did not transmit is reported as untransmitted rather than as a
/// changed value, so an applier does not overwrite data the source still holds.
/// </summary>
/// <remarks>
/// <para>
/// PostgreSQL stores a large value out of line and sends it on the replication stream only when it
/// CHANGES. An update that touches some other column therefore carries that column with no value at all --
/// not null, not the previous contents, nothing. The replication protocol marks it, and Npgsql surfaces
/// the mark as <c>ReplicationValue.IsUnchangedToastedValue</c>.
/// </para>
/// <para>
/// <b>What shipped, and why it is a data-loss defect rather than a cosmetic one.</b> The processor returned
/// the literal string <c>&lt;TOASTED&gt;</c> as that column's new value. An applier writing a change set to
/// a target replaces the real contents with those ten characters, and because the column also reported
/// <c>HasChanged</c> as true -- the placeholder differs from the old value, so the comparison said
/// "changed" -- an applier filtering on changed columns was steered directly into the overwrite. Nothing
/// downstream can detect it: the value is well-formed, the write succeeds, and the source still holds data
/// the target no longer has.
/// </para>
/// <para>
/// <b>Why REPLICA IDENTITY FULL.</b> It is what makes the merge path reachable. With the default replica
/// identity an update carries no old tuple, so <c>BuildUpdateChanges</c> returns the new columns untouched
/// and never reconstructs them. Under FULL it rebuilds every column, which is where the untransmitted mark
/// was being dropped -- and since PostgreSQL only omits an unchanged large value on an UPDATE, that merge
/// is the only place the mark is ever read. An arm using the default identity would pass against code that
/// loses the mark on the one path it applies to.
/// </para>
/// <para>
/// <b>What makes it non-vacuous.</b> The fixture constructs a column whose value is genuinely stored out of
/// line (<c>SET STORAGE EXTERNAL</c> defeats compression, and the value is hex so it compresses poorly) and
/// then updates a DIFFERENT column, which is the only arrangement that produces the mark at all. Restore
/// the placeholder return in <c>PostgresCdcProcessor.GetValueAsync</c>, or drop
/// <c>IsValueUntransmitted</c> from the merge in <c>BuildUpdateChanges</c>, and this arm reddens. The
/// control assertion on the touched column fails first if the update was never delivered, so a stream that
/// did not run reads as its own failure rather than as this one.
/// </para>
/// <para>
/// Requires a real wal_level=logical PostgreSQL and is never skipped.
/// </para>
/// </remarks>
[Collection(ContainerCollections.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Component", "Data.Postgres")]
public sealed class PostgresCdcUnchangedToastIntegrationShould : IntegrationTestBase
{
	private static readonly TimeSpan StreamWindow = TimeSpan.FromSeconds(10);

	private readonly PostgresFixture _pgFixture;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresCdcUnchangedToastIntegrationShould"/> class.
	/// </summary>
	/// <param name="pgFixture">The shared Postgres container fixture.</param>
	public PostgresCdcUnchangedToastIntegrationShould(PostgresFixture pgFixture)
	{
		_pgFixture = pgFixture;
	}

	/// <summary>
	/// An unchanged out-of-line value is reported as untransmitted, never as a changed placeholder.
	/// </summary>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task ReportAnUnchangedLargeValueAsUntransmitted_RatherThanAsAChangedPlaceholder()
	{
		_pgFixture.DockerAvailable.ShouldBeTrue(
			"the unchanged-toast mark exists only in the pgoutput wire encoding, which no mock can exhibit, "
			+ "so this arm requires a real wal_level=logical container and is never skipped.");

		var connectionString = _pgFixture.ConnectionString;
		var suffix = Guid.NewGuid().ToString("N")[..8];
		var tableName = $"cdc_toast_{suffix}";
		var publicationName = $"cdc_toast_pub_{suffix}";
		var slotName = $"cdc_toast_slot_{suffix}";
		var schemaName = $"cdc_toast_{suffix}";
		var processorId = $"pg-toast-{suffix}";

		await using (var conn = new NpgsqlConnection(connectionString))
		{
			await conn.OpenAsync(TestCancellationToken);
			await conn.ExecuteAsync(
				$"CREATE TABLE {tableName} (id int PRIMARY KEY, label text NOT NULL, big text NOT NULL);");

			// EXTERNAL stores the value out of line WITHOUT compressing it, which is what guarantees the
			// value is actually toasted. Left compressible, a few kilobytes of text can stay inline and the
			// mark this arm is about is never produced -- the arm would pass having tested nothing.
			await conn.ExecuteAsync($"ALTER TABLE {tableName} ALTER COLUMN big SET STORAGE EXTERNAL;");

			// FULL is what makes the merge path reachable -- see the remarks.
			await conn.ExecuteAsync($"ALTER TABLE {tableName} REPLICA IDENTITY FULL;");
			await conn.ExecuteAsync($"CREATE PUBLICATION {publicationName} FOR TABLE {tableName};");
		}

		var stateStore = new PostgresCdcStateStore(
			connectionString,
			MsOptions.Create(new PostgresCdcStateStoreOptions { SchemaName = schemaName, TableName = "state" }));

		PostgresCdcProcessor NewProcessor() => new(
			MsOptions.Create(new PostgresCdcOptions
			{
				ConnectionString = connectionString,
				PublicationName = publicationName,
				ReplicationSlotName = slotName,
				ProcessorId = processorId,
				TableNames = [tableName],
				BatchSize = 10,
				Replication = new PostgresCdcReplicationOptions { AutoCreateSlot = true },
			}),
			stateStore,
			NullLogger<PostgresCdcProcessor>.Instance);

		try
		{
			// The slot must exist before the changes so it retains them.
			await using (var slotInit = NewProcessor())
			{
				await DriveForWindowAsync(slotInit, static (_, _) => Task.CompletedTask);
			}

			await using (var conn = new NpgsqlConnection(connectionString))
			{
				await conn.OpenAsync(TestCancellationToken);

				// repeat(md5(...)) is hex, so it compresses poorly and stays out of line under EXTERNAL.
				await conn.ExecuteAsync(
					$"INSERT INTO {tableName} (id, label, big) "
					+ "VALUES (1, 'before', repeat(md5(random()::text), 2000));");

				// The UPDATE touches label ONLY. big is unchanged, so PostgreSQL omits its value.
				await conn.ExecuteAsync($"UPDATE {tableName} SET label = 'after' WHERE id = 1;");
			}

			var labelNewValues = new ConcurrentQueue<string>();
			var bigObservations = new ConcurrentQueue<(bool Untransmitted, bool HasChanged, string? NewValue)>();

			Task Handler(PostgresDataChangeEvent change, CancellationToken ct)
			{
				if (change.ChangeType == PostgresDataChangeType.Update)
				{
					foreach (var column in change.Changes)
					{
						if (column.ColumnName == "label" && column.NewValue?.ToString() is { Length: > 0 } label)
						{
							labelNewValues.Enqueue(label);
						}

						if (column.ColumnName == "big")
						{
							bigObservations.Enqueue(
								(column.IsValueUntransmitted, column.HasChanged, column.NewValue?.ToString()));
						}
					}
				}

				return Task.CompletedTask;
			}

			await using (var processor = NewProcessor())
			{
				await DriveForWindowAsync(processor, Handler);
			}

			// CONTROL first: the update must have been delivered at all. Without this, a stream that never
			// ran would fail the assertions below and read as this defect rather than as an absent update.
			labelNewValues.ShouldContain(
				"after",
				"control: the update was not delivered. No new value for the touched column means the "
				+ "replication stream did not run or the publication did not carry this table, which is a "
				+ "different failure from the one this arm is about.");

			bigObservations.ShouldNotBeEmpty(
				"control: the unchanged large column was not present in the change set at all, so there was "
				+ "nothing to assert about it. The fixture is meant to produce it as an untransmitted "
				+ "column; an empty set means the value was not actually stored out of line.");

			// THE PROPERTY, stated three ways because the shipped defect broke all three.
			foreach (var (untransmitted, hasChanged, newValue) in bigObservations)
			{
				newValue.ShouldNotBe(
					"<TOASTED>",
					"the processor substituted its own placeholder for a value PostgreSQL did not send. An "
					+ "applier writes that string to the target, replacing contents the source still holds, "
					+ "and nothing downstream can detect that it happened.");

				untransmitted.ShouldBeTrue(
					"an unchanged large value is omitted from the stream, and the change must say so. "
					+ "Without the mark a consumer cannot tell an absent value from a SQL NULL, which are "
					+ "the two things that arrive identically.");

				hasChanged.ShouldBeFalse(
					"PostgreSQL omits a large value precisely when it did NOT change, so reporting a change "
					+ "here steers an applier filtering on changed columns straight into the overwrite.");
			}
		}
		finally
		{
			await CleanupAsync(connectionString, tableName, publicationName, slotName, schemaName);
			await stateStore.DisposeAsync();
		}
	}

	private async Task DriveForWindowAsync(
		PostgresCdcProcessor processor,
		Func<PostgresDataChangeEvent, CancellationToken, Task> handler)
	{
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
		cts.CancelAfter(StreamWindow);

		for (var attempt = 0; attempt < 3 && !cts.Token.IsCancellationRequested; attempt++)
		{
			try
			{
				_ = await processor.ProcessBatchAsync(handler, cts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
			{
				// Unbounded stream: a batch with fewer than BatchSize changes ends via the token.
			}
		}
	}

	private async Task CleanupAsync(
		string connectionString, string tableName, string publicationName, string slotName, string schemaName)
	{
		try
		{
			await using var conn = new NpgsqlConnection(connectionString);
			await conn.OpenAsync(TestCancellationToken);
			await conn.ExecuteAsync($"DROP PUBLICATION IF EXISTS {publicationName};");
			await conn.ExecuteAsync(
				"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = @slotName;",
				new { slotName });
			await conn.ExecuteAsync($"DROP TABLE IF EXISTS {tableName};");
			await conn.ExecuteAsync($"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
		}
		catch
		{
			// Best-effort cleanup; never mask the test's own outcome.
		}
	}
}
