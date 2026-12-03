// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Workflows.SqlServer;

/// <summary>
/// Verifies at startup that the signal-inbox table carries a UNIQUE constraint over
/// (TenantId, TenantIdLength, InstanceId, SignalId), and refuses to start when it does not.
/// </summary>
/// <remarks>
/// <para>
/// The uniqueness constraint is the entire idempotency mechanism for signal delivery: the inbox
/// relies on the database rejecting a second row for the same (instance, signal) pair, and treats
/// that rejection as "already delivered". If the table exists without the constraint, nothing
/// fails and nothing logs — duplicate signals are simply accepted and applied more than once. The
/// loss is silent, it is only observable as wrong workflow state much later, and by then the
/// duplicate rows are indistinguishable from legitimate ones.
/// </para>
/// <para>
/// The shipped creation script declares the constraint, so a deployment that ran it is already
/// correct and this check is a no-op. It exists for the deployment that did not: a table created
/// by hand, restored from a backup predating the constraint, or migrated by tooling that dropped
/// it. Those are the cases where the guarantee is absent precisely because nobody noticed.
/// </para>
/// <para>
/// This runs as a startup check rather than an options validation because it asks a question about
/// the database, not about configuration — options validation is expected to be pure, and doing
/// I/O there would make a misconfigured connection string surface as a validation fault.
/// </para>
/// </remarks>
internal sealed partial class SqlServerWorkflowSignalInboxSchemaGuard : IHostedService
{
	private readonly SqlServerWorkflowSignalInboxOptions _options;
	private readonly ILogger<SqlServerWorkflowSignalInboxSchemaGuard> _logger;

	public SqlServerWorkflowSignalInboxSchemaGuard(
		IOptions<SqlServerWorkflowSignalInboxOptions> options,
		ILogger<SqlServerWorkflowSignalInboxSchemaGuard> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_logger = logger;
	}

	/// <inheritdoc />
	public async Task StartAsync(CancellationToken cancellationToken)
	{
        await using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await VerifyAsync(connection, _options.QualifiedTableName, _options.CommandTimeoutSeconds, cancellationToken)
            .ConfigureAwait(false);
        LogConstraintVerified(_options.QualifiedTableName);
    }

    // Shared by startup and each operation on its actual connection. The public connection factory may
    // change databases, so a process-wide successful check cannot attest subsequent destinations.
    internal static async Task VerifyAsync(
        SqlConnection connection, string qualifiedTable, int commandTimeout, CancellationToken cancellationToken)
    {
        const string ConstraintQuery = """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM sys.columns c
                WHERE c.object_id = OBJECT_ID(@QualifiedTable)
                  AND c.name COLLATE Latin1_General_BIN2 = N'TenantId'
                  AND c.system_type_id = 231 AND c.max_length = 128 AND c.is_nullable = 0
                  AND c.collation_name = N'Latin1_General_BIN2'
            ) AND EXISTS (
                SELECT 1 FROM sys.computed_columns c
                WHERE c.object_id = OBJECT_ID(@QualifiedTable)
                  AND c.name COLLATE Latin1_General_BIN2 = N'TenantIdLength'
                  AND c.system_type_id = 56 AND c.is_persisted = 1
                  AND c.definition COLLATE Latin1_General_BIN2 IN
                      (N'(datalength([TenantId]))', N'datalength([TenantId])')
            ) AND EXISTS (
                SELECT 1 FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(@QualifiedTable) AND i.is_unique = 1
                  AND i.is_disabled = 0 AND i.has_filter = 0 AND i.ignore_dup_key = 0
                  AND i.is_hypothetical = 0 AND ic.key_ordinal > 0
                GROUP BY i.index_id
                HAVING COUNT(*) = 4 AND SUM(CASE WHEN c.name COLLATE Latin1_General_BIN2 IN
                    (N'TenantId', N'TenantIdLength', N'InstanceId', N'SignalId') THEN 1 ELSE 0 END) = 4
            ) THEN 1 ELSE 0 END;
            """;

        var matching = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            ConstraintQuery, new { QualifiedTable = qualifiedTable },
            commandTimeout: commandTimeout, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (matching != 1)
        {
            throw new InvalidOperationException(
                $"The workflow signal inbox table '{qualifiedTable}' requires the shipped exact tenant schema: "
                + "TenantId NVARCHAR(64) BIN2 NOT NULL, persisted DATALENGTH(TenantId), and an enabled, "
                + "unfiltered UNIQUE (TenantId, TenantIdLength, InstanceId, SignalId) key without IGNORE_DUP_KEY. "
                + "Provision Scripts/001_CreateWorkflowSignalInboxSchema.sql before admitting or reading signals. "
                + "The creation script does not upgrade an existing table.");
        }
    }

	/// <inheritdoc />
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	// No explicit EventId: the Workflows packages have no allocated range in the event-id strategy, and
	// picking an arbitrary number risks colliding with a range reserved for another subsystem.
	[LoggerMessage(
		Level = LogLevel.Debug,
		Message = "Workflow signal inbox table {QualifiedTable} carries the required UNIQUE (TenantId, TenantIdLength, InstanceId, SignalId) constraint.")]
	private partial void LogConstraintVerified(string qualifiedTable);
}
