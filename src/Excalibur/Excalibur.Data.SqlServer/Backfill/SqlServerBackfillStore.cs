// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Globalization;
using System.Transactions;
using Microsoft.Data.SqlClient;

namespace Excalibur.Data.SqlServer;

/// <summary>Prepared SQL Server coverage checks and committed missing-only writes.</summary>
/// <typeparam name="TRecord">The consumer's record type.</typeparam>
/// <remarks>
/// Owns fresh closed connections and rejects ambient transactions. The destination schema must remain
/// stable after preparation, and the factory must keep targeting that validated database. Any retained row, including a tombstone, covers its complete key under
/// SQL Server's collation and padding rules. Consumers remain responsible for ordered CDC application
/// and retries of uncertain outcomes. This helper does not perform general upserts.
/// </remarks>
public sealed partial class SqlServerBackfillStore<TRecord>
{
    private readonly Func<SqlConnection> _connectionFactory;
    private readonly SqlServerBackfillOptions<TRecord> _options;
    private readonly string _table;
    private readonly string _keyPredicate;
    private readonly string _insertSql;
    private readonly string _deleteSql;
    private readonly HashSet<string> _nullableColumns = new(StringComparer.OrdinalIgnoreCase);

    private SqlServerBackfillStore(Func<SqlConnection> connectionFactory, SqlServerBackfillOptions<TRecord> options)
    {
        _connectionFactory = connectionFactory;
        _options = options;
        _table = $"[{options.SchemaName}].[{options.TableName}]";
        _keyPredicate = string.Join(" AND ", options.KeyColumns.Select((column, index) => $"[{column.Name}]=@k{index.ToString(CultureInfo.InvariantCulture)}"));
        var keyNames = string.Join(',', options.KeyColumns.Select(static column => $"[{column.Name}]"));
        var keyValues = string.Join(',', options.KeyColumns.Select((_, index) => $"@k{index.ToString(CultureInfo.InvariantCulture)}"));
        var allNames = string.Join(',', options.KeyColumns.Concat(options.ValueColumns).Select(static column => $"[{column.Name}]"));
        var allValues = string.Join(',', options.KeyColumns.Select((_, index) => $"@k{index.ToString(CultureInfo.InvariantCulture)}")
            .Concat(options.ValueColumns.Select((_, index) => $"@v{index.ToString(CultureInfo.InvariantCulture)}")));
        _insertSql = $"""
            IF EXISTS (SELECT 1 FROM {_table} WITH (UPDLOCK,HOLDLOCK) WHERE {_keyPredicate})
                SELECT CAST(0 AS bit);
            ELSE
            BEGIN
                INSERT INTO {_table} ({allNames},[{options.TombstoneColumnName}]) VALUES ({allValues},0);
                SELECT CAST(1 AS bit);
            END;
            """;
        _deleteSql = $"""
            IF EXISTS (SELECT 1 FROM {_table} WITH (UPDLOCK,HOLDLOCK) WHERE {_keyPredicate})
                UPDATE {_table} SET [{options.TombstoneColumnName}]=1 WHERE {_keyPredicate};
            ELSE
                INSERT INTO {_table} ({keyNames},[{options.TombstoneColumnName}]) VALUES ({keyValues},1);
            IF NOT EXISTS (SELECT 1 FROM {_table} WITH (UPDLOCK,HOLDLOCK)
                WHERE {_keyPredicate} AND [{options.TombstoneColumnName}]=1)
                THROW 51003, 'The destination did not retain visible deletion coverage for the key.', 1;
            SELECT CAST(1 AS bit);
            """;
    }

    /// <summary>Validates the actual destination schema and prepares an immutable helper.</summary>
    /// <param name="connectionFactory">Creates a new closed connection whose ownership transfers to the helper.</param>
    /// <param name="options">The explicit destination mapping.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The prepared helper.</returns>
    /// <exception cref="InvalidOperationException">The schema, ambient transaction, or connection ownership is incompatible.</exception>
    public static async Task<SqlServerBackfillStore<TRecord>> CreateAsync(Func<SqlConnection> connectionFactory,
        SqlServerBackfillOptions<TRecord> options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(options);
        RejectAmbient();
        var store = new SqlServerBackfillStore<TRecord>(connectionFactory, options);
        await store.WithConnectionAsync(async connection =>
        {
            await store.ValidateSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return store;
    }

    /// <summary>Checks whether a live row or retained tombstone covers the record's logical key.</summary>
    /// <param name="record">The record containing the complete logical key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the destination covers the key.</returns>
    public Task<bool> ExistsAsync(TRecord record, CancellationToken cancellationToken)
    {
        RejectAmbient();
        cancellationToken.ThrowIfCancellationRequested();
        var keys = Snapshot(record, _options.KeyColumns, key: true);
        return WithConnectionAsync(async connection =>
        {
            await using var command = Command(connection, $"SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM {_table} WITH (READCOMMITTEDLOCK) WHERE {_keyPredicate}) THEN 1 ELSE 0 END AS bit);");
            Bind(command, _options.KeyColumns, keys, "k");
            return ReadOutcome(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }, cancellationToken);
    }

    /// <summary>Checks all input positions, preserving duplicates and SQL Server key equality.</summary>
    /// <param name="records">Records whose key selectors are snapshotted before SQL execution.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Exactly one result for each input position in the original order.</returns>
    public Task<IReadOnlyList<bool>> ExistsBatchAsync(IReadOnlyList<TRecord> records, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(records);
        RejectAmbient();
        cancellationToken.ThrowIfCancellationRequested();
        if (records.Count == 0) { return Task.FromResult<IReadOnlyList<bool>>(Array.Empty<bool>()); }
        var keys = new object?[records.Count][];
        for (var i = 0; i < keys.Length; i++) { keys[i] = Snapshot(records[i], _options.KeyColumns, key: true); }
        return WithConnectionAsync<IReadOnlyList<bool>>(async connection =>
        {
            var results = new bool[keys.Length];
            var chunkSize = Math.Min(_options.BatchSize, 2000 / _options.KeyColumns.Count);
            for (var start = 0; start < keys.Length; start += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(chunkSize, keys.Length - start);
                var rows = new string[count];
                for (var row = 0; row < count; row++)
                {
                    rows[row] = "(" + row.ToString(CultureInfo.InvariantCulture) + "," + string.Join(',',
                        _options.KeyColumns.Select((_, column) => $"@p{((row * _options.KeyColumns.Count) + column).ToString(CultureInfo.InvariantCulture)}")) + ")";
                }
                var aliases = string.Join(',', _options.KeyColumns.Select((_, column) => $"[k{column.ToString(CultureInfo.InvariantCulture)}]"));
                var predicate = string.Join(" AND ", _options.KeyColumns.Select((column, index) => $"t.[{column.Name}]=v.[k{index.ToString(CultureInfo.InvariantCulture)}]"));
                await using var command = Command(connection, $"""
                    SELECT v.[ordinal], CAST(CASE WHEN EXISTS
                        (SELECT 1 FROM {_table} AS t WITH (READCOMMITTEDLOCK) WHERE {predicate})
                        THEN 1 ELSE 0 END AS bit)
                    FROM (VALUES {string.Join(',', rows)}) AS v([ordinal],{aliases})
                    ORDER BY v.[ordinal];
                    """);
                for (var row = 0; row < count; row++)
                {
                    for (var column = 0; column < _options.KeyColumns.Count; column++)
                    {
                        AddParameter(command, "@p" + ((row * _options.KeyColumns.Count) + column).ToString(CultureInfo.InvariantCulture),
                            _options.KeyColumns[column], keys[start + row][column]);
                    }
                }
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
                var seen = new bool[count];
                var received = 0;
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var ordinal = reader.GetInt32(0);
                    if ((uint)ordinal >= (uint)count || seen[ordinal])
                    {
                        throw new InvalidOperationException("Coverage SQL returned an invalid or repeated input ordinal.");
                    }
                    seen[ordinal] = true;
                    results[start + ordinal] = reader.GetBoolean(1);
                    received++;
                }
                if (received != count) { throw new InvalidOperationException("Coverage SQL omitted an input ordinal."); }
            }
            return Array.AsReadOnly(results);
        }, cancellationToken);
    }

    /// <summary>Commits an insertion only when no live row or tombstone covers the complete key.</summary>
    /// <param name="record">The record whose key and payload selectors are snapshotted before locking.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True after the insertion commits; false when an existing row covers the key.</returns>
    public Task<bool> TryInsertIfMissingAsync(TRecord record, CancellationToken cancellationToken)
    {
        RejectAmbient();
        cancellationToken.ThrowIfCancellationRequested();
        var keys = Snapshot(record, _options.KeyColumns, key: true);
        var values = Snapshot(record, _options.ValueColumns, key: false);
        return WriteAsync(_insertSql, keys, values, cancellationToken);
    }

    /// <summary>Commits a retained deletion marker, updating a row or inserting a key-only tombstone.</summary>
    /// <param name="keyRecord">The record providing only the complete logical key; payload selectors are not evaluated.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed only after the marker commits.</returns>
    /// <remarks>CDC ordering and retrying uncertain deletions remain consumer responsibilities. Tombstones must not be pruned while backfill can recreate their keys.</remarks>
    public async Task MarkDeletedAsync(TRecord keyRecord, CancellationToken cancellationToken)
    {
        RejectAmbient();
        cancellationToken.ThrowIfCancellationRequested();
        var keys = Snapshot(keyRecord, _options.KeyColumns, key: true);
        _ = await WriteAsync(_deleteSql, keys, null, cancellationToken).ConfigureAwait(false);
    }

    private Task<bool> WriteAsync(string sql, object?[] keys, object?[]? values, CancellationToken cancellationToken) =>
        WithConnectionAsync(async connection =>
        {
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            Exception? primary = null;
            try
            {
                await using var command = Command(connection, sql);
                command.Transaction = transaction;
                Bind(command, _options.KeyColumns, keys, "k");
                if (values is not null) { Bind(command, _options.ValueColumns, values, "v"); }
                var result = ReadOutcome(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch (Exception error)
            {
                primary = error;
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) { AttachCleanup(error, cleanup); }
                throw;
            }
            finally
            {
                try { await transaction.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) when (primary is not null) { AttachCleanup(primary, cleanup); }
            }
        }, cancellationToken);

    private object?[] Snapshot(TRecord record, IReadOnlyList<SqlServerBackfillColumn<TRecord>> columns, bool key)
    {
        ArgumentNullException.ThrowIfNull(record);
        var values = new object?[columns.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = columns[i].Snapshot(record, key);
            if (!key && values[i] is null && !_nullableColumns.Contains(columns[i].Name))
            {
                throw new ArgumentException($"Column '{columns[i].Name}' is not nullable.", nameof(record));
            }
        }
        return values;
    }

    private async Task<TResult> WithConnectionAsync<TResult>(Func<SqlConnection, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        RejectAmbient();
        cancellationToken.ThrowIfCancellationRequested();
        var connection = _connectionFactory() ?? throw new InvalidOperationException("The connection factory returned null.");
        Exception? primary = null;
        try
        {
            if (connection.State != ConnectionState.Closed)
            {
                throw new InvalidOperationException("The connection factory must transfer a fresh closed connection.");
            }
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await operation(connection).ConfigureAwait(false);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (primary is not null) { AttachCleanup(primary, cleanup); }
        }
    }

    private static void RejectAmbient()
    {
        if (Transaction.Current is not null)
        {
            throw new InvalidOperationException("SQL backfill helpers require owned local transactions, without an ambient transaction.");
        }
    }

    private static bool ReadOutcome(object? value) => value is bool result ? result
        : throw new InvalidOperationException("SQL backfill command returned no explicit successful outcome.");

    private static void AttachCleanup(Exception primary, Exception cleanup)
    {
        try { primary.Data["SqlServerBackfillCleanupFailure"] = cleanup; }
        catch (Exception) { }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only private SQL templates with constructor-validated identifiers and generated parameter names are supplied; all record values are parameters.")]
    private SqlCommand Command(SqlConnection connection, string sql) => new(sql, connection) { CommandTimeout = _options.CommandTimeoutSeconds };

    private static void Bind(SqlCommand command, IReadOnlyList<SqlServerBackfillColumn<TRecord>> columns, object?[] values, string prefix)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            AddParameter(command, "@" + prefix + i.ToString(CultureInfo.InvariantCulture), columns[i], values[i]);
        }
    }

    private static void AddParameter(SqlCommand command, string name, SqlServerBackfillColumn<TRecord> column, object? value)
    {
        var parameter = command.Parameters.Add(name, column.SqlDbType);
        parameter.Size = column.Size;
        parameter.Precision = column.Precision;
        parameter.Scale = column.Scale;
        parameter.Value = value ?? DBNull.Value;
    }
}
