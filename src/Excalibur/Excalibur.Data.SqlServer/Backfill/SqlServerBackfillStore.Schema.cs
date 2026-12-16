// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using Microsoft.Data.SqlClient;

namespace Excalibur.Data.SqlServer;

public sealed partial class SqlServerBackfillStore<TRecord>
{
    private sealed record DestinationColumn(string Name, string TypeName, short MaxLength, byte Precision,
        byte Scale, bool Nullable, bool Generated, bool HasDefault);

    private sealed record DestinationIndex(bool Unique, bool Disabled, bool Filtered, bool IgnoreDuplicate,
        bool Hypothetical, List<string> Keys);

    private async Task ValidateSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, """
            DECLARE @objectId int = (
                SELECT t.object_id FROM sys.tables AS t JOIN sys.schemas AS s ON s.schema_id=t.schema_id
                WHERE s.name=@schema AND t.name=@table AND t.is_ms_shipped=0);
            SELECT object_id,is_memory_optimized,temporal_type FROM sys.tables WHERE object_id=@objectId;
            SELECT c.name,TYPE_NAME(c.system_type_id),c.max_length,c.precision,c.scale,c.is_nullable,
                   c.is_identity,c.is_computed,c.generated_always_type,c.default_object_id,c.system_type_id,
                   c.encryption_type
            FROM sys.columns AS c WHERE c.object_id=@objectId ORDER BY c.column_id;
            SELECT i.index_id,i.is_unique,i.is_disabled,i.has_filter,i.ignore_dup_key,i.is_hypothetical,
                   ic.key_ordinal,c.name
            FROM sys.indexes AS i
            LEFT JOIN sys.index_columns AS ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0
            LEFT JOIN sys.columns AS c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE i.object_id=@objectId ORDER BY i.index_id,ic.key_ordinal;
            SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM sys.triggers
                WHERE parent_class=1 AND parent_id=@objectId AND is_disabled=0) THEN 1 ELSE 0 END AS bit);
            """);
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = _options.SchemaName;
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = _options.TableName;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The backfill destination must be a visible SQL Server user table.");
        }
        _ = reader.GetInt32(0);
        var memoryOptimized = reader.GetBoolean(1);
        var temporalType = reader.GetByte(2);
        if (memoryOptimized || temporalType == 1)
        {
            throw new InvalidOperationException("Backfill requires a disk-based writable user table, not a temporal history table.");
        }
        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Destination column metadata was not returned.");
        }
        var columns = new Dictionary<string, DestinationColumn>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            var typeName = reader.GetString(1);
            var maxLength = reader.GetInt16(2);
            var precision = reader.GetByte(3);
            var scale = reader.GetByte(4);
            var nullable = reader.GetBoolean(5);
            var identity = reader.GetBoolean(6);
            var computed = reader.GetBoolean(7);
            var generated = reader.GetByte(8);
            var defaultId = reader.GetInt32(9);
            var systemType = reader.GetByte(10);
            var encrypted = !await reader.IsDBNullAsync(11, cancellationToken).ConfigureAwait(false);
            if (encrypted)
            {
                throw new InvalidOperationException("Encrypted destination columns are not supported by this explicit backfill mapping.");
            }
            if (!columns.TryAdd(name, new DestinationColumn(name, typeName, maxLength, precision, scale,
                nullable, identity || computed || generated != 0 || systemType == 189, defaultId != 0)))
            {
                throw new InvalidOperationException("Destination column identifiers must be unambiguous ignoring case.");
            }
        }
        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Destination index metadata was not returned.");
        }
        var indexes = new Dictionary<int, DestinationIndex>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt32(0);
            var unique = reader.GetBoolean(1);
            var disabled = reader.GetBoolean(2);
            var filtered = reader.GetBoolean(3);
            var ignoreDuplicate = reader.GetBoolean(4);
            var hypothetical = reader.GetBoolean(5);
            var hasKey = !await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false);
            var keyOrdinal = hasKey ? reader.GetByte(6) : (byte)0;
            var keyName = await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(7);
            if (!indexes.TryGetValue(id, out var index))
            {
                index = new DestinationIndex(unique, disabled, filtered, ignoreDuplicate, hypothetical, []);
                indexes.Add(id, index);
            }
            if (keyOrdinal > 0 && keyName is not null) { index.Keys.Add(keyName); }
        }
        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)
            || !await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Destination trigger metadata was not returned.");
        }
        if (reader.GetBoolean(0))
        {
            throw new InvalidOperationException("Enabled destination DML triggers are incompatible with verified backfill outcomes.");
        }
        if (indexes.Values.Any(static index => index.Unique && !index.Disabled && !index.Hypothetical && index.IgnoreDuplicate))
        {
            throw new InvalidOperationException("Every enabled unique index must have IGNORE_DUP_KEY disabled.");
        }
        if (!columns.TryGetValue(_options.TombstoneColumnName, out var tombstone)
            || tombstone.TypeName != "bit" || tombstone.Nullable || tombstone.Generated)
        {
            throw new InvalidOperationException("The tombstone column must be a writable bit NOT NULL column.");
        }
        var keyNames = new HashSet<string>(_options.KeyColumns.Select(static column => column.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in _options.KeyColumns)
        {
            var actual = ValidateColumn(mapping, columns);
            if (actual.Nullable)
            {
                throw new InvalidOperationException($"Logical key column '{mapping.Name}' must be NOT NULL.");
            }
        }
        foreach (var mapping in _options.ValueColumns) { _ = ValidateColumn(mapping, columns); }
        if (!indexes.Values.Any(index => index.Unique && !index.Disabled && !index.Filtered && !index.Hypothetical
            && index.Keys.Count == keyNames.Count && keyNames.SetEquals(index.Keys)))
        {
            throw new InvalidOperationException("The complete logical key must exactly match an enabled unfiltered unique index independent of the tombstone flag.");
        }
        foreach (var column in columns.Values)
        {
            if (column.Nullable) { _nullableColumns.Add(column.Name); }
            if (!keyNames.Contains(column.Name) && !string.Equals(column.Name, _options.TombstoneColumnName, StringComparison.OrdinalIgnoreCase)
                && !column.Nullable && !column.HasDefault && !column.Generated)
            {
                throw new InvalidOperationException($"Payload column '{column.Name}' needs a default, nullability or generation for key-only tombstones.");
            }
        }
    }

    private static DestinationColumn ValidateColumn(SqlServerBackfillColumn<TRecord> mapping, Dictionary<string, DestinationColumn> columns)
    {
        if (!columns.TryGetValue(mapping.Name, out var column) || column.Generated)
        {
            throw new InvalidOperationException($"Mapped column '{mapping.Name}' must exist and be writable, not identity/computed/generated.");
        }
        var expectedType = mapping.SqlDbType.ToString();
        var sameType = string.Equals(column.TypeName, expectedType, StringComparison.OrdinalIgnoreCase)
            || (mapping.SqlDbType == SqlDbType.Decimal && column.TypeName == "numeric");
        var sameSize = mapping.SqlDbType switch
        {
            SqlDbType.NVarChar => mapping.Size == (column.MaxLength == -1 ? -1 : column.MaxLength / 2),
            SqlDbType.VarBinary => mapping.Size == column.MaxLength,
            _ => true,
        };
        var samePrecision = mapping.SqlDbType != SqlDbType.Decimal || (mapping.Precision == column.Precision && mapping.Scale == column.Scale);
        var sameScale = mapping.SqlDbType is not (SqlDbType.Time or SqlDbType.DateTime2 or SqlDbType.DateTimeOffset) || mapping.Scale == column.Scale;
        if (!sameType || !sameSize || !samePrecision || !sameScale)
        {
            throw new InvalidOperationException($"Mapping metadata for '{mapping.Name}' must match its destination SQL type, size, precision and scale.");
        }
        return column;
    }
}
