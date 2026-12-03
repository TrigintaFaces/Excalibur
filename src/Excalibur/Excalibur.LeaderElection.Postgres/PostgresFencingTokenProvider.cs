// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch.LeaderElection.Fencing;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace Excalibur.LeaderElection.Postgres;

/// <summary>
/// Postgres-backed <see cref="IFencingTokenProvider"/> implementation.
/// </summary>
/// <remarks>
/// <para>
/// Uses a dedicated per-resource Postgres <c>SEQUENCE</c> as the atomic monotonic mint: <c>nextval</c> is the
/// purpose-built, strictly-increasing counter (gaps on rollback are fine — the value only ever increases).
/// The first leader receives <c>1</c> and every subsequent acquisition is strictly greater, so the monotonic
/// invariant holds without a read-modify-write race that could mint two equal tokens. Mirrors the Redis
/// reference and the SqlServer sibling.
/// </para>
/// <para>
/// Validation is fail-closed against the current high-water mark: a token is accepted only when it is at or
/// above the stored sequence value, so a stale leader whose lease was taken over by a new leader (which
/// advanced the sequence) is rejected (Martin Kleppmann's fencing-token pattern).
/// </para>
/// <para>
/// <b>Injection safety:</b> the per-resource sequence name is <c>fencing_</c> + the lowercase hex SHA-256 of
/// the resource id — never raw caller input — so it is a valid, lowercase (unquoted) Postgres identifier and
/// immune to SQL injection. <c>GetTokenAsync</c> reads <c>pg_sequences.last_value</c> via a parameterized
/// query (NULL until the first <c>nextval</c> — the idiomatic "no token issued yet" signal). The provider
/// opens its own short-lived pooled connections (separate from the election's dedicated, pooling-disabled lock
/// connection). The leader election does not mint through those connections: it draws its tenure's token in
/// the same statement that takes the advisory lock, on its own lock session, so a candidate whose lock was
/// lost cannot draw a token above the candidate that took the lock after it.
/// </para>
/// </remarks>
internal sealed class PostgresFencingTokenProvider : IFencingTokenIssuer
{
	private readonly string _connectionString;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresFencingTokenProvider"/> class.
	/// </summary>
	/// <param name="connectionString">The Postgres connection string (same database as the leader election).</param>
	public PostgresFencingTokenProvider(string connectionString)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
		// Fencing is infrastructure state, independent of a caller business transaction.
		// Rolling back the first CREATE SEQUENCE must never reset an issued counter.
		_connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false }.ConnectionString;
	}

	/// <inheritdoc />
	[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "The only interpolated token is the sequence name from SequenceName(): 'fencing_' + " +
			"lowercase-hex SHA-256 of the resource id, i.e. exclusively [0-9a-f] and never raw caller input, so it " +
			"cannot carry SQL injection. Postgres DDL identifiers (CREATE SEQUENCE / nextval) cannot be " +
			"parameterized, so the provably-safe name is necessarily inlined.")]
	public async ValueTask<long> IssueTokenAsync(string resourceId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
		cancellationToken.ThrowIfCancellationRequested();

		var sequenceName = SequenceName(resourceId);

		// nextval is atomic and strictly monotonic. CREATE SEQUENCE IF NOT EXISTS is NOT concurrency-safe,
		// whatever its name suggests: the existence check and the catalog insert are separate steps, so two
		// sessions creating the same sequence race and the loser is rejected by the catalog. WHICH error it
		// gets is not single-valued: this previously named only 23505 (unique_violation on
		// pg_class_relname_nsp_index), and a real concurrent mint on PostgreSQL 17 raised 42P07
		// (duplicate_table) instead -- a sequence is a relation, so the duplicate-relation check can
		// reject it before the index does. The guard was correct in shape and filtered on a code the
		// server does not always raise, so the loser's exception escaped the retry it was written for.
		// Both states are accepted below; neither is swallowed on the retry path.
		// Upstream is explicit that IF NOT EXISTS makes no concurrency guarantee. Two leaders minting for the
		// same resource on a fresh deployment is exactly that race, so the loser retries below -- by then the
		// sequence exists and the second attempt takes the plain nextval path. The name is hash-derived
		// lowercase hex (injection-proof) so inlining it as an identifier is safe.
		var sql =
			$"CREATE SEQUENCE IF NOT EXISTS {sequenceName}; SELECT nextval('{sequenceName}');";

		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var command = new NpgsqlCommand(sql, connection);
		try
		{
			var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			return Convert.ToInt64(result, CultureInfo.InvariantCulture);
		}
		catch (PostgresException ex) when (IsLostCreateRace(ex.SqlState))
		{
			// Lost the CREATE SEQUENCE race to a concurrent minter. The sequence exists now, so the only thing
			// left to do is draw from it. Retried WITHOUT the CREATE so this cannot recurse: a second rejection here
			// would mean something other than the create raced, and it propagates rather than being swallowed.
			_ = ex;

			await using var retry = new NpgsqlCommand(
				$"SELECT nextval('{sequenceName}');", connection);

			var retried = await retry.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			return Convert.ToInt64(retried, CultureInfo.InvariantCulture);
		}
		catch (PostgresException ex) when (ex.SqlState == SequenceLimitExceededSqlState)
		{
			// A NO CYCLE bigint sequence raises 2200H (sequence_generator_limit_exceeded) at its ceiling
			// rather than wrapping; translate to the contract's FencingTokenExhaustedException so a
			// consumer's fail-closed catch relinquishes rather than seeing a raw PostgresException
			// (a wrapped/reused fencing token would be a split-brain catastrophe).
			throw new FencingTokenExhaustedException(
				string.Format(
					CultureInfo.InvariantCulture,
					"Postgres fencing token domain is exhausted for resource '{0}'.",
					resourceId),
				ex)
			{
				ResourceId = resourceId,
			};
		}
	}

	/// <summary>
	/// Selects the issuer an election mints with: the built-in provider itself when it is the selected reader,
	/// so the election can draw the token in its claim statement; an independently registered issuer is refused.
	/// </summary>
	internal static IFencingTokenIssuer? SelectIssuer(IServiceProvider services) =>
		services.SelectClaimMintingIssuer<PostgresFencingTokenProvider>("PostgreSQL");

	/// <summary>
	/// Claims the advisory lock and draws the resource's next token in ONE statement on the lock-holding
	/// session, so the draw happens only while this backend holds the lock: token order equals tenure order.
	/// </summary>
	/// <returns>The token when the lock was granted; <see langword="null"/> when another session holds it.</returns>
	/// <remarks>
	/// Only the sequence creation precedes the claim, and it is harmless: a created, never-drawn sequence
	/// reads back as no token. A draw that fails after the lock was granted (exhaustion) still holds the
	/// lock; the caller must treat the claim as unanswered so its retirement unlocks.
	/// </remarks>
	[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "The only interpolated token is the hash-derived lowercase-hex sequence name from SequenceName(); the lock key is a bound parameter.")]
	internal static async Task<long?> ClaimAndDrawOnSessionAsync(System.Data.Common.DbConnection session, long lockKey,
		string resourceId, int commandTimeoutSeconds, Action beforeClaim, CancellationToken cancellationToken)
	{
		var sequenceName = SequenceName(resourceId);
		await using (var create = session.CreateCommand())
		{
			create.CommandText = $"CREATE SEQUENCE IF NOT EXISTS {sequenceName};";
			create.CommandTimeout = commandTimeoutSeconds;
			try { _ = await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
			catch (PostgresException ex) when (IsLostCreateRace(ex.SqlState)) { /* a concurrent creator won; it exists */ }
		}

		await using var claim = session.CreateCommand();
		// CASE evaluates nextval only when the lock was granted (nextval is volatile, never folded).
		claim.CommandText = $"SELECT CASE WHEN pg_catalog.pg_try_advisory_lock(@lockKey) THEN nextval('{sequenceName}') END";
		claim.CommandTimeout = commandTimeoutSeconds;
		var parameter = claim.CreateParameter();
		parameter.ParameterName = "lockKey";
		parameter.DbType = System.Data.DbType.Int64;
		parameter.Value = lockKey;
		claim.Parameters.Add(parameter);
		beforeClaim();
		try
		{
			var result = await claim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
		}
		catch (PostgresException ex) when (ex.SqlState == SequenceLimitExceededSqlState)
		{
			throw new FencingTokenExhaustedException(
				string.Format(CultureInfo.InvariantCulture, "Postgres fencing token domain is exhausted for resource '{0}'.", resourceId),
				ex)
			{
				ResourceId = resourceId,
			};
		}
	}

	/// <summary>PostgreSQL SQLSTATE raised when a NO CYCLE sequence reaches its ceiling (sequence_generator_limit_exceeded).</summary>
	private const string SequenceLimitExceededSqlState = "2200H";
	/// <summary> 23505: another session won the CREATE SEQUENCE race; the sequence now exists. </summary>
	private const string UniqueViolationSqlState = "23505";

	// A sequence is a relation, so a lost CREATE SEQUENCE race can be rejected by the duplicate-relation
	// check rather than by the catalog's unique index. Observed on PostgreSQL 17 under two concurrent
	// minters for one resource on a fresh deployment -- the shape the retry below exists for.
	private const string DuplicateTableSqlState = "42P07";

	// Both states mean the same thing here: another session created the sequence first. Kept as a named
	// predicate rather than an inline || so the retry path and any future caller cannot drift apart.
	// INTERNAL rather than private so the state LIST can be locked directly. The race that exposes it is
	// timing-dependent -- CREATE SEQUENCE IF NOT EXISTS only errors when one session s existence check
	// precedes another s catalog insert -- so an integration arm detects this defect at best occasionally,
	// and once the sequence exists it cannot detect it at all. The thing that was WRONG was never the race:
	// it was a constant in this filter. So this is what gets locked, deterministically.
	internal static bool IsLostCreateRace(string? sqlState) =>
		sqlState is UniqueViolationSqlState or DuplicateTableSqlState;

	/// <inheritdoc />
	/// <remarks>
	/// <c>setval</c> is not atomic with a concurrent <c>nextval</c>: a raise that reads the counter while another
	/// session mints, then sets it, writes the older value back and a later mint re-issues a token. So the raise runs
	/// in a transaction that first takes the sequence's own lock (<c>ALTER SEQUENCE</c> holds a lock that blocks
	/// <c>nextval</c> until commit), and reads and sets the counter under it. Every mint, the election's claim
	/// statement included, waits for the raise rather than interleaving with it, whichever session holds the
	/// election's advisory lock. Returns <see langword="false"/> when the resource has never minted or the role
	/// may not alter the sequence.
	/// </remarks>
	[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "The only interpolated token is the hash-derived lowercase-hex sequence name from SequenceName(); the floor is a parameter.")]
	public async ValueTask<bool> AdvanceTokenAsync(string resourceId, long floor, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
		cancellationToken.ThrowIfCancellationRequested();

		var sequenceName = SequenceName(resourceId);
		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		// NO CYCLE restates how the sequence was created; the statement exists for the lock it takes.
		await using var command = new NpgsqlCommand(
			$"ALTER SEQUENCE {sequenceName} NO CYCLE; " +
			$"SELECT setval('{sequenceName}', GREATEST(s.last_value, @floor), s.is_called OR s.last_value < @floor) FROM {sequenceName} s;",
			connection, transaction);
		_ = command.Parameters.AddWithValue("floor", floor);
		try
		{
			_ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (PostgresException ex) when (ex.SqlState is "42P01" or "42501")
		{
			// 42P01: no sequence, so this election has never minted for the resource and there is no counter to
			// raise. 42501: the role does not own the sequence and cannot take its lock; refuse rather than raise
			// unlocked.
			return false;
		}
	}

	/// <inheritdoc />
	public async ValueTask<long?> GetTokenAsync(string resourceId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
		cancellationToken.ThrowIfCancellationRequested();

		var sequenceName = SequenceName(resourceId);

		// pg_sequences.last_value is NULL until the first nextval (and the row is absent if the sequence was
		// never created) -> null = no token ever issued = no active leader (the idiomatic "no value" signal,
		// Decision 2). Parameterized, so no inline identifier here.
		const string sql = @"
SELECT pg_is_in_recovery(), current_setting('transaction_read_only'), current_schema(),
       s.sequencename IS NOT NULL,
       CASE WHEN s.sequencename IS NULL THEN NULL
            ELSE has_sequence_privilege(format('%I.%I', s.schemaname, s.sequencename), 'USAGE, SELECT') END,
       s.last_value
FROM (SELECT 1) AS seed
LEFT JOIN pg_sequences AS s ON s.schemaname = current_schema() AND s.sequencename = @name;";

		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var command = new NpgsqlCommand(sql, connection);
		command.Parameters.AddWithValue("name", sequenceName);
		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetBoolean(0) ||
			!string.Equals(reader.GetString(1), "off", StringComparison.Ordinal) || await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false))
		{
			throw new InvalidOperationException("Fencing marks require the selected writable PostgreSQL authority and visible schema.");
		}
		if (!reader.GetBoolean(3))
		{
			return null;
		}
		if (await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) || !reader.GetBoolean(4))
		{
			throw new InvalidOperationException("Fencing sequence metadata is unreadable. Grant USAGE or SELECT on the selected sequence; mint privileges are not required for observation.");
		}
		return await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(5);
	}

	/// <inheritdoc />
	public async ValueTask<bool> ValidateTokenAsync(string resourceId, long token, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

		// Fail-closed high-water-mark check: with no issued token nothing is valid; otherwise accept only
		// tokens at or above the current sequence value, rejecting a stale leader's lower token.
		var current = await GetTokenAsync(resourceId, cancellationToken).ConfigureAwait(false);
		return current.HasValue && token >= current.Value;
	}

	/// <summary>
	/// Derives a deterministic, injection-proof, valid lowercase Postgres-identifier sequence name for a
	/// resource: <c>fencing_</c> + the lowercase hex SHA-256 of the resource id. Independent of the resource
	/// id's characters and never embeds raw caller input.
	/// </summary>
	/// <param name="resourceId">The protected resource identifier.</param>
	/// <returns>A 72-character lowercase sequence name (within Postgres's 63-byte identifier limit? no — see remarks).</returns>
	/// <remarks>
	/// SHA-256 hex is 64 chars + the 8-char <c>fencing_</c> prefix = 72 chars, which exceeds Postgres's 63-byte
	/// identifier limit; Postgres silently truncates to 63 bytes (NAMEDATALEN-1). Truncation is deterministic
	/// and collision-resistant for our purposes (the first 55 hex chars of a SHA-256 remain effectively unique
	/// per resource), so the same resource always maps to the same (truncated) sequence. Use the truncated form
	/// explicitly to avoid relying on silent truncation.
	/// </remarks>
	private static string SequenceName(string resourceId)
	{
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(resourceId));
		// 55 hex chars + "fencing_" (8) = 63 = Postgres NAMEDATALEN-1, the max identifier length.
		var hex = Convert.ToHexStringLower(hash)[..55];
		return "fencing_" + hex;
	}
}
