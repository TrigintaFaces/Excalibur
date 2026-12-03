// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Npgsql;

namespace Excalibur.Outbox.Postgres;

/// <summary>Holds the outbox store's connection pool and, when it created it, disposes it.</summary>
internal sealed class PostgresOutboxConnectionOwner : IDisposable, IAsyncDisposable
{
    private readonly NpgsqlDataSource? _ownedSource;
    private int _disposed;

    private PostgresOutboxConnectionOwner(NpgsqlDataSource source, NpgsqlDataSource? ownedSource)
    {
        Source = source;
        _ownedSource = ownedSource;
    }

    internal NpgsqlDataSource Source { get; }

    // Opens nothing. Resolving the store must not connect: start-up validation resolves it to ask what it can
    // do, and a host that never uses the outbox on a given path must not fail, or wait, on a database it has not
    // asked for yet. An unreachable database fails the first operation that needs it.
    internal static PostgresOutboxConnectionOwner Create(NpgsqlDataSource source, bool ownsSource) =>
        new(source, ownsSource ? source : null);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ownedSource?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownedSource is not null)
        {
            await _ownedSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
