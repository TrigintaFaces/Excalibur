// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Dapper;

using Excalibur.Compliance;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.SqlServer;

/// <summary>
/// The export outbox: one intent per (audit event, registered exporter), written with the audit row and
/// drained by <see cref="AuditExportForwarder"/>.
/// </summary>
/// <remarks>
/// Every settlement (renew, complete, fail) is fenced on the claim token the intent was claimed under, so a
/// forwarder whose lease lapsed cannot act on an intent another forwarder now holds.
/// </remarks>
internal sealed partial class SqlServerAuditExportOutbox : IAuditExportOutbox
{
	/// <summary>The table the shipped script <c>002_CreateAuditExportOutbox.sql</c> creates.</summary>
	internal const string DefaultTableName = "AuditExportOutbox";

	private readonly SqlServerAuditOptions _auditOptions;
	private readonly AuditExportOptions _options;

	public SqlServerAuditExportOutbox(
		IOptions<SqlServerAuditOptions> auditOptions,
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

		Table = $"[{_auditOptions.SchemaName}].[{tableName}]";

		// The exporter set is fixed for the life of the process, so the intents an event receives are decided once.
		ExporterNames = AuditExport.ExporterNames(exporters);
	}

	/// <summary>Gets the exporters every stored event is queued for, and the only ones this process delivers to.</summary>
	public IReadOnlyList<string> ExporterNames { get; }

	/// <summary>Gets the fully qualified outbox table name.</summary>
	public string Table { get; }

	/// <summary>
	/// Builds the statement that queues <paramref name="auditEvent"/> for every exporter, to run in the same
	/// transaction as the audit insert, and binds its parameters.
	/// </summary>
	public string BuildEnqueue(AuditEvent auditEvent, DynamicParameters parameters)
	{
		if (ExporterNames.Count == 0)
		{
			return string.Empty;
		}

		parameters.Add("@ExportPayload", AuditExport.Serialize(auditEvent));
		var rows = new List<string>(ExporterNames.Count);
		for (var i = 0; i < ExporterNames.Count; i++)
		{
			parameters.Add($"@Exporter{i}", ExporterNames[i]);
			rows.Add($"(@Exporter{i})");
		}

		return $@"
			INSERT INTO {Table} (EventId, ExporterName, Payload, Attempts, NextAttemptAt)
			SELECT @EventId, v.ExporterName, @ExportPayload, 0, SYSDATETIMEOFFSET()
			FROM (VALUES {string.Join(", ", rows)}) AS v(ExporterName);";
	}

	/// <inheritdoc />
	public async Task EnsureTableExistsAsync(CancellationToken cancellationToken)
	{
		await using var connection = new SqlConnection(_auditOptions.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		_ = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
				"SELECT 1 WHERE OBJECT_ID(@Table, N'U') IS NOT NULL;",
				new { Table },
				cancellationToken: cancellationToken)).ConfigureAwait(false)
			?? throw new InvalidOperationException(
				$"Durable audit export is enabled but the outbox table {Table} does not exist. " +
				"Apply the shipped script 002_CreateAuditExportOutbox.sql before starting the host.");
	}

	/// <summary>
	/// Claims due, undelivered intents for the exporters this process has, each under a lease and a fresh claim
	/// token, counting the claim as an attempt.
	/// </summary>
	/// <remarks>
	/// Counting at claim rather than at failure is what bounds a poison intent: one whose delivery crashes the
	/// process, or whose settlement never lands, still uses up its attempts and is then dead-lettered by the
	/// sweep that runs first. Intents for an exporter this process does not have are left for a process that
	/// has it, so a rolling deploy never dead-letters live work.
	/// </remarks>
	public async Task<IReadOnlyList<ExportIntent>> ClaimAsync(CancellationToken cancellationToken)
	{
		if (ExporterNames.Count == 0)
		{
			return [];
		}

		var parameters = new DynamicParameters();
		parameters.Add("@BatchSize", _options.BatchSize);
		parameters.Add("@MaxAttempts", _options.MaxAttempts);
		parameters.Add("@LeaseMs", AuditExport.LeaseMilliseconds(_options));
		parameters.Add("@ClaimToken", Guid.NewGuid());
		parameters.Add("@Names", ExporterNames);

		// READPAST on the sweep as on the claim: without it the sweep waits on every intent another transaction holds
		// (an in-flight claim, or an audit write still committing its intents) before the claim can run at all.
		// The level is stated, not inherited. SQL Server keeps a connection's isolation level after a transaction ends
		// and through the connection pool, and refuses READPAST under SERIALIZABLE or SNAPSHOT; without this, a host
		// that runs such a transaction anywhere on the same connection string makes this claim throw. Each batch
		// states it, because a level set inside a parameterized batch ends with that batch.
		var sweep = $@"
			SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
			UPDATE {Table} WITH (READPAST, ROWLOCK)
			SET DeadLetteredAt = SYSDATETIMEOFFSET(),
			    LeaseExpiresAt = NULL,
			    ClaimToken = NULL,
			    LastError = COALESCE(LastError, N'Abandoned: every attempt was claimed and none was settled.')
			WHERE DeadLetteredAt IS NULL
			  AND Attempts >= @MaxAttempts
			  AND (LeaseExpiresAt IS NULL OR LeaseExpiresAt <= SYSDATETIMEOFFSET())
			  AND ExporterName IN @Names;";

		var claim = $@"
			SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
			UPDATE TOP (@BatchSize) o
			SET LeaseExpiresAt = DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET()),
			    ClaimToken = @ClaimToken,
			    Attempts = o.Attempts + 1
			OUTPUT inserted.OutboxId, inserted.EventId, inserted.ExporterName, inserted.Payload, inserted.Attempts,
			       inserted.ClaimToken
			FROM {Table} o WITH (READPAST, UPDLOCK, ROWLOCK)
			WHERE o.DeadLetteredAt IS NULL
			  AND o.Attempts < @MaxAttempts
			  AND o.NextAttemptAt <= SYSDATETIMEOFFSET()
			  AND (o.LeaseExpiresAt IS NULL OR o.LeaseExpiresAt <= SYSDATETIMEOFFSET())
			  AND o.ExporterName IN @Names;";

		await using var connection = new SqlConnection(_auditOptions.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(
			sweep, parameters, commandTimeout: _auditOptions.CommandTimeoutSeconds, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		var rows = await connection.QueryAsync<ExportIntent>(new CommandDefinition(
			claim, parameters, commandTimeout: _auditOptions.CommandTimeoutSeconds, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		return [.. rows];
	}

	/// <summary>
	/// Extends the lease of an intent this claim still holds, immediately before delivering it.
	/// </summary>
	/// <returns><see langword="true"/> if the claim still holds the intent; otherwise it must not be delivered.</returns>
	public async Task<bool> RenewAsync(ExportIntent intent, CancellationToken cancellationToken) =>
		await ExecuteAsync(
			$@"UPDATE {Table} SET LeaseExpiresAt = DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET())
			   WHERE OutboxId = @OutboxId AND ClaimToken = @ClaimToken AND LeaseExpiresAt > SYSDATETIMEOFFSET();",
			new { intent.OutboxId, intent.ClaimToken, LeaseMs = AuditExport.LeaseMilliseconds(_options) },
			cancellationToken).ConfigureAwait(false) == 1;

	/// <summary>Removes a delivered intent, if this claim still holds it.</summary>
	/// <returns>The number of intents removed: 1, or 0 if the claim no longer held it.</returns>
	public Task<int> CompleteAsync(ExportIntent intent, CancellationToken cancellationToken) =>
		ExecuteAsync(
			$"DELETE FROM {Table} WHERE OutboxId = @OutboxId AND ClaimToken = @ClaimToken;",
			new { intent.OutboxId, intent.ClaimToken },
			cancellationToken);

	/// <summary>
	/// Records a failed attempt, if this claim still holds the intent: schedules the retry with exponential
	/// backoff, or dead-letters the intent once it has used <see cref="AuditExportOptions.MaxAttempts"/>.
	/// </summary>
	/// <returns>Whether the intent was dead-lettered, or <see langword="null"/> if the claim no longer held it.</returns>
	public async Task<bool?> FailAsync(ExportIntent intent, string error, bool permanent, CancellationToken cancellationToken)
	{
		var deadLetter = permanent || intent.Attempts >= _options.MaxAttempts;
		var delay = AuditExport.RetryDelay(_options, intent.Attempts);

		var affected = await ExecuteAsync(
			$@"UPDATE {Table}
			   SET LastError = @LastError,
			       LeaseExpiresAt = NULL,
			       ClaimToken = NULL,
			       NextAttemptAt = DATEADD(MILLISECOND, @DelayMs, SYSDATETIMEOFFSET()),
			       DeadLetteredAt = CASE WHEN @DeadLetter = 1 THEN SYSDATETIMEOFFSET() ELSE NULL END
			   WHERE OutboxId = @OutboxId AND ClaimToken = @ClaimToken;",
			new
			{
				intent.OutboxId,
				intent.ClaimToken,
				LastError = AuditExport.StoredError(error),
				DelayMs = (int)delay.TotalMilliseconds,
				DeadLetter = deadLetter ? 1 : 0,
			},
			cancellationToken).ConfigureAwait(false);
		return affected == 1 ? deadLetter : null;
	}

	private async Task<int> ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken)
	{
		await using var connection = new SqlConnection(_auditOptions.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ExecuteAsync(new CommandDefinition(
			sql, parameters, commandTimeout: _auditOptions.CommandTimeoutSeconds, cancellationToken: cancellationToken))
			.ConfigureAwait(false);
	}

	[GeneratedRegex(@"^[a-zA-Z0-9_]+$")]
	private static partial Regex SqlIdentifier();
}
