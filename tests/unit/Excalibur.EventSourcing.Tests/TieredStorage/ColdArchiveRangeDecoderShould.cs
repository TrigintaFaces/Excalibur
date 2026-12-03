// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.TieredStorage;
using Shouldly;
using Xunit;

namespace Excalibur.EventSourcing.Tests.TieredStorage;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Validation")]
public sealed class ColdArchiveRangeDecoderShould(ITestOutputHelper output)
{
    private static readonly KeyedTenantPartition Tenant = KeyedTenantPartition.FromStoredValue("tenant ");

    [Theory]
    [InlineData("same", true)]
    [InlineData("offset", false)]
    [InlineData("metadata", false)]
    [InlineData("tenant", false)]
    [InlineData("position", false)]
    [InlineData("payload", false)]
    [InlineData("archive-offset", false)]
    [InlineData("missing", false)]
    public void MatchTheExistingBaselineForUnselectedRowChanges(string change, bool accepted)
    {
        var original = Row(9) with
        {
            Metadata = null,
            TenantId = null,
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ArchivedAt = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
        };
        var changed = change switch
        {
            "offset" => original with { Timestamp = original.Timestamp.ToOffset(TimeSpan.FromHours(1)) },
            "metadata" => original with { Metadata = [] },
            "tenant" => original with { TenantId = Tenant.TenantId },
            "position" => original with { GlobalPosition = original.GlobalPosition + 1 },
            "payload" => original with { EventData = [99] },
            "archive-offset" => original with { ArchivedAt = original.ArchivedAt!.Value.ToOffset(TimeSpan.FromHours(1)) },
            _ => original,
        };
        StoredEvent[] source = [Row(0), original];
        StoredEvent[] target = change == "missing" ? [Row(0), Row(10)] : [changed, Row(10), Row(0)];
        var baseline = ColdArchiveMigrationBaseline.Capture(Tenant, "id", "Order", source);
        var oldFailure = Record.Exception(() => baseline.VerifyPreservedBy(target));
        (oldFailure is null).ShouldBe(accepted);
        var sourceJson = JsonSerializer.SerializeToUtf8Bytes(source, RangeArchiveJsonContext.Default.StoredEventArray);
        var targetJson = JsonSerializer.SerializeToUtf8Bytes(target, RangeArchiveJsonContext.Default.StoredEventArray);
        var sourceDocument = ColdArchiveRangeDecoder.Validate(sourceJson, Tenant, "id", "Order", CancellationToken.None);
        var targetDocument = ColdArchiveRangeDecoder.Validate(targetJson, Tenant, "id", "Order", CancellationToken.None);
        var materialized = 0;
        var typeInfo = CountingTypeInfo(() => materialized++);
        var failure = Record.Exception(() =>
        {
            ColdArchiveMigrationBaseline.VerifyPreservedBy(sourceDocument, targetDocument, CancellationToken.None);
            targetDocument.ReadRange(-1, 0, 1, typeInfo, CancellationToken.None).ShouldHaveSingleItem();
        });
        (failure is null).ShouldBe(accepted);
        materialized.ShouldBe(accepted ? 1 : 0);
    }

    [Fact]
    public void OwnTheValidatedBufferAndAcceptEquivalentByteSpellings()
    {
        const string prefix = "{\"eventId\":\"one\",\"aggregateId\":\"id\",\"aggregateType\":\"Order\",\"eventType\":\"Created\",";
        var source = Encoding.UTF8.GetBytes("[" + prefix + "\"eventData\":\"AQ==\"}]");
        var target = Encoding.UTF8.GetBytes("[{\"eventData\":\"\\u0041Q==\",\"version\":0,\"globalPosition\":0,\"metadata\":null,"
            + prefix[1..] + "\"timestamp\":\"0001-01-01T00:00:00+00:00\"}]");
        var context = NewContext();
        var oldSource = JsonSerializer.Deserialize(source, context.StoredEventArray)!;
        var oldTarget = JsonSerializer.Deserialize(target, context.StoredEventArray)!;
        ColdArchiveMigrationBaseline.Capture(Tenant, "id", "Order", oldSource).VerifyPreservedBy(oldTarget);
        var left = ColdArchiveRangeDecoder.Validate(source, Tenant, "id", "Order", CancellationToken.None);
        var right = ColdArchiveRangeDecoder.Validate(target, Tenant, "id", "Order", CancellationToken.None);
        Array.Fill(source, (byte)'x');
        Array.Fill(target, (byte)'x');
        ColdArchiveMigrationBaseline.VerifyPreservedBy(left, right, CancellationToken.None);
        right.ReadRange(-1, 0, 1, context.StoredEvent, CancellationToken.None)[0].EventData.ShouldBe(new byte[] { 1 });
    }

    [Fact]
    public void RejectAnEmptyMigratedBaselineAndHonorCancellation()
    {
        var empty = ColdArchiveRangeDecoder.Validate("[]"u8.ToArray(), Tenant, "id", "Order", CancellationToken.None);
        Should.Throw<InvalidOperationException>(() => ColdArchiveMigrationBaseline.VerifyPreservedBy(empty, empty, CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Should.Throw<OperationCanceledException>(() => ColdArchiveRangeDecoder.Validate("[]"u8.ToArray(), Tenant, "id", "Order", cancellation.Token));
        Should.Throw<OperationCanceledException>(() => ColdArchiveMigrationBaseline.VerifyPreservedBy(empty, empty, cancellation.Token));
    }

    [Fact]
    public void MaterializeOnlyTheSelectedRowsAfterValidatingALargeUnorderedArchive()
    {
        var events = Enumerable.Range(0, 10_000).Reverse().Select(index => Row(index)).ToArray();
        var json = JsonSerializer.SerializeToUtf8Bytes(events, RangeArchiveJsonContext.Default.StoredEventArray);
        var materialized = 0;
        var typeInfo = CountingTypeInfo(() => materialized++);
        var result = ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", 49, 51, 2,
            typeInfo, CancellationToken.None);
        result.Select(row => row.Version).ShouldBe(new long[] { 50, 51 });
        materialized.ShouldBe(2);
        result[0].EventData.ShouldBe(events.Single(row => row.Version == 50).EventData);
        materialized = 0;
        var full = JsonSerializer.Deserialize(json,
            (JsonTypeInfo<StoredEvent[]>)typeInfo.Options.GetTypeInfo(typeof(StoredEvent[])));
        full!.Length.ShouldBe(10_000);
        materialized.ShouldBe(10_000, "the instrumentation must detect full-list materialization");
    }

    [Fact]
    public void AllocateLessThanFullMaterializationForATinyRangeInALargeArchive()
    {
        var events = Enumerable.Range(0, 10_000).Select(index => Row(index)).ToArray();
        var json = JsonSerializer.SerializeToUtf8Bytes(events, RangeArchiveJsonContext.Default.StoredEventArray);
        var context = NewContext();
        // Warm both generated paths. This is a synchronous allocation control, not a latency benchmark.
        _ = JsonSerializer.Deserialize(json, context.StoredEventArray);
        _ = ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", -1, 0, 1, context.StoredEvent, CancellationToken.None);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var all = JsonSerializer.Deserialize(json, context.StoredEventArray)!;
        ColdArchiveBatch.ValidateStream(all, Tenant, "id", "Order");
        var fullBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var selected = ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", -1, 0, 1,
            context.StoredEvent, CancellationToken.None);
        var rangeBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        selected.ShouldHaveSingleItem();
        rangeBytes.ShouldBeLessThan(fullBytes);
        output.WriteLine($"Archive allocation control: rows=10000 selected=1 jsonBytes={json.Length} fullBytes={fullBytes} rangeBytes={rangeBytes}; excludes download/gzip/input construction.");
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("duplicate-version")]
    [InlineData("duplicate-id")]
    [InlineData("null-payload")]
    [InlineData("erased")]
    public void RejectInvalidSuffixBeforeMaterializingTheSelectedPrefix(string fault)
    {
        var first = Row(0);
        var last = fault switch
        {
            "foreign" => Row(9) with { TenantId = "other" },
            "duplicate-version" => Row(0) with { EventId = "another" },
            "duplicate-id" => Row(9) with { EventId = first.EventId },
            "null-payload" => Row(9) with { EventData = null },
            _ => Row(9) with { EventType = ErasedEventMarker.EventType },
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(new[] { first, last }, RangeArchiveJsonContext.Default.StoredEventArray);
        var materialized = 0;
        var typeInfo = CountingTypeInfo(() => materialized++);
        Should.Throw<InvalidDataException>(() => ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", -1, 0, 1,
            typeInfo, CancellationToken.None));
        Should.Throw<InvalidDataException>(() => ColdArchiveRangeDecoder.Validate(json, Tenant, "id", "Order", CancellationToken.None));
        materialized.ShouldBe(0);
    }

    [Theory]
    [InlineData("\"unknown\":1,")]
    [InlineData("\"event\\u0049d\":\"same-property\",")]
    [InlineData("\"timestamp\":\"bad-date\",")]
    [InlineData("\"metadata\":\"invalid-base64\",")]
    public void ValidateEveryPropertyInAnUnselectedRow(string extra)
    {
        var prefix = JsonSerializer.Serialize(Row(0), RangeArchiveJsonContext.Default.StoredEvent);
        var suffix = "{" + extra + "\"eventId\":\"suffix\",\"aggregateId\":\"id\",\"aggregateType\":\"Order\",\"eventType\":\"Created\",\"eventData\":\"AQ==\",\"version\":9}";
        var materialized = 0;
        var typeInfo = CountingTypeInfo(() => materialized++);
        var exception = Record.Exception(() => ColdArchiveRangeDecoder.Decode(Encoding.UTF8.GetBytes("[" + prefix + "," + suffix + "]"),
            Tenant, "id", "Order", -1, 0, 1, typeInfo, CancellationToken.None));
        exception.ShouldNotBeNull();
        (exception is JsonException or FormatException).ShouldBeTrue();
        var documentFailure = Record.Exception(() => ColdArchiveRangeDecoder.Validate(
            Encoding.UTF8.GetBytes("[" + prefix + "," + suffix + "]"), Tenant, "id", "Order", CancellationToken.None));
        documentFailure.ShouldNotBeNull();
        (documentFailure is JsonException or FormatException).ShouldBeTrue();
        materialized.ShouldBe(0);
    }

    [Theory]
    [InlineData("AQ==")]
    [InlineData("A Q==")]
    [InlineData("AQ==\\n")]
    [InlineData("\\u0041Q==")]
    [InlineData("AB==")]
    [InlineData("AQ=")]
    [InlineData("AQ==x")]
    [InlineData("")]
    public void MatchGeneratedBase64AcceptanceIncludingEscapes(string encoded)
    {
        var row = "{\"eventId\":\"e\",\"aggregateId\":\"id\",\"aggregateType\":\"Order\",\"eventType\":\"Created\",\"version\":9,\"eventData\":\"" + encoded + "\"}";
        var prefix = JsonSerializer.Serialize(Row(0), RangeArchiveJsonContext.Default.StoredEvent);
        var json = Encoding.UTF8.GetBytes("[" + prefix + "," + row + "]");
        var legacyFailure = Record.Exception(() => JsonSerializer.Deserialize(json, NewContext().StoredEventArray));
        var materialized = 0;
        var typeInfo = CountingTypeInfo(() => materialized++);
        var rangeFailure = Record.Exception(() => ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", -1, 0, 1,
            typeInfo, CancellationToken.None));
        (rangeFailure is null).ShouldBe(legacyFailure is null);
        var documentFailure = Record.Exception(() => ColdArchiveRangeDecoder.Validate(json, Tenant, "id", "Order", CancellationToken.None));
        (documentFailure is null).ShouldBe(legacyFailure is null);
        materialized.ShouldBe(legacyFailure is null ? 1 : 0,
            "an invalid excluded row must fail before even the valid prefix is materialized");
    }

    [Fact]
    public void MatchOmittedVersionTimestampAndPositionDefaults()
    {
        var json = "[{\"eventId\":\"e\",\"aggregateId\":\"id\",\"aggregateType\":\"Order\",\"eventType\":\"Created\",\"eventData\":\"AQ==\"}]"u8.ToArray();
        var legacy = JsonSerializer.Deserialize(json, NewContext().StoredEventArray)![0];
        var selected = ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", -1, 0, 1, NewContext().StoredEvent, CancellationToken.None)[0];
        selected.Version.ShouldBe(legacy.Version);
        selected.Timestamp.EqualsExact(legacy.Timestamp).ShouldBeTrue();
        selected.GlobalPosition.ShouldBe(legacy.GlobalPosition);
        ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", 0, 1, 1, NewContext().StoredEvent, CancellationToken.None).ShouldBeEmpty();
    }

    [Fact]
    public void PreserveOptionalDefaultsAndExactTimestampOffsets()
    {
        var row = Row(0) with { TenantId = null, Metadata = null, Timestamp = new DateTimeOffset(2025, 1, 1, 1, 2, 3, TimeSpan.FromHours(5)) };
        var json = JsonSerializer.SerializeToUtf8Bytes(new[] { row }, RangeArchiveJsonContext.Default.StoredEventArray);
        var result = ColdArchiveRangeDecoder.Decode(json, Tenant, "id", "Order", -1, 0, 1, NewContext().StoredEvent, CancellationToken.None);
        result[0].Timestamp.EqualsExact(row.Timestamp).ShouldBeTrue();
        result[0].TenantId.ShouldBeNull();
        result[0].Metadata.ShouldBeNull();
    }

    [Theory]
    [InlineData(-1L, long.MaxValue, 1)]
    [InlineData(-1L, 0L, 0)]
    [InlineData(1L, 1L, 1)]
    [InlineData(-2L, 0L, 2)]
    public void RejectInvalidRangesBeforeDecoding(long after, long through, int count) =>
        Should.Throw<ArgumentOutOfRangeException>(() => ColdArchiveRangeDecoder.Decode("[]"u8.ToArray(), Tenant, "id", "Order",
            after, through, count, NewContext().StoredEvent, CancellationToken.None));

    [Fact]
    public void HonorCancellationBeforeMaterialization()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Should.Throw<OperationCanceledException>(() => ColdArchiveRangeDecoder.Decode("[]"u8.ToArray(), Tenant, "id", "Order", -1, 0, 1,
            NewContext().StoredEvent, cancellation.Token));
    }

    private static RangeArchiveJsonContext NewContext() => new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    });

    private static JsonTypeInfo<StoredEvent> CountingTypeInfo(Action onDeserialized)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            TypeInfoResolver = RangeArchiveJsonContext.Default.WithAddedModifier(info =>
            {
                if (info.Type == typeof(StoredEvent)) { info.OnDeserialized = _ => onDeserialized(); }
            }),
        };
        return (JsonTypeInfo<StoredEvent>)options.GetTypeInfo(typeof(StoredEvent));
    }

    private static StoredEvent Row(long version) => new($"event-{version}", "id", "Order", "Created", new byte[256], null,
        version, DateTimeOffset.UnixEpoch) { TenantId = Tenant.TenantId, GlobalPosition = version + 1 };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StoredEvent[]))]
internal sealed partial class RangeArchiveJsonContext : JsonSerializerContext;
