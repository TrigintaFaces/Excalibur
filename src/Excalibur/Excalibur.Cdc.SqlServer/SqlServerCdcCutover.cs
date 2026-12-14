// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;

namespace Excalibur.Cdc.SqlServer;

/// <summary>A persisted initialization boundary, distinct from a delivered CDC checkpoint.</summary>
/// <remarks>Obtain this value from <see cref="SqlServerCdcCutoverCoordinator"/> before starting either job.</remarks>
public sealed class SqlServerCdcCutover
{
    private readonly byte[] _initialPosition;
    private readonly string _captureInstances;

    internal SqlServerCdcCutover(BackfillWindow window, string databaseConnectionIdentifier,
        string databaseName, string captureInstances, string sourceTimeZoneId, byte[] initialPosition)
    {
        Window = window;
        DatabaseConnectionIdentifier = databaseConnectionIdentifier;
        DatabaseName = databaseName;
        _captureInstances = captureInstances;
        SourceTimeZoneId = sourceTimeZoneId;
        _initialPosition = (byte[])initialPosition.Clone();
    }

    /// <summary>Gets the immutable window to pass to the backfill task.</summary>
    public BackfillWindow Window { get; }

    /// <summary>Gets the source connection identity.</summary>
    public string DatabaseConnectionIdentifier { get; }

    /// <summary>Gets the source database name.</summary>
    public string DatabaseName { get; }

    /// <summary>Gets the timezone used to interpret SQL Server's commit timestamps.</summary>
    public string SourceTimeZoneId { get; }

    /// <summary>Gets the operation's independent delivery-checkpoint namespace.</summary>
    /// <remarks>Legacy checkpoints and other operations cannot advance this operation's progress.</remarks>
    public string CheckpointIdentifier => $"backfill/{Window.OperationId:N}";

    /// <summary>Gets a copy of the inclusive initial LSN. This does not certify delivered work.</summary>
    public byte[] InitialPosition => (byte[])_initialPosition.Clone();

    internal void Validate(IDatabaseOptions options)
        => Validate(options.DatabaseConnectionIdentifier, options.DatabaseName, CanonicalCaptures(options.CaptureInstances));

    internal void Validate(string databaseConnectionIdentifier, string databaseName, string captureInstances)
    {
        if (!string.Equals(DatabaseConnectionIdentifier, databaseConnectionIdentifier, StringComparison.Ordinal)
            || !string.Equals(DatabaseName, databaseName, StringComparison.Ordinal)
            || !string.Equals(_captureInstances, captureInstances, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The persisted CDC cutover belongs to a different source or capture set.");
        }
    }

    internal static string CanonicalCaptures(IEnumerable<string> captureInstances)
    {
        var instances = captureInstances.Order(StringComparer.Ordinal).ToArray();
        if (instances.Length == 0 || instances.Any(string.IsNullOrWhiteSpace)
            || instances.Any(static value => value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal))
            || instances.Distinct(StringComparer.OrdinalIgnoreCase).Count() != instances.Length)
        {
            throw new ArgumentException("A nonempty, unambiguous capture set is required.", nameof(captureInstances));
        }
        return string.Join('\n', instances);
    }
}
