// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Storage.Durable;

using Npgsql;

using NpgsqlTypes;

namespace Excalibur.Saga.Postgres;

/// <summary>
/// Durable <see cref="ISagaTimeoutStore"/> for PostgreSQL: one row per saga scope, every write conditional on
/// the row version it read, leases judged by the server's <c>now()</c>.
/// </summary>
/// <remarks>
/// Claiming selects candidate rows with <c>FOR UPDATE SKIP LOCKED</c> inside one transaction, so concurrent
/// processors partition the due set between them instead of queueing on each other's rows. Every other
/// operation reads one row and writes it back with <c>WHERE version = @read</c>, retrying on a lost race.
/// The schema is created by the shipped <c>03-SagaTimeoutStore.sql</c>; the store never issues DDL.
/// </remarks>
internal sealed class PostgresSagaTimeoutStore : DurableSagaTimeoutStore
{
	private readonly Func<NpgsqlConnection> _connectionFactory;
	private readonly PostgresSagaOptions _options;
	private readonly string _table;

	public PostgresSagaTimeoutStore(Func<NpgsqlConnection> connectionFactory, PostgresSagaOptions options, ITenantContext tenantContext)
		: base(tenantContext, Target(options), TimeSpan.FromSeconds(options?.TimeoutLeaseSeconds ?? 0))
	{
		_connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
		_options = options!;
		_table = $"\"{options!.Schema}\".\"{options.TimeoutTableName}\"";
		SagaSqlValidator.ThrowIfInvalidQualifiedName(_table);
	}

	private static string Target(PostgresSagaOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);
		options.Validate();
		return "postgres:" + options.Schema + "." + options.TimeoutTableName;
	}

	/// <inheritdoc />
	public override async Task<IReadOnlyList<ClaimedSagaTimeout>> ClaimDueTimeoutsAsync(DateTimeOffset asOf, int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

		await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

		var claimed = new List<ClaimedSagaTimeout>(batchSize);
		var tried = new HashSet<(string, string)>();
		bool faulted;
		do
		{
			// A row may match on a lease that ran out for a timeout not yet due at asOf; the engine claims nothing
			// from it. Rows another processor is claiming are skipped, not waited on. A scope that failed is
			// skipped for one lease, and the nomination is widened by that many so it cannot fill the batch.
			faulted = false;
			var candidates = new List<(string Tenant, string Saga, long Version, string Json, DateTimeOffset Now)>();
			await using (var select = Command(connection, $"""
				SELECT tenant_id, saga_key, version, document::text, now()
				FROM {_table}
				WHERE claimable_due <= @asOf OR lease_expiry <= now()
				ORDER BY LEAST(claimable_due, lease_expiry)
				LIMIT @limit
				FOR UPDATE SKIP LOCKED
				""", transaction))
			{
				select.Parameters.AddWithValue("asOf", asOf);
				select.Parameters.AddWithValue("limit", batchSize - claimed.Count + tried.Count + BackingOffCount());
				await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
				while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				{
					candidates.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
						await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken).ConfigureAwait(false)));
				}
			}

			foreach (var candidate in candidates)
			{
				if (claimed.Count >= batchSize) { break; }
				var scopeKey = (candidate.Tenant, candidate.Saga);
				if (!tried.Add(scopeKey) || IsBackingOff(scopeKey)) { continue; }

				// The document is read and claimed on this host, so a document that cannot be read or claimed is
				// skipped without touching the transaction. A database error on the UPDATE still fails the poll.
				SagaTimeoutScopeDocument document;
				List<ClaimedSagaTimeout> taken;
				try
				{
					document = SagaTimeoutScopeJsonContext.Deserialize(candidate.Json);
					taken = Engine.Claim(document, asOf, candidate.Now, batchSize - claimed.Count);
				}
				catch (Exception error) when (!cancellationToken.IsCancellationRequested)
				{
					ReportScopeFault(scopeKey, error);
					faulted = true;
					continue;
				}

				if (taken.Count == 0) { continue; }
				if (!await UpdateAsync(connection, transaction, document, candidate.Version, cancellationToken).ConfigureAwait(false))
				{
					throw new InvalidOperationException("A saga timeout scope locked for claiming changed underneath its lock.");
				}
				claimed.AddRange(taken);
			}
		}
		while (faulted && claimed.Count < batchSize);

		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return claimed;
	}

	/// <inheritdoc />
	protected override async Task<ScopeRead> ReadScopeAsync(string tenantId, string sagaKey, CancellationToken cancellationToken)
	{
		await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var command = Command(connection, $"""
			SELECT now(), s.version, s.document::text
			FROM (SELECT 1) AS one
			LEFT JOIN {_table} AS s ON s.tenant_id = @tenant AND s.saga_key = @saga
			""");
		command.Parameters.AddWithValue("tenant", tenantId);
		command.Parameters.AddWithValue("saga", sagaKey);
		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		_ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
		var now = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
		return await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
			? new ScopeRead(null, null, now)
			: new ScopeRead(SagaTimeoutScopeJsonContext.Deserialize(reader.GetString(2)), reader.GetInt64(1), now);
	}

	/// <inheritdoc />
	protected override async Task<bool> TryWriteScopeAsync(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index,
		object? expectedVersion, CancellationToken cancellationToken)
	{
		await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
		if (expectedVersion is long version)
		{
			return await UpdateAsync(connection, null, document, version, cancellationToken).ConfigureAwait(false);
		}

		await using var insert = Command(connection, $"""
			INSERT INTO {_table} (tenant_id, saga_key, version, min_due, claimable_due, lease_expiry, held_count, document)
			VALUES (@tenant, @saga, 1, @minDue, @claimableDue, @leaseExpiry, @held, @document)
			ON CONFLICT (tenant_id, saga_key) DO NOTHING
			""");
		Bind(insert, document, index);
		return await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<(string TenantId, string SagaKey)>> FindClaimableAsync(DateTimeOffset asOf, int limit,
		CancellationToken cancellationToken)
	{
		// Unused: claiming is overridden above with a locking transaction. Kept correct for completeness.
		await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var command = Command(connection,
			$"SELECT tenant_id, saga_key FROM {_table} WHERE claimable_due <= @asOf OR lease_expiry <= now() ORDER BY LEAST(claimable_due, lease_expiry) LIMIT @limit");
		command.Parameters.AddWithValue("asOf", asOf);
		command.Parameters.AddWithValue("limit", limit);
		var keys = new List<(string, string)>();
		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { keys.Add((reader.GetString(0), reader.GetString(1))); }
		return keys;
	}

	/// <inheritdoc />
	protected override Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindDueAsync(DateTimeOffset asOf, CancellationToken cancellationToken) =>
		ReadDocumentsAsync($"SELECT document::text FROM {_table} WHERE min_due <= @asOf", command => command.Parameters.AddWithValue("asOf", asOf),
			cancellationToken);

	/// <inheritdoc />
	protected override Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindHeldAsync(string tenantId, string? sagaKey, CancellationToken cancellationToken) =>
		ReadDocumentsAsync(
			$"SELECT document::text FROM {_table} WHERE tenant_id = @tenant AND held_count > 0 AND (@saga::text IS NULL OR saga_key = @saga)",
			command =>
			{
				command.Parameters.AddWithValue("tenant", tenantId);
				command.Parameters.Add(new NpgsqlParameter("saga", NpgsqlDbType.Text) { Value = (object?)sagaKey ?? DBNull.Value });
			},
			cancellationToken);

	/// <inheritdoc />
	protected override async ValueTask ValidateStorageAsync(CancellationToken cancellationToken)
	{
		await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var command = Command(connection, """
			SELECT count(*) FROM information_schema.columns
			WHERE table_schema = @schema AND table_name = @table
			  AND column_name IN ('tenant_id','saga_key','version','min_due','claimable_due','lease_expiry','held_count','document')
			""");
		command.Parameters.AddWithValue("schema", _options.Schema);
		command.Parameters.AddWithValue("table", _options.TimeoutTableName);
		var columns = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
			System.Globalization.CultureInfo.InvariantCulture);
		if (columns != 8)
		{
			throw new InvalidOperationException(
				$"The saga timeout table {_table} is missing or incomplete. Apply the shipped script 03-SagaTimeoutStore.sql " +
				"(adjusting its identifiers to PostgresSagaOptions.Schema and TimeoutTableName) before starting timeout delivery.");
		}
	}

	private async Task<bool> UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, SagaTimeoutScopeDocument document,
		long version, CancellationToken cancellationToken)
	{
		await using var update = Command(connection, $"""
			UPDATE {_table}
			SET version = version + 1, min_due = @minDue, claimable_due = @claimableDue, lease_expiry = @leaseExpiry,
			    held_count = @held, document = @document
			WHERE tenant_id = @tenant AND saga_key = @saga AND version = @version
			""", transaction);
		Bind(update, document, SagaTimeoutScopeIndex.Of(document));
		update.Parameters.AddWithValue("version", version);
		return await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
	}

	private static void Bind(NpgsqlCommand command, SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index)
	{
		command.Parameters.AddWithValue("tenant", document.TenantId);
		command.Parameters.AddWithValue("saga", document.SagaKey);
		command.Parameters.Add(Instant("minDue", index.MinDue));
		command.Parameters.Add(Instant("claimableDue", index.ClaimableDue));
		command.Parameters.Add(Instant("leaseExpiry", index.LeaseExpiry));
		command.Parameters.AddWithValue("held", index.HeldCount);
		command.Parameters.Add(new NpgsqlParameter("document", NpgsqlDbType.Jsonb) { Value = SagaTimeoutScopeJsonContext.SerializeToString(document) });
	}

	private static NpgsqlParameter Instant(string name, DateTimeOffset? value) =>
		new(name, NpgsqlDbType.TimestampTz) { Value = value is { } v ? v.ToUniversalTime() : DBNull.Value };

	private async Task<IReadOnlyList<SagaTimeoutScopeDocument>> ReadDocumentsAsync(string sql, Action<NpgsqlCommand> bind,
		CancellationToken cancellationToken)
	{
		await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var command = Command(connection, sql);
		bind(command);
		var documents = new List<SagaTimeoutScopeDocument>();
		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			documents.Add(SagaTimeoutScopeJsonContext.Deserialize(reader.GetString(0)));
		}
		return documents;
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "The only interpolated text is the schema-qualified table name, validated against a strict identifier pattern in the constructor; every value is a bound parameter.")]
	private NpgsqlCommand Command(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null) =>
		new(sql, connection, transaction) { CommandTimeout = _options.CommandTimeoutSeconds };

	private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
	{
		var connection = _connectionFactory();
		try
		{
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
			return connection;
		}
		catch
		{
			await connection.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}
}
