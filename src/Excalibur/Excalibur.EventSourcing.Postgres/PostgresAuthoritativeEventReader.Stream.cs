// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Postgres.Requests;
using Npgsql;
using NpgsqlTypes;

namespace Excalibur.EventSourcing.Postgres;

internal sealed partial class PostgresAuthoritativeEventReader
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // A plain SELECT at ReadCommitted observes one committed statement snapshot. Override any
        // session default and never inherit an ambient transaction's older snapshot.
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        const string predicate = "aggregate_id = @AggregateId AND aggregate_type = @AggregateType AND tenant_id = @TenantId";
#pragma warning disable CA2100 // Table is validated by PgTableName.Format; all caller values are typed parameters.
        var sql = maxCount.HasValue ? $"""
            SELECT e.event_id, e.aggregate_id, e.aggregate_type, e.event_type, e.event_data, e.metadata,
                   e.version, e.timestamp, e.archived_at, e.position, e.tenant_id,
                   pg_catalog.pg_is_in_recovery() AS is_replica
            FROM (VALUES (1)) AS anchor(value)
            LEFT JOIN LATERAL (
                SELECT event_id, aggregate_id, aggregate_type, event_type, event_data, metadata,
                       version, timestamp, archived_at, position, tenant_id
                FROM {table} WHERE {predicate} AND version > @AfterVersion
                ORDER BY version LIMIT @MaxCount
            ) e ON TRUE
            ORDER BY e.version
            """ : $"""
            SELECT COALESCE(MAX(version), -1), pg_catalog.pg_is_in_recovery() AS is_replica
            FROM {table} WHERE {predicate}
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("AggregateId", NpgsqlDbType.Text, aggregateId);
        command.Parameters.AddWithValue("AggregateType", NpgsqlDbType.Text, aggregateType);
        command.Parameters.AddWithValue("TenantId", NpgsqlDbType.Text, tenant.TenantId);
        if (maxCount.HasValue)
        {
            command.Parameters.AddWithValue("MaxCount", NpgsqlDbType.Integer, maxCount.Value);
            command.Parameters.AddWithValue("AfterVersion", NpgsqlDbType.Bigint, afterVersion);
        }
        await using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The authoritative stream query returned no endpoint row.");
        }
        var endpointOrdinal = maxCount.HasValue ? 11 : 1;
        if (await rows.IsDBNullAsync(endpointOrdinal, cancellationToken).ConfigureAwait(false)
            || rows.GetBoolean(endpointOrdinal))
        {
            throw new InvalidOperationException("An authoritative stream read cannot use a recovering replica.");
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
