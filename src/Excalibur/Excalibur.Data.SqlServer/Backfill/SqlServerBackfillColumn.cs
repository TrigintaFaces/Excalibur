// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Globalization;
using Excalibur.Data.Validation;

namespace Excalibur.Data.SqlServer;

/// <summary>An explicit, immutable SQL parameter mapping for one backfill column.</summary>
/// <typeparam name="TRecord">The consumer's record type.</typeparam>
/// <remarks>
/// Supported mappings use exact CLR Guid, bool, byte, short, int, long, string, byte[], decimal,
/// float, double, DateTime, DateTimeOffset or TimeSpan values. Strings use nvarchar; ANSI and
/// fixed-width mappings are intentionally unsupported. Decimal/temporal precision and string/binary
/// size must match the destination. Values that would require rounding or truncation are rejected.
/// Selectors must return stable values while an operation snapshots the record; binary arrays are copied.
/// </remarks>
public sealed class SqlServerBackfillColumn<TRecord>
{
    /// <summary>Creates a mapping without reflection or inferred parameter metadata.</summary>
    /// <param name="name">The unqualified SQL column identifier.</param>
    /// <param name="sqlDbType">The explicit supported SQL type.</param>
    /// <param name="valueSelector">Selects the column value from a record.</param>
    /// <param name="size">String/binary capacity, or -1 for a max value column; otherwise zero.</param>
    /// <param name="precision">Decimal precision; otherwise zero.</param>
    /// <param name="scale">Decimal or temporal scale; otherwise zero.</param>
    public SqlServerBackfillColumn(string name, SqlDbType sqlDbType, Func<TRecord, object?> valueSelector,
        int size = 0, byte precision = 0, byte scale = 0)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(valueSelector);
        var variable = sqlDbType is SqlDbType.NVarChar or SqlDbType.VarBinary;
        var temporal = sqlDbType is SqlDbType.DateTime2 or SqlDbType.DateTimeOffset or SqlDbType.Time;
        if (sqlDbType is not (SqlDbType.UniqueIdentifier or SqlDbType.Bit or SqlDbType.TinyInt or SqlDbType.SmallInt
            or SqlDbType.Int or SqlDbType.BigInt or SqlDbType.NVarChar or SqlDbType.VarBinary or SqlDbType.Decimal
            or SqlDbType.Real or SqlDbType.Float or SqlDbType.Date or SqlDbType.DateTime2 or SqlDbType.DateTimeOffset or SqlDbType.Time))
        {
            throw new ArgumentException("The SQL type is not supported by the explicit backfill mapping.", nameof(sqlDbType));
        }
        if (variable ? size != -1 && (size <= 0 || size > (sqlDbType == SqlDbType.NVarChar ? 4000 : 8000)) : size != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }
        if (sqlDbType == SqlDbType.Decimal ? precision is < 1 or > 38 || scale > precision : precision != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(precision));
        }
        if (temporal ? scale > 7 : sqlDbType != SqlDbType.Decimal && scale != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }
        Name = name;
        SqlDbType = sqlDbType;
        ValueSelector = valueSelector;
        Size = size;
        Precision = precision;
        Scale = scale;
    }

    /// <summary>Gets the column identifier.</summary>
    public string Name { get; }
    /// <summary>Gets the SQL parameter type.</summary>
    public SqlDbType SqlDbType { get; }
    /// <summary>Gets the explicit value selector.</summary>
    public Func<TRecord, object?> ValueSelector { get; }
    /// <summary>Gets the string or binary capacity.</summary>
    public int Size { get; }
    /// <summary>Gets the decimal precision.</summary>
    public byte Precision { get; }
    /// <summary>Gets the decimal or temporal scale.</summary>
    public byte Scale { get; }

    internal bool SupportsKey => SqlDbType is SqlDbType.UniqueIdentifier or SqlDbType.Bit or SqlDbType.TinyInt
        or SqlDbType.SmallInt or SqlDbType.Int or SqlDbType.BigInt
        || (SqlDbType is SqlDbType.NVarChar or SqlDbType.VarBinary && Size > 0);

    internal static void ValidateIdentifier(string name, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, parameterName);
        SqlIdentifierValidator.ThrowIfInvalid(name, parameterName);
        if (name.Length > 128 || name.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("SQL identifiers must contain at most 128 letters, digits or underscores.", parameterName);
        }
    }

    internal object? Snapshot(TRecord record, bool key)
    {
        var value = ValueSelector(record);
        if (value is null or DBNull)
        {
            if (key) { throw new ArgumentException($"Backfill key column '{Name}' cannot be null.", nameof(record)); }
            return null;
        }
        var valid = SqlDbType switch
        {
            SqlDbType.UniqueIdentifier => value is Guid,
            SqlDbType.Bit => value is bool,
            SqlDbType.TinyInt => value is byte,
            SqlDbType.SmallInt => value is short,
            SqlDbType.Int => value is int,
            SqlDbType.BigInt => value is long,
            SqlDbType.NVarChar => value is string text && (Size == -1 || text.Length <= Size),
            SqlDbType.VarBinary => value is byte[] bytes && (Size == -1 || bytes.Length <= Size),
            SqlDbType.Decimal => value is decimal number && FitsDecimal(number),
            SqlDbType.Real => value is float single && float.IsFinite(single),
            SqlDbType.Float => value is double number && double.IsFinite(number),
            SqlDbType.Date => value is DateTime date && date.TimeOfDay == TimeSpan.Zero,
            SqlDbType.DateTime2 => value is DateTime date && FitsTemporal(date.Ticks),
            SqlDbType.DateTimeOffset => value is DateTimeOffset date && FitsTemporal(date.Ticks),
            SqlDbType.Time => value is TimeSpan time && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1) && FitsTemporal(time.Ticks),
            _ => false,
        };
        if (!valid)
        {
            throw new ArgumentException($"Column '{Name}' requires an exact CLR value fitting its SQL type, size and precision.", nameof(record));
        }
        return value is byte[] binary ? (byte[])binary.Clone() : value;
    }

    private bool FitsTemporal(long ticks)
    {
        long quantum = 1;
        for (var i = Scale; i < 7; i++) { quantum *= 10; }
        return ticks % quantum == 0;
    }

    private bool FitsDecimal(decimal value)
    {
        var text = value.ToString("0.############################", CultureInfo.InvariantCulture).TrimStart('-');
        var point = text.IndexOf('.', StringComparison.Ordinal);
        var integer = point < 0 ? text : text[..point];
        var integerDigits = integer == "0" ? 0 : integer.Length;
        var fractionalDigits = point < 0 ? 0 : text.Length - point - 1;
        return integerDigits <= Precision - Scale && fractionalDigits <= Scale;
    }
}
