// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Data.Common;

using Excalibur.Data;

namespace Excalibur.Cdc.SqlServer;

/// <summary>Persists the shared historical window and inclusive SQL Server CDC starting position.</summary>
/// <remarks>
/// Install <c>003_CreateCdcBackfillCutoverSchema.sql</c> in the state database first.
/// Initialize before starting either job, then pass the returned window to backfill and the returned
/// cutover to <see cref="DatabaseOptions.UseCutover"/>. The same operation identity must be reused on restart.
/// Source connections must address the configured database. Connections are owned and disposed by each call.
/// </remarks>
public sealed class SqlServerCdcCutoverCoordinator
{
    private readonly Func<DbConnection> _sourceConnectionFactory;
    private readonly Func<DbConnection> _stateConnectionFactory;

    /// <summary>Creates a coordinator with independent source and state connection factories.</summary>
    /// <param name="sourceConnectionFactory">Creates an unopened source connection.</param>
    /// <param name="stateConnectionFactory">Creates an unopened state connection.</param>
    public SqlServerCdcCutoverCoordinator(Func<DbConnection> sourceConnectionFactory, Func<DbConnection> stateConnectionFactory)
    {
        ArgumentNullException.ThrowIfNull(sourceConnectionFactory);
        ArgumentNullException.ThrowIfNull(stateConnectionFactory);
        _sourceConnectionFactory = sourceConnectionFactory;
        _stateConnectionFactory = stateConnectionFactory;
    }

    /// <summary>Creates one immutable cutover, or reads the matching durable winner of initialization.</summary>
    /// <param name="window">The immutable historical population bounds and operation identity.</param>
    /// <param name="databaseOptions">The source identity and complete capture set.</param>
    /// <param name="sourceTimeZone">The timezone of SQL Server's commit timestamps; never inferred from this process.</param>
    /// <param name="cancellationToken">Cancels initialization without authorizing progress.</param>
    /// <returns>The persisted window and initial position, never a delivered checkpoint.</returns>
    /// <remarks>
    /// Capture must have reached the cutoff and retained its history. Missing mappings and incompatible
    /// operation reuse fail explicitly; retry capture lag after the capture job advances. Historical source
    /// filtering remains consumer-owned. An arbitrary business-date column need not cover every row committed
    /// before the cutoff. No snapshot consistency is implied. Different operations use separate checkpoint keys.
    /// </remarks>
    public async Task<SqlServerCdcCutover> GetOrCreateAsync(BackfillWindow window, IDatabaseOptions databaseOptions,
        TimeZoneInfo sourceTimeZone, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(databaseOptions);
        ArgumentNullException.ThrowIfNull(sourceTimeZone);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseOptions.DatabaseConnectionIdentifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseOptions.DatabaseName);
        var captures = SqlServerCdcCutover.CanonicalCaptures(databaseOptions.CaptureInstances);
        // Capture mutable input before the first suspension.
        var sourceIdentifier = databaseOptions.DatabaseConnectionIdentifier;
        var databaseName = databaseOptions.DatabaseName;
        var cutoff = TimeZoneInfo.ConvertTime(window.CutoffUtc, sourceTimeZone).DateTime;
        if (sourceTimeZone.IsAmbiguousTime(cutoff))
        {
            throw new ArgumentException("The cutoff is ambiguous in SQL Server's commit clock. Choose an unambiguous cutoff.", nameof(window));
        }

        await using var state = _stateConnectionFactory();
        await state.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await state.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        // The update range lock covers the absent key as well. A competing initializer reads the winner;
        // a crash before commit leaves no initialization. No effect-producing job runs inside this operation.
        var existing = await ReadAsync(state, transaction, window.OperationId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Window != window || existing.DatabaseConnectionIdentifier != sourceIdentifier
                || existing.DatabaseName != databaseName || existing.SourceTimeZoneId != sourceTimeZone.Id)
            {
                throw new InvalidOperationException("This operation identity already has a different immutable CDC/backfill configuration.");
            }
            existing.Validate(sourceIdentifier, databaseName, captures);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existing;
        }

        await using var source = _sourceConnectionFactory();
        await source.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(source.Database, databaseName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The source connection does not address the configured CDC database.");
        }
        var position = await ResolvePositionAsync(source, cutoff, captures.Split('\n'), cancellationToken).ConfigureAwait(false);
        var result = new SqlServerCdcCutover(window, sourceIdentifier, databaseName, captures, sourceTimeZone.Id, position);
        await using var command = state.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO dbo.CdcBackfillCutovers
                (OperationId, CutoffUtc, FromUtc, DatabaseConnectionIdentifier, DatabaseName,
                 CaptureInstances, SourceTimeZoneId, InitialPosition)
            VALUES (@operationId, @cutoff, @from, @source, @database, @captures, @zone, @position);
            """;
        Add(command, "@operationId", window.OperationId, DbType.Guid);
        Add(command, "@cutoff", window.CutoffUtc, DbType.DateTimeOffset);
        Add(command, "@from", window.FromUtc, DbType.DateTimeOffset);
        Add(command, "@source", sourceIdentifier, DbType.String);
        Add(command, "@database", databaseName, DbType.String);
        Add(command, "@captures", captures, DbType.String);
        Add(command, "@zone", sourceTimeZone.Id, DbType.String);
        Add(command, "@position", position, DbType.Binary);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static async Task<SqlServerCdcCutover?> ReadAsync(DbConnection connection, DbTransaction transaction,
        Guid operationId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CutoffUtc, FromUtc, DatabaseConnectionIdentifier, DatabaseName,
                   CaptureInstances, SourceTimeZoneId, InitialPosition
            FROM dbo.CdcBackfillCutovers WITH (UPDLOCK, HOLDLOCK) WHERE OperationId = @operationId;
            """;
        Add(command, "@operationId", operationId, DbType.Guid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var window = new BackfillWindow(operationId,
            await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false),
            await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken).ConfigureAwait(false));
        return new SqlServerCdcCutover(window, reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), await reader.GetFieldValueAsync<byte[]>(6, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<byte[]> ResolvePositionAsync(DbConnection source, DateTime cutoff,
        string[] captures, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand();
        command.CommandText = """
            SELECT sys.fn_cdc_map_time_to_lsn('smallest greater than or equal', @cutoff),
                   sys.fn_cdc_map_time_to_lsn('largest less than or equal', @cutoff),
                   sys.fn_cdc_get_max_lsn();
            """;
        // SQL Server's mapping function uses datetime commit precision; inclusive selection can
        // conservatively replay a boundary transaction. Missing-only backfill tolerates that overlap.
        Add(command, "@cutoff", cutoff, DbType.DateTime2);
        byte[] position;
        byte[] lowerBracket;
        byte[] maximum;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                || await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("CDC capture has not reached the cutoff. Wait for capture progress and retry initialization.");
            }
            if (await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                || await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The cutoff is outside retained CDC history. No starting position was substituted.");
            }
            position = await reader.GetFieldValueAsync<byte[]>(0, cancellationToken).ConfigureAwait(false);
            lowerBracket = await reader.GetFieldValueAsync<byte[]>(1, cancellationToken).ConfigureAwait(false);
            maximum = await reader.GetFieldValueAsync<byte[]>(2, cancellationToken).ConfigureAwait(false);
        }
        foreach (var capture in captures)
        {
            command.Parameters.Clear();
            command.CommandText = "SELECT sys.fn_cdc_get_min_lsn(@capture);";
            Add(command, "@capture", capture, DbType.String);
            // A database-wide mapping can predate this capture's activation or retention floor.
            // Both brackets must be retained by every capture; accepting only the upper one loses that gap.
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not byte[] minimum
                || minimum.All(static b => b == 0) || position.All(static b => b == 0)
                || lowerBracket.CompareLsn(minimum) < 0
                || position.CompareLsn(minimum) < 0 || position.CompareLsn(maximum) > 0)
            {
                throw new InvalidOperationException($"The cutoff is outside the readable CDC range for '{capture}'. No starting position was substituted.");
            }
        }
        return position;
    }

    private static void Add(DbCommand command, string name, object? value, DbType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
