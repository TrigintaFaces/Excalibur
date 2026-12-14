// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.SqlServer;

/// <summary>Immutable destination and explicit column mappings for a SQL Server backfill.</summary>
/// <typeparam name="TRecord">The consumer's record type.</typeparam>
public sealed class SqlServerBackfillOptions<TRecord>
{
    /// <summary>Creates a destination mapping. Include tenant identity in the complete logical key.</summary>
    /// <param name="schemaName">The SQL schema identifier.</param>
    /// <param name="tableName">The user table identifier.</param>
    /// <param name="tombstoneColumnName">A writable bit NOT NULL column retained as deletion coverage.</param>
    /// <param name="keyColumns">The complete non-null logical key, protected by an unfiltered unique index.</param>
    /// <param name="valueColumns">The additional writable columns; do not repeat keys or the tombstone column.</param>
    /// <param name="batchSize">Maximum records per coverage command, further bounded by its parameter count.</param>
    /// <param name="commandTimeoutSeconds">The positive command timeout.</param>
    public SqlServerBackfillOptions(string schemaName, string tableName, string tombstoneColumnName,
        IReadOnlyList<SqlServerBackfillColumn<TRecord>> keyColumns,
        IReadOnlyList<SqlServerBackfillColumn<TRecord>> valueColumns, int batchSize = 256, int commandTimeoutSeconds = 30)
    {
        SqlServerBackfillColumn<TRecord>.ValidateIdentifier(schemaName, nameof(schemaName));
        SqlServerBackfillColumn<TRecord>.ValidateIdentifier(tableName, nameof(tableName));
        SqlServerBackfillColumn<TRecord>.ValidateIdentifier(tombstoneColumnName, nameof(tombstoneColumnName));
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(valueColumns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commandTimeoutSeconds);
        if (keyColumns.Count == 0 || keyColumns.Count + valueColumns.Count > 2000)
        {
            throw new ArgumentException("A nonempty key and at most 2000 mapped columns are required.", nameof(keyColumns));
        }
        var keys = keyColumns.ToArray();
        var values = valueColumns.ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tombstoneColumnName };
        foreach (var column in keys.Concat(values))
        {
            if (column is null || !names.Add(column.Name))
            {
                throw new ArgumentException("Column mappings must be non-null and distinct, excluding the tombstone column.", nameof(valueColumns));
            }
        }
        if (keys.Any(static column => !column.SupportsKey))
        {
            throw new ArgumentException("Keys require exact integral, Guid, bool, bounded nvarchar or bounded varbinary mappings.", nameof(keyColumns));
        }
        SchemaName = schemaName;
        TableName = tableName;
        TombstoneColumnName = tombstoneColumnName;
        KeyColumns = Array.AsReadOnly(keys);
        ValueColumns = Array.AsReadOnly(values);
        BatchSize = batchSize;
        CommandTimeoutSeconds = commandTimeoutSeconds;
    }

    /// <summary>Gets the SQL schema.</summary>
    public string SchemaName { get; }
    /// <summary>Gets the SQL user table.</summary>
    public string TableName { get; }
    /// <summary>Gets the retained deletion-marker column.</summary>
    public string TombstoneColumnName { get; }
    /// <summary>Gets the ordered complete logical key mappings.</summary>
    public IReadOnlyList<SqlServerBackfillColumn<TRecord>> KeyColumns { get; }
    /// <summary>Gets the additional insert value mappings.</summary>
    public IReadOnlyList<SqlServerBackfillColumn<TRecord>> ValueColumns { get; }
    /// <summary>Gets the maximum records per coverage command.</summary>
    public int BatchSize { get; }
    /// <summary>Gets the command timeout in seconds.</summary>
    public int CommandTimeoutSeconds { get; }
}
