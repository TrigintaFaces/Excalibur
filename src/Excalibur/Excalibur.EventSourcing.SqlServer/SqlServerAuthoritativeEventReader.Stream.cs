// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;
using Dapper;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.SqlServer.Requests;
using Microsoft.Data.SqlClient;

namespace Excalibur.EventSourcing.SqlServer;

internal sealed partial class SqlServerAuthoritativeEventReader
{
    public async ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId,
        string aggregateType, CancellationToken cancellationToken) =>
        (await ObserveStreamAsync(tenant, aggregateId, aggregateType, -1, null, cancellationToken).ConfigureAwait(false)).Head;

    public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant,
        string aggregateId, string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        return (await ObserveStreamAsync(tenant, aggregateId, aggregateType, afterVersion, maxCount, cancellationToken)
            .ConfigureAwait(false)).Events;
    }

    private async ValueTask<(long Head, IReadOnlyList<StoredEvent> Events)> ObserveStreamAsync(
        KeyedTenantPartition tenant, string aggregateId, string aggregateType, long afterVersion,
        int? maxCount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        cancellationToken.ThrowIfCancellationRequested();
        if (_authorizedTenant is not null && !_authorizedTenant().Equals(tenant))
        {
            throw new InvalidOperationException("The requested stream is outside the reader's authorized tenant.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var table = _qualifiedTable.Value;
        using var scope = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        var candidate = _ownedConnectionFactory()
            ?? throw new InvalidOperationException("The owned primary connection factory returned null.");
        if (candidate.State != System.Data.ConnectionState.Closed)
        {
            throw new InvalidOperationException("An authoritative stream read requires a fresh closed owned connection.");
        }
        await using var connection = candidate;
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        // Hold the visited row/range locks through complete validation, including when RCSI is enabled.
        // This bounds materialization, not lock duration. Cancellation/timeouts remain observable failures.
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        const string predicate = """
            AggregateId = @AggregateId AND DATALENGTH(AggregateId) = DATALENGTH(@AggregateId)
            AND AggregateType = @AggregateType AND DATALENGTH(AggregateType) = DATALENGTH(@AggregateType)
            AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
            AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
            """;
#pragma warning disable CA2100 // Table is validated by SqlTableName.Format; all caller values are parameters.
        var sql = maxCount.HasValue ? $"""
            SELECT e.EventId, e.AggregateId, e.AggregateType, e.EventType, e.EventData, e.Metadata,
                   e.Version, e.Timestamp, e.ArchivedAt, e.Position AS GlobalPosition, e.TenantId,
                   CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Updateability')) AS Updateability
            FROM (VALUES (1)) AS anchor(value)
            OUTER APPLY (
                SELECT TOP (@MaxCount) EventId, AggregateId, AggregateType, EventType, EventData, Metadata,
                       Version, Timestamp, ArchivedAt, Position, TenantId
                FROM {table} WHERE {predicate} AND Version > @AfterVersion ORDER BY Version
            ) e
            ORDER BY e.Version
            """ : $"""
            SELECT COALESCE(MAX(Version), -1),
                   CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Updateability')) AS Updateability
            FROM {table} WHERE {predicate}
            """;
#pragma warning restore CA2100
        var parameters = new SqlServerParameterSet();
        parameters.Add("AggregateId", aggregateId);
        parameters.Add("AggregateType", aggregateType);
        parameters.Add("TenantId", tenant.TenantId);
        if (maxCount.HasValue)
        {
            parameters.Add("MaxCount", maxCount.Value);
            parameters.Add("AfterVersion", afterVersion);
        }
        using var command = parameters.CreateCommand(connection,
            new CommandDefinition(sql, parameters, transaction, cancellationToken: cancellationToken));
        await using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The authoritative stream query returned no endpoint row.");
        }
        var endpointOrdinal = maxCount.HasValue ? 11 : 1;
        if (await rows.IsDBNullAsync(endpointOrdinal, cancellationToken).ConfigureAwait(false)
            || !string.Equals(rows.GetString(endpointOrdinal), "READ_WRITE", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("An authoritative stream read requires a READ_WRITE primary database.");
        }
        if (!maxCount.HasValue)
        {
            var head = rows.GetInt64(0);
            if (head < -1 || await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The authoritative stream head is invalid.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (head, Array.Empty<StoredEvent>());
        }
        if (await rows.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
        {
            if (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("An absent stream returned additional rows.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (-1, Array.Empty<StoredEvent>());
        }
        var events = new List<StoredEvent>();
        var previous = afterVersion;
        do
        {
            if (events.Count >= maxCount.Value)
            {
                throw new InvalidOperationException("The stream query exceeded its row bound.");
            }
            var item = await LoadEventsRequest.ReadEventAsync(rows, cancellationToken).ConfigureAwait(false);
            if (previous == long.MaxValue || item.Version != previous + 1
                || !string.Equals(item.TenantId, tenant.TenantId, StringComparison.Ordinal)
                || !string.Equals(item.AggregateId, aggregateId, StringComparison.Ordinal)
                || !string.Equals(item.AggregateType, aggregateType, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(item.EventId) || string.IsNullOrWhiteSpace(item.EventType)
                || item.GlobalPosition < 1)
            {
                throw new InvalidOperationException("The stream page has a gap or invalid recorded identity.");
            }
            events.Add(item);
            previous = item.Version;
        }
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false));
        cancellationToken.ThrowIfCancellationRequested();
        return (previous, events);
    }
}
