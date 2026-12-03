// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Dapper;

using Excalibur.Compliance;

using Microsoft.Extensions.Options;

using Npgsql;

namespace Excalibur.AuditLogging.Postgres;

/// <summary>
/// The Postgres export outbox: one intent per (audit event, registered exporter), written in the audit row's
/// transaction and drained by the shared forwarder.
/// </summary>
/// <remarks>
/// The same claim protocol as the SQL Server outbox, in Postgres's own terms: <c>FOR UPDATE SKIP LOCKED</c> in
/// place of <c>READPAST, UPDLOCK</c>, and every settlement fenced on the claim token.
/// </remarks>
internal sealed partial class PostgresAuditExportOutbox : IAuditExportOutbox
{
	/// <summary>The table the shipped script <c>002_CreateAuditExportOutbox.sql</c> creates.</summary>
	internal const string DefaultTableName = "audit_export_outbox";

	private readonly PostgresAuditOptions _auditOptions;
	private readonly AuditExportOptions _options;

	public PostgresAuditExportOutbox(
		IOptions<PostgresAuditOptions> auditOptions,
		IOptions<AuditExportOptions> options,
		IEnumerable<IAuditLogExporter> exporters)
	{
		_auditOptions = auditOptions.Value;
		_options = options.Value;
		var tableName = _options.TableName ?? DefaultTableName;
		if (!SqlIdentifier().IsMatch(tableName))
		{
			throw new ArgumentException(
				$"{nameof(AuditExportOptions.TableName)} contains invalid characters.", nameof(options));
		}

		Table = $"\"{_auditOptions.SchemaName}\".\"{tableName}\"";

		// The exporter set is fixed for the life of the process, so the intents an event receives are decided once.
		ExporterNames = AuditExport.ExporterNames(exporters);
	}

	/// <inheritdoc />
	public IReadOnlyList<string> ExporterNames { get; }

	/// <summary>Gets the fully qualified outbox table name.</summary>
	public string Table { get; }

	/// <summary>
	/// Builds the statement that queues <paramref name="auditEvent"/> for every exporter, to run in the same
	/// transaction as the audit insert, and binds its parameters.
	/// </summary>
	public string BuildEnqueue(AuditEvent auditEvent, DynamicParameters parameters, string? onlyWhen = null)
	{
		if (ExporterNames.Count == 0)
		{
			return string.Empty;
		}

		parameters.Add("ExportPayload", AuditExport.Serialize(auditEvent));
		parameters.Add("ExportNames", ExporterNames.ToArray());
		return $@"
			INSERT INTO {Table} (event_id, exporter_name, payload, attempts, next_attempt_at)
			SELECT @EventId, n, @ExportPayload, 0, clock_timestamp()
			FROM unnest(@ExportNames) AS n{(onlyWhen is null ? string.Empty : " WHERE " + onlyWhen)};";
	}

	/// <inheritdoc />
	public async Task EnsureTableExistsAsync(CancellationToken cancellationToken)
	{
		await using var connection = new NpgsqlConnection(_auditOptions.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var exists = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
			"SELECT to_regclass(@Table) IS NOT NULL;", new { Table }, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		if (!exists)
		{
			throw new InvalidOperationException(
				$"Durable audit export is enabled but the outbox table {Table} does not exist. " +
				"Apply the shipped script 002_CreateAuditExportOutbox.sql before starting the host.");
		}
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<ExportIntent>> ClaimAsync(CancellationToken cancellationToken)
	{
		if (ExporterNames.Count == 0)
		{
			return [];
		}

		var parameters = new
		{
			_options.BatchSize,
			_options.MaxAttempts,
			LeaseMs = AuditExport.LeaseMilliseconds(_options),
			ClaimToken = Guid.NewGuid(),
			Names = ExporterNames.ToArray(),
		};

		var sweep = $@"
			UPDATE {Table}
			SET dead_lettered_at = clock_timestamp(),
			    lease_expires_at = NULL,
			    claim_token = NULL,
			    last_error = COALESCE(last_error, 'Abandoned: every attempt was claimed and none was settled.')
			WHERE dead_lettered_at IS NULL
			  AND attempts >= @MaxAttempts
			  AND (lease_expires_at IS NULL OR lease_expires_at <= clock_timestamp())
			  AND exporter_name = ANY(@Names);";

		// The candidate set is a CTE rather than an IN subquery: a subquery with LIMIT on the inner side of a join can
		// be rescanned per outer row, admitting rows past the batch bound; the CTE (never inlined, since it calls a volatile function)
		// runs once. Rows another claimant holds are skipped, and each locked row's due and lease predicates are
		// rechecked against its newest committed version before it is taken.
		var claim = $@"
			WITH candidates AS (
				SELECT d.outbox_id FROM {Table} d
				WHERE d.dead_lettered_at IS NULL
				  AND d.attempts < @MaxAttempts
				  AND d.next_attempt_at <= clock_timestamp()
				  AND (d.lease_expires_at IS NULL OR d.lease_expires_at <= clock_timestamp())
				  AND d.exporter_name = ANY(@Names)
				LIMIT @BatchSize
				FOR UPDATE SKIP LOCKED)
			UPDATE {Table} o
			SET lease_expires_at = clock_timestamp() + @LeaseMs * interval '1 millisecond',
			    claim_token = @ClaimToken,
			    attempts = o.attempts + 1
			FROM candidates c
			WHERE o.outbox_id = c.outbox_id
			RETURNING o.outbox_id AS OutboxId, o.event_id AS EventId, o.exporter_name AS ExporterName,
			          o.payload AS Payload, o.attempts AS Attempts, o.claim_token AS ClaimToken;";

		await using var connection = new NpgsqlConnection(_auditOptions.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(
			sweep, parameters, commandTimeout: _auditOptions.CommandTimeoutSeconds, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		var rows = await connection.QueryAsync<ExportIntent>(new CommandDefinition(
			claim, parameters, commandTimeout: _auditOptions.CommandTimeoutSeconds, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		return [.. rows];
	}

	/// <inheritdoc />
	public async Task<bool> RenewAsync(ExportIntent intent, CancellationToken cancellationToken) =>
		await ExecuteAsync(
			$@"UPDATE {Table} SET lease_expires_at = clock_timestamp() + @LeaseMs * interval '1 millisecond'
			   WHERE outbox_id = @OutboxId AND claim_token = @ClaimToken AND lease_expires_at > clock_timestamp();",
			new { intent.OutboxId, intent.ClaimToken, LeaseMs = AuditExport.LeaseMilliseconds(_options) },
			cancellationToken).ConfigureAwait(false) == 1;

	/// <inheritdoc />
	public Task<int> CompleteAsync(ExportIntent intent, CancellationToken cancellationToken) =>
		ExecuteAsync(
			$"DELETE FROM {Table} WHERE outbox_id = @OutboxId AND claim_token = @ClaimToken;",
			new { intent.OutboxId, intent.ClaimToken },
			cancellationToken);

	/// <inheritdoc />
	public async Task<bool?> FailAsync(ExportIntent intent, string error, bool permanent, CancellationToken cancellationToken)
	{
		var deadLetter = permanent || intent.Attempts >= _options.MaxAttempts;
		var delay = AuditExport.RetryDelay(_options, intent.Attempts);

		var affected = await ExecuteAsync(
			$@"UPDATE {Table}
			   SET last_error = @LastError,
			       lease_expires_at = NULL,
			       claim_token = NULL,
			       next_attempt_at = clock_timestamp() + @DelayMs * interval '1 millisecond',
			       dead_lettered_at = CASE WHEN @DeadLetter THEN clock_timestamp() ELSE NULL END
			   WHERE outbox_id = @OutboxId AND claim_token = @ClaimToken;",
			new
			{
				intent.OutboxId,
				intent.ClaimToken,
				LastError = AuditExport.StoredError(error),
				DelayMs = (int)delay.TotalMilliseconds,
				DeadLetter = deadLetter,
			},
			cancellationToken).ConfigureAwait(false);
		return affected == 1 ? deadLetter : null;
	}

	private async Task<int> ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken)
	{
		await using var connection = new NpgsqlConnection(_auditOptions.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ExecuteAsync(new CommandDefinition(
			sql, parameters, commandTimeout: _auditOptions.CommandTimeoutSeconds, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
	}

	[GeneratedRegex(@"^[a-zA-Z0-9_]+$")]
	private static partial Regex SqlIdentifier();
}
