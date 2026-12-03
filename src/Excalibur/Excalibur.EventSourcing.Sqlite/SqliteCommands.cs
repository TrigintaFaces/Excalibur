// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Excalibur.EventSourcing.Sqlite;

// Explicit bindings and reader functions keep these internal operations free of runtime mapping.
internal static class SqliteCommands
{
    internal static SqliteCommand Create(SqliteConnection connection, string sql,
        (string Name, object? Value)[]? parameters = null, DbTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
#pragma warning disable CA2100 // Callers use provider-owned SQL and validated identifiers; values are bound below.
        command.CommandText = sql;
#pragma warning restore CA2100
        command.Transaction = (SqliteTransaction?)transaction;
        if (parameters is not null)
        {
            foreach (var (name, value) in parameters)
            {
                _ = command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
        }
        return command;
    }

    internal static async Task<int> ExecuteAsync(SqliteConnection connection, string sql,
        (string Name, object? Value)[]? parameters = null, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = Create(connection, sql, parameters, transaction);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<long?> ScalarAsync(SqliteConnection connection, string sql,
        (string Name, object? Value)[]? parameters = null, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = Create(connection, sql, parameters, transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : (long)value;
    }

    internal static async Task<List<T>> QueryAsync<T>(SqliteConnection connection, Func<SqliteDataReader, T> read,
        string sql, (string Name, object? Value)[]? parameters = null, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = Create(connection, sql, parameters, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }
        return rows;
    }

    internal static async Task<T?> FirstAsync<T>(SqliteConnection connection, Func<SqliteDataReader, T> read,
        string sql, (string Name, object? Value)[]? parameters = null, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default) where T : class
    {
        await using var command = Create(connection, sql, parameters, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? read(reader) : null;
    }
}
