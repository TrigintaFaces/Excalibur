// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Oracle.Requests;
using Oracle.ManagedDataAccess.Client;

namespace Excalibur.EventSourcing.Oracle;

public sealed partial class OracleEventStore
{
    /// <inheritdoc />
    public async ValueTask<AppendResult> AppendWithProjectionsAsync(string aggregateId, string aggregateType,
        IReadOnlyList<EventData> events, long expectedVersion,
        Func<ProjectionTransaction, CancellationToken, ValueTask> apply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(apply);
        var append = CaptureAppend(aggregateId, aggregateType, events, expectedVersion, 2);
        var applied = false;
        AppendResult result;
        try
        {
            result = await AppendWithCapturedOutboxAsync(aggregateId, aggregateType, append, expectedVersion,
                async (transaction, token) =>
                {
                    var oracleTransaction = (OracleTransaction)transaction;
                    var connection = oracleTransaction.Connection!;
                    var tenant = KeyedTenantPartition.FromScope(append.Scope).TenantId;
                    var table = OracleTableName.Format(_schema, _table);
                    var history = await OracleTransactionalHistory.LoadAsync(oracleTransaction,
                        table, aggregateId, aggregateType, tenant, token).ConfigureAwait(false);

                    // The initial version probe preceded the lock acquisition. A writer may
                    // have committed while we waited. Absent streams remain protected by the
                    // tenant-qualified version unique key; a losing append rolls back its model.
                    var current = await connection.ResolveAsync(new GetCurrentVersionRequest(
                        aggregateId, aggregateType, transaction, append.Scope, token, _schema, _table)).ConfigureAwait(false);
                    if (current != expectedVersion) { throw new ProjectionHistoryConflict(current); }
                    await apply(new ProjectionTransaction(transaction, history, tenant, table), token).ConfigureAwait(false);
                    applied = true;
                }, cancellationToken).ConfigureAwait(false);
        }
        catch (ProjectionHistoryConflict conflict)
        {
            return AppendResult.CreateConcurrencyConflict(expectedVersion, conflict.Version);
        }

        return result.Success && append.Events.Count != 0 && (!applied || result.Outcome == AppendOutcome.AlreadyCommitted)
            ? AppendResult.CreateUnknown("Events were previously committed, but participation of the current transactional projections is unconfirmed. Reconcile the original operation; do not repeat the business command.")
            : result;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1064:Exceptions should be public", Justification = "Private control signal caught by the owning append method; never crosses the provider boundary.")]
    private sealed class ProjectionHistoryConflict(long version) : Exception
    {
        internal long Version { get; } = version;
    }
}
