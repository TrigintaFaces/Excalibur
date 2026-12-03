// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Data;
using Dapper;
using Excalibur.Data;
using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.Postgres.Requests;

internal readonly record struct CommittedAppendOutcome(
    int CommittedCount, long? FirstPosition, long? LastPosition, long? LastVersion);

/// <summary>
/// Recognizes only a complete original ordered operation in its tenant-qualified stream.
/// Missing legacy witnesses, subsets and combinations of independent commits are not evidence.
/// </summary>
internal sealed class GetCommittedAppendOutcomeRequest : DataRequestBase<IDbConnection, CommittedAppendOutcome>
{
    public GetCommittedAppendOutcomeRequest(IReadOnlyCollection<string> eventIds, TenantScope scope,
        CancellationToken cancellationToken, string schema = "public", string table = "events",
        string? aggregateId = null, string? aggregateType = null, long expectedVersion = -1, int appendKind = 0)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var qualifiedTable = PgTableName.Format(schema, table);
        var partition = KeyedTenantPartition.FromScope(scope);
        var lastVersion = checked(expectedVersion + eventIds.Count);
#pragma warning disable CA2100 // Identifiers validated by PgTableName.Format; values are parameters.
        var sql = $"""
            SELECT CASE WHEN COUNT(*) = @Count
                AND array_agg(event_id::text ORDER BY version) = @EventIds
                AND MIN(version) = @ExpectedVersion + 1 AND MAX(version) = @LastVersion
                AND MIN(batch_first_position) = MAX(batch_first_position)
                AND MIN(position) = MIN(batch_first_position)
                AND MAX(position) = MIN(batch_first_position) + @Count - 1
                AND BOOL_AND(COALESCE(batch_event_count = @Count AND append_kind = @AppendKind
                    AND batch_first_position > 0 AND position = batch_first_position + version - @ExpectedVersion - 1, FALSE))
                THEN COUNT(*)::integer ELSE 0 END AS "CommittedCount",
                MIN(position) AS "FirstPosition", MAX(position) AS "LastPosition", MAX(version) AS "LastVersion"
            FROM {qualifiedTable}
            WHERE aggregate_id = @AggregateId AND aggregate_type = @AggregateType
                AND COALESCE(tenant_id, @UntenantedSentinel) = @TenantId
                AND version > @ExpectedVersion AND version <= @LastVersion
            """;
#pragma warning restore CA2100
        var parameters = new DynamicParameters();
        parameters.Add("@EventIds", eventIds as string[] ?? [.. eventIds]);
        parameters.Add("@Count", eventIds.Count);
        parameters.Add("@ExpectedVersion", expectedVersion);
        parameters.Add("@LastVersion", lastVersion);
        parameters.Add("@AppendKind", appendKind);
        parameters.Add("@AggregateId", aggregateId);
        parameters.Add("@AggregateType", aggregateType);
        parameters.Add("@TenantId", partition.TenantId);
        parameters.Add("@UntenantedSentinel", KeyedTenantPartition.Untenanted.TenantId);
        Command = CreateCommand(sql, parameters, cancellationToken: cancellationToken);
        ResolveAsync = async connection => await connection.QuerySingleAsync<CommittedAppendOutcome>(Command).ConfigureAwait(false);
    }
}
