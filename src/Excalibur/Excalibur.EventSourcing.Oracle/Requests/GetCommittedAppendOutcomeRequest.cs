// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using Excalibur.Data;
using Excalibur.Dispatch;
using Oracle.ManagedDataAccess.Client;

namespace Excalibur.EventSourcing.Oracle.Requests;

/// <summary>Persisted boundaries of a completely recognized append.</summary>
internal readonly record struct CommittedAppendOutcome(
    int CommittedCount, long? FirstPosition, long? LastPosition, long? LastVersion);

/// <summary>Checks the complete ordered original operation within its tenant-qualified version interval.</summary>
internal sealed class GetCommittedAppendOutcomeRequest : DataRequestBase<IDbConnection, CommittedAppendOutcome>
{
    public GetCommittedAppendOutcomeRequest(string aggregateId, string aggregateType,
        IReadOnlyList<string> eventIds, long expectedVersion, short appendKind, TenantScope scope,
        CancellationToken cancellationToken, string schema = "EXCALIBUR", string table = "EVENTSTOREEVENTS")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentNullException.ThrowIfNull(eventIds);
        ArgumentOutOfRangeException.ThrowIfZero(eventIds.Count);
        var ids = eventIds.ToArray();
        var lastVersion = checked(expectedVersion + ids.Length);
        var tenant = KeyedTenantPartition.FromScope(scope).TenantId;
        var qualifiedTable = OracleTableName.Format(schema, table);
#pragma warning disable CA2100 // Identifiers validated by OracleTableName.Format; all values are bound.
        var sql = $"""
            SELECT EVENTID, AGGREGATEID, AGGREGATETYPE, TENANTID, VERSION, POSITION,
                BATCHFIRSTPOSITION, BATCHEVENTCOUNT, APPENDKIND
            FROM {qualifiedTable}
            WHERE AGGREGATEID = :AggregateId AND AGGREGATETYPE = :AggregateType
              AND COALESCE(TENANTID, :UntenantedSentinel) = :TenantId
              AND VERSION > :ExpectedVersion AND VERSION <= :LastVersion
            ORDER BY VERSION
            """;
#pragma warning restore CA2100
        Command = CreateCommand(sql, cancellationToken: cancellationToken);
        ResolveAsync = async connection =>
        {
            await using var command = ((OracleConnection)connection).CreateCommand();
#pragma warning disable CA2100 // Validated identifier SQL above, bound values below.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.BindByName = true;
            _ = command.Parameters.Add(new OracleParameter("AggregateId", OracleDbType.Varchar2) { Value = aggregateId });
            _ = command.Parameters.Add(new OracleParameter("AggregateType", OracleDbType.Varchar2) { Value = aggregateType });
            _ = command.Parameters.Add(new OracleParameter("TenantId", OracleDbType.Varchar2) { Value = tenant });
            _ = command.Parameters.Add(new OracleParameter("UntenantedSentinel", OracleDbType.Varchar2) { Value = KeyedTenantPartition.Untenanted.TenantId });
            _ = command.Parameters.Add(new OracleParameter("ExpectedVersion", OracleDbType.Int64) { Value = expectedVersion });
            _ = command.Parameters.Add(new OracleParameter("LastVersion", OracleDbType.Int64) { Value = lastVersion });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var count = 0;
            long anchor = 0;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (count >= ids.Length || await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) || await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) || await reader.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false))
                {
                    return default;
                }
                if (count == 0)
                {
                    anchor = reader.GetInt64(6);
                    if (anchor < 1 || anchor > long.MaxValue - (ids.Length - 1)) { return default; }
                }
                if (!string.Equals(reader.GetString(0), ids[count], StringComparison.Ordinal)
                    || !string.Equals(reader.GetString(1), aggregateId, StringComparison.Ordinal)
                    || !string.Equals(reader.GetString(2), aggregateType, StringComparison.Ordinal)
                    || !string.Equals(reader.GetString(3), tenant, StringComparison.Ordinal)
                    || reader.GetInt64(4) != expectedVersion + count + 1
                    || reader.GetInt64(5) != anchor + count || reader.GetInt64(6) != anchor
                    || reader.GetInt32(7) != ids.Length || reader.GetInt16(8) != appendKind)
                {
                    return default;
                }
                count++;
            }
            return count == ids.Length
                ? new CommittedAppendOutcome(count, anchor, anchor + count - 1, lastVersion)
                : default;
        };
    }
}
