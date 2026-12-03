// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Compliance;

using Npgsql;

namespace Excalibur.AuditLogging.Postgres;

/// <summary>
/// The one statement sequence by which a record joins a hash chain in PostgreSQL.
/// </summary>
internal static class PostgresAuditChainAppend
{
	/// <summary>
	/// Appends a record to its chain if, and only if, the chain's head is still the record it was signed to
	/// follow.
	/// </summary>
	/// <returns>
	/// The stored record's sequence number; or no sequence number and the chain's present head tag, when
	/// another writer extended the chain first and nothing was written.
	/// </returns>
	/// <remarks>
	/// <para>
	/// One command, one transaction: take the partition's lock, insert only if the chain's head is the head
	/// named, commit. The head is read once, inside the inserting statement. The lock is what makes the head comparison and the insert one step as seen by every
	/// other writer of this chain, in this process or another, and it is held for the duration of this
	/// command on the server and never across a round trip. A record is therefore committed only while
	/// naming the record that precedes it, which is the invariant verification reads: within a partition
	/// the committed rows, in sequence order, are always an unbroken run of the chain.
	/// </para>
	/// <para>
	/// The lock and the insert are separate statements, and the transaction is READ COMMITTED by its own
	/// text rather than by the server's default, because the property depends on both. PostgreSQL fixes a
	/// statement's view of the table when the statement starts: an insert that took the lock itself would
	/// compare against the head as it was before the wait. Under REPEATABLE READ the same is true of the
	/// whole transaction, whose view is fixed by its first statement — the lock.
	/// </para>
	/// <para>
	/// The lock is keyed by the table's identity as the database resolves it, so two hosts configured with
	/// two spellings of one table still take one lock, and by a digest of the partition.
	/// </para>
	/// </remarks>
	public static async Task<Attempt> TryAsync(
		NpgsqlConnection connection,
		PostgresAuditOptions options,
		PostgresAuditExportOutbox? exportOutbox,
		DynamicParameters parameters,
		AuditEvent storedEvent,
		string chainTenant,
		string partitionPredicate,
		string insertColumnsAndValues,
		CancellationToken cancellationToken)
	{
		parameters.Add("ChainTable", options.FullyQualifiedTableName);
		parameters.Add("ChainPartition", AuditChainLock.Key(chainTenant, storedEvent.ApplicationName));

		// The intents are written only if the record was: a record refused because the chain moved must not
		// leave export intents behind for an event that was never stored.
		var intents = exportOutbox is null || exportOutbox.ExporterNames.Count == 0
			? string.Empty
			: $@",
				intents AS ({exportOutbox.BuildEnqueue(storedEvent, parameters, onlyWhen: "EXISTS (SELECT 1 FROM stored)").Trim().TrimEnd(';')})";

		// The chain's head is read once, by the statement that inserts: every part of that statement sees
		// the table as it stood when the statement began, which is after the lock was granted.
		var sql = $@"
			BEGIN ISOLATION LEVEL READ COMMITTED;
			SELECT pg_advisory_xact_lock(COALESCE(to_regclass(@ChainTable)::oid::int4, 0), @ChainPartition)::text;
			WITH chain_head AS MATERIALIZED (
					SELECT event_hash
					FROM {options.FullyQualifiedTableName}
					WHERE {partitionPredicate}
					ORDER BY sequence_number DESC
					LIMIT 1),
				stored AS (
					INSERT INTO {options.FullyQualifiedTableName}
					{insertColumnsAndValues}
					WHERE (SELECT event_hash FROM chain_head) IS NOT DISTINCT FROM @PreviousEventHash::text
					RETURNING sequence_number){intents}
			SELECT (SELECT sequence_number FROM stored), (SELECT event_hash FROM chain_head);
			COMMIT;";

		try
		{
			var results = await connection.QueryMultipleAsync(
					new CommandDefinition(sql, parameters, commandTimeout: options.CommandTimeoutSeconds,
						cancellationToken: cancellationToken))
				.ConfigureAwait(false);

			await using (results.ConfigureAwait(false))
			{
				_ = await results.ReadAsync<string>().ConfigureAwait(false);
				var (sequenceNumber, presentHead) =
					await results.ReadSingleAsync<(long? SequenceNumber, string? Head)>().ConfigureAwait(false);
				return new Attempt(sequenceNumber, presentHead);
			}
		}
		catch
		{
			// The transaction was opened by this command's own text, so a failure part-way leaves it open on
			// the connection with the partition's lock still held. It is ended here rather than left to the
			// pool: until it ends, every other append to this chain waits.
			await EndAbandonedAppendAsync(connection).ConfigureAwait(false);
			throw;
		}
	}

	private static async Task EndAbandonedAppendAsync(NpgsqlConnection connection)
	{
		try
		{
			_ = await connection.ExecuteAsync("ROLLBACK").ConfigureAwait(false);
		}
#pragma warning disable CA1031 // The original failure is the one the caller must see; this is cleanup of it.
		catch
#pragma warning restore CA1031
		{
			// The connection could not be reached, so the server ends the transaction with the session; closing
			// the physical connection makes that immediate instead of leaving it to the pool.
			NpgsqlConnection.ClearPool(connection);
		}
	}

	/// <summary>The outcome of one conditional append.</summary>
	/// <param name="SequenceNumber">The stored record's sequence number, or <see langword="null"/> when nothing was written.</param>
	/// <param name="Head">The chain's head tag as the command left it.</param>
	internal readonly record struct Attempt(long? SequenceNumber, string? Head);
}
