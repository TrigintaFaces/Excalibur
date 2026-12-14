// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.DataProcessing.Requests;

/// <summary>
/// Represents a data request to select pending data tasks from the data processing system.
/// </summary>
[NoTenantTerm(
	TenantConfinement.NoTenantDimension,
	"The data-processing task queue has no tenant dimension: its table declares no tenant column, and a task is addressed by its own identifier. This is a statement about the schema as it exists, not a judgement that tenant-owned work never flows through it. The enqueue API accepts a record type only (IDataOrchestrationManager.AddDataTaskForRecordTypeAsync), and the drain selects all pending tasks by record type -- no tenant identity can enter the queue through either path.")]
internal sealed class SelectPendingDataTasks : DataRequest<IEnumerable<DataTaskRequest>>
{
	/// <summary>
	/// Initializes a new instance of the <see cref="SelectPendingDataTasks"/> class.
	/// </summary>
	/// <param name="configuration">The data processing configuration.</param>
	/// <param name="sqlTimeOutSeconds">The SQL command timeout in seconds.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	public SelectPendingDataTasks(
		DataProcessingOptions configuration,
		int sqlTimeOutSeconds,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		var sql = $"""
		SELECT DataTaskId, CreatedAt, RecordType, Attempts, MaxAttempts,
		       CompletedCount, FetchCursor, ProcessedCursor, BackfillOperationId, BackfillCutoffUtc, BackfillFromUtc
		           FROM
		           {configuration.QualifiedTableName}
		           WHERE
		           Attempts < MaxAttempts
		           ORDER BY
		           CreatedAt
		""";

		Command = CreateCommand(sql, commandTimeout: sqlTimeOutSeconds, cancellationToken: cancellationToken);
		ResolveAsync = conn => DataTaskCommandExecutor.ReadAsync(conn, Command);
	}
}
