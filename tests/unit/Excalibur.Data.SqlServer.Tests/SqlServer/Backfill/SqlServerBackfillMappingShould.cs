// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.SqlServer;

namespace Excalibur.Data.Tests.SqlServer.Backfill;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Backfill")]
public sealed class SqlServerBackfillMappingShould
{
    [Theory]
    [InlineData("schema.name")]
    [InlineData("name]")]
    [InlineData("name;DROP TABLE x")]
    [InlineData("name\n")]
    [InlineData("")]
    [InlineData(" ")]
    public void RejectUnsafeOrAmbiguousIdentifiers(string name) =>
        Should.Throw<ArgumentException>(() => new SqlServerBackfillColumn<int>(name, SqlDbType.Int, value => value));

    [Fact]
    public void RejectIdentifiersBeyondSqlServerLimit() =>
        Should.Throw<ArgumentException>(() => new SqlServerBackfillColumn<int>(new string('a', 129), SqlDbType.Int, value => value));

    [Fact]
    public void CopyMappingListsWithoutEvaluatingSelectors()
    {
        var selected = 0;
        var original = new SqlServerBackfillColumn<int>("Id", SqlDbType.Int, value => { selected++; return value; });
        var keys = new[] { original };
        var values = new[] { new SqlServerBackfillColumn<int>("Payload", SqlDbType.Int, value => value) };
        var options = new SqlServerBackfillOptions<int>("dbo", "Target", "Deleted", keys, values);
        keys[0] = new SqlServerBackfillColumn<int>("Other", SqlDbType.Int, value => value);
        values[0] = new SqlServerBackfillColumn<int>("OtherPayload", SqlDbType.Int, value => value);
        options.KeyColumns[0].ShouldBeSameAs(original);
        options.ValueColumns[0].Name.ShouldBe("Payload");
        selected.ShouldBe(0);
        Should.Throw<NotSupportedException>(() => ((IList<SqlServerBackfillColumn<int>>)options.KeyColumns).Clear());
    }

    [Theory]
    [InlineData("id")]
    [InlineData("Deleted")]
    public void RejectRepeatedKeysOrTombstoneAsPayload(string valueName)
    {
        var key = new SqlServerBackfillColumn<int>("Id", SqlDbType.Int, value => value);
        var value = new SqlServerBackfillColumn<int>(valueName, SqlDbType.Int, item => item);
        Should.Throw<ArgumentException>(() => new SqlServerBackfillOptions<int>("dbo", "Target", "Deleted", [key], [value]));
    }

    [Theory]
    [InlineData(SqlDbType.Decimal, 0, 12, 2)]
    [InlineData(SqlDbType.DateTime2, 0, 0, 7)]
    [InlineData(SqlDbType.NVarChar, -1, 0, 0)]
    [InlineData(SqlDbType.VarBinary, -1, 0, 0)]
    public void RefuseLossyOrUnboundedKeyMappings(SqlDbType type, int size, byte precision, byte scale)
    {
        var key = new SqlServerBackfillColumn<object>("Id", type, value => value, size, precision, scale);
        Should.Throw<ArgumentException>(() => new SqlServerBackfillOptions<object>("dbo", "Target", "Deleted", [key], []));
    }

    [Theory]
    [InlineData(SqlDbType.Int, (short)1)]
    [InlineData(SqlDbType.Int, "1")]
    [InlineData(SqlDbType.BigInt, 1)]
    [InlineData(SqlDbType.Bit, 1)]
    [InlineData(SqlDbType.UniqueIdentifier, "00000000-0000-0000-0000-000000000001")]
    public void RejectClrConversionsInIdentity(SqlDbType type, object input)
    {
        var mapping = new SqlServerBackfillColumn<object>("Id", type, value => value);
        Should.Throw<ArgumentException>(() => mapping.Snapshot(input, key: true));
    }

    [Fact]
    public void AcceptExactKeyPrimitives()
    {
        (SqlDbType Type, object Value)[] cases =
        [
            (SqlDbType.UniqueIdentifier, Guid.NewGuid()), (SqlDbType.Bit, true),
            (SqlDbType.TinyInt, (byte)1), (SqlDbType.SmallInt, (short)2),
            (SqlDbType.Int, 3), (SqlDbType.BigInt, 4L),
        ];
        foreach (var item in cases)
        {
            new SqlServerBackfillColumn<object>("Id", item.Type, value => value).Snapshot(item.Value, key: true).ShouldBe(item.Value);
        }
    }

    [Fact]
    public void RefuseNullKeysButPreserveNullablePayloadValues()
    {
        var mapping = new SqlServerBackfillColumn<object?>("Id", SqlDbType.Int, value => value);
        Should.Throw<ArgumentException>(() => mapping.Snapshot(null, key: true));
        Should.Throw<ArgumentException>(() => mapping.Snapshot(DBNull.Value, key: true));
        mapping.Snapshot(null, key: false).ShouldBeNull();
        mapping.Snapshot(DBNull.Value, key: false).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectStringTruncationForKeysAndPayload(bool key)
    {
        var mapping = new SqlServerBackfillColumn<string>("Text", SqlDbType.NVarChar, value => value, size: 3);
        mapping.Snapshot("abc", key).ShouldBe("abc");
        Should.Throw<ArgumentException>(() => mapping.Snapshot("abcd", key));
    }

    [Fact]
    public void SnapshotBinaryValuesOnceAndDoNotRetainConsumerBuffers()
    {
        var calls = 0;
        var mapping = new SqlServerBackfillColumn<byte[]>("Key", SqlDbType.VarBinary, value => { calls++; return value; }, size: 2);
        var source = new byte[] { 1, 2 };
        var captured = mapping.Snapshot(source, key: true).ShouldBeOfType<byte[]>();
        source[0] = 99;
        captured.ShouldBe([1, 2]);
        calls.ShouldBe(1);
        Should.Throw<ArgumentException>(() => mapping.Snapshot([1, 2, 3], key: true));
    }

    [Theory]
    [InlineData("123.45", true)]
    [InlineData("123.4500", true)]
    [InlineData("-999.99", true)]
    [InlineData("1000.00", false)]
    [InlineData("1.001", false)]
    public void EnforceDecimalPrecisionWithoutRounding(string text, bool accepted)
    {
        var value = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var mapping = new SqlServerBackfillColumn<decimal>("Amount", SqlDbType.Decimal, number => number, precision: 5, scale: 2);
        if (accepted) { mapping.Snapshot(value, key: false).ShouldBe(value); }
        else { Should.Throw<ArgumentException>(() => mapping.Snapshot(value, key: false)); }
    }

    [Fact]
    public void EnforceTemporalScaleWithoutRounding()
    {
        var mapping = new SqlServerBackfillColumn<DateTime>("At", SqlDbType.DateTime2, value => value, scale: 3);
        var wholeMillisecond = new DateTime(2026, 1, 1).AddMilliseconds(1);
        mapping.Snapshot(wholeMillisecond, key: false).ShouldBe(wholeMillisecond);
        Should.Throw<ArgumentException>(() => mapping.Snapshot(wholeMillisecond.AddTicks(1), key: false));
        var date = new SqlServerBackfillColumn<DateTime>("Date", SqlDbType.Date, value => value);
        Should.Throw<ArgumentException>(() => date.Snapshot(wholeMillisecond, key: false));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(24)]
    public void RejectTimeValuesOutsideOneDay(int hours)
    {
        var mapping = new SqlServerBackfillColumn<TimeSpan>("At", SqlDbType.Time, value => value, scale: 7);
        Should.Throw<ArgumentException>(() => mapping.Snapshot(TimeSpan.FromHours(hours), key: false));
    }

    [Theory]
    [InlineData(SqlDbType.VarChar)]
    [InlineData(SqlDbType.NChar)]
    [InlineData(SqlDbType.Variant)]
    [InlineData(SqlDbType.Udt)]
    public void RejectTypesWithoutAnExplicitNonLossyContract(SqlDbType type) =>
        Should.Throw<ArgumentException>(() => new SqlServerBackfillColumn<object>("Value", type, value => value));

    [Theory]
    [InlineData(0)]
    [InlineData(4001)]
    [InlineData(-2)]
    public void RequireValidExplicitStringCapacity(int size) =>
        Should.Throw<ArgumentException>(() => new SqlServerBackfillColumn<string>("Value", SqlDbType.NVarChar, value => value, size));
}
