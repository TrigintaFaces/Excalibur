// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using Excalibur.Data;
using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.SqlServer.Requests;

/// <summary>Coordinates of a completely recognized original append, or an empty witness.</summary>
internal readonly record struct CommittedAppendOutcome(
    int CommittedCount, long? FirstPosition, long? LastPosition, long? LastVersion);

/// <summary>Reads original batch ownership, not merely the existence of some requested event IDs.</summary>
/// <remarks>An absent or unavailable witness does not establish rollback after a dispatched commit.</remarks>
internal sealed class GetCommittedAppendOutcomeRequest : DataRequestBase<IDbConnection, CommittedAppendOutcome>
{
    public GetCommittedAppendOutcomeRequest(
        IReadOnlyList<string> eventIds, string aggregateId, string aggregateType, byte appendKind,
        TenantScope scope, CancellationToken cancellationToken,
        string schema = "dbo", string table = "EventStoreEvents")
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var ids = eventIds.ToArray();
        var qualifiedTable = SqlTableName.Format(schema, table);
        var tenant = KeyedTenantPartition.FromScope(scope).TenantId;
        var parameters = new SqlServerParameterSet();
        parameters.Add("@FirstEventId", ids.Length == 0 ? string.Empty : ids[0]);
        parameters.Add("@TenantId", tenant);
        parameters.Add("@AggregateId", aggregateId);
        parameters.Add("@AggregateType", aggregateType);
#pragma warning disable CA2100 // SqlTableName validates identifiers; all values are bound.
        var sql = $"""
            WITH Batch AS (
                SELECT BatchFirstPosition, BatchEventCount FROM {qualifiedTable}
                WHERE EventId = @FirstEventId AND DATALENGTH(EventId) = DATALENGTH(@FirstEventId)
                  AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId))
            SELECT e.EventId, e.Version, e.Position, e.BatchFirstPosition, e.BatchEventCount,
                   e.AppendKind, e.AggregateId, e.AggregateType, e.TenantId
            FROM {qualifiedTable} e INNER JOIN Batch b
              ON e.Position >= b.BatchFirstPosition
             AND e.Position <= b.BatchFirstPosition + CAST(b.BatchEventCount AS BIGINT) - 1
            WHERE e.TenantId = @TenantId AND DATALENGTH(e.TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), e.TenantId) = CONVERT(VARBINARY(128), @TenantId) AND e.AggregateId = @AggregateId AND DATALENGTH(e.AggregateId) = DATALENGTH(@AggregateId) AND e.AggregateType = @AggregateType AND DATALENGTH(e.AggregateType) = DATALENGTH(@AggregateType)
            ORDER BY e.Position;
            """;
#pragma warning restore CA2100
        Command = CreateCommand(sql, parameters, cancellationToken: cancellationToken);
        ResolveAsync = async connection =>
        {
            var empty = new CommittedAppendOutcome(0, null, null, null);
            if (ids.Length == 0)
            {
                return empty;
            }
            using var command = parameters.CreateCommand(connection, Command);
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var count = 0;
            long first = 0;
            long previousVersion = -1;
            long last = 0;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var version = reader.GetInt64(1);
                var position = reader.GetInt64(2);
                var anchor = reader.GetInt64(3);
                if (count >= ids.Length || !string.Equals(ids[count], reader.GetString(0), StringComparison.Ordinal)
                    || reader.GetInt32(4) != ids.Length || reader.GetByte(5) != appendKind
                    || !string.Equals(aggregateId, reader.GetString(6), StringComparison.Ordinal)
                    || !string.Equals(aggregateType, reader.GetString(7), StringComparison.Ordinal)
                    || !string.Equals(tenant, reader.GetString(8), StringComparison.Ordinal)
                    || anchor <= 0 || position < anchor || position - anchor != count
                    || (count > 0 && (anchor != first || previousVersion == long.MaxValue || version != previousVersion + 1)))
                {
                    return empty;
                }
                first = anchor;
                last = position;
                previousVersion = version;
                count++;
            }
            return count == ids.Length
                ? new CommittedAppendOutcome(count, first, last, previousVersion)
                : empty;
        };
    }
}
