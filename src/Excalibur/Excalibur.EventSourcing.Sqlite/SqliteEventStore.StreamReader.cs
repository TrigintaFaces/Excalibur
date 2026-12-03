// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using Excalibur.Dispatch;
using Microsoft.Data.Sqlite;

namespace Excalibur.EventSourcing.Sqlite;

public sealed partial class SqliteEventStore
{
    object? IServiceProvider.GetService(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceType == typeof(IEventStoreStreamReader))
        {
            // URI flags can disable locking/change detection. Ordinary connection-string memory
            // and shared-cache modes remain supported without interpreting a second option grammar.
            var source = new SqliteConnectionStringBuilder(_connectionString).DataSource;
            return source.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? null : new StreamReader(this);
        }
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    private sealed class StreamReader(SqliteEventStore owner) : IEventStoreStreamReader
    {
        public async ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId,
            string aggregateType, CancellationToken cancellationToken)
        {
            Authorize(tenant, aggregateId, aggregateType, cancellationToken);
            await using var connection = owner.CreateConnection();
            await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
            return await SqliteCommands.ScalarAsync(connection,
                $"SELECT MAX(Version) FROM [{owner._table}] WHERE AggregateId COLLATE BINARY = @Id AND AggregateType COLLATE BINARY = @Type AND TenantId COLLATE BINARY = @Tenant",
                [("Id", aggregateId), ("Type", aggregateType), ("Tenant", tenant.TenantId)],
                cancellationToken: cancellationToken).ConfigureAwait(false) ?? -1;
        }

        public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant,
            string aggregateId, string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
        {
            Authorize(tenant, aggregateId, aggregateType, cancellationToken);
            ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1L);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
            if (afterVersion == long.MaxValue) { return []; }
            await using var connection = owner.CreateConnection();
            await OpenAsync(connection, cancellationToken).ConfigureAwait(false);
            var rows = await SqliteCommands.QueryAsync(connection, static row => new StoredEvent(
                row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                row.IsDBNull(4) ? null : (byte[])row.GetValue(4),
                row.IsDBNull(5) ? null : (byte[])row.GetValue(5), row.GetInt64(6),
                DateTimeOffset.Parse(row.GetString(7), CultureInfo.InvariantCulture))
                { TenantId = row.GetString(8), GlobalPosition = row.GetInt64(9) },
                $"SELECT EventId, AggregateId, AggregateType, EventType, EventData, Metadata, Version, Timestamp, TenantId, GlobalPosition FROM [{owner._table}] WHERE AggregateId COLLATE BINARY = @Id AND AggregateType COLLATE BINARY = @Type AND TenantId COLLATE BINARY = @Tenant AND Version > @After ORDER BY Version LIMIT @Count",
                [("Id", aggregateId), ("Type", aggregateType), ("Tenant", tenant.TenantId), ("After", afterVersion), ("Count", maxCount)],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var expected = afterVersion;
            foreach (var row in rows)
            {
                if (row.Version != ++expected || !string.Equals(row.AggregateId, aggregateId, StringComparison.Ordinal)
                    || !string.Equals(row.AggregateType, aggregateType, StringComparison.Ordinal)
                    || !string.Equals(row.TenantId, tenant.TenantId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The SQLite stream page is not a contiguous prefix of the requested stream.");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return rows;
        }

        private void Authorize(KeyedTenantPartition tenant, string id, string type, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(tenant);
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(type);
            cancellationToken.ThrowIfCancellationRequested();
            if (!tenant.Equals(KeyedTenantPartition.FromScope(owner.CurrentTenantScope)))
            {
                throw new UnauthorizedAccessException("The requested SQLite stream tenant is outside the current scope.");
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private static async Task OpenAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await SqliteCommands.ExecuteAsync(connection, "PRAGMA read_uncommitted=0;",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
