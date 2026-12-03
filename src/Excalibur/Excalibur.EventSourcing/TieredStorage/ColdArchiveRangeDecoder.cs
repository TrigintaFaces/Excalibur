// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.TieredStorage;

/// <summary>Validates a complete archive before materializing only a requested version interval.</summary>
/// <remarks>
/// The caller owns the decoded JSON buffer and must keep it stable until this synchronous call returns.
/// This bounds materialized events, not the JSON buffer, scan cost or whole-archive identity sets.
/// Gzip integrity, storage revision and migration-baseline validation remain the caller's responsibility.
/// Blank event identities/types are malformed, as in the shared whole-list and migration validators.
/// </remarks>
internal static class ColdArchiveRangeDecoder
{
    internal static void ValidateRange(long afterVersion, long throughVersion, int maxCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        if (throughVersion <= afterVersion || throughVersion - (afterVersion + 1) >= maxCount)
        { throw new ArgumentOutOfRangeException(nameof(throughVersion), "The nonempty interval must fit the row bound."); }
    }

    internal static IReadOnlyList<StoredEvent> Decode(ReadOnlyMemory<byte> json, KeyedTenantPartition tenant,
        string aggregateId, string aggregateType, long afterVersion, long throughVersion, int maxCount,
        JsonTypeInfo<StoredEvent> eventTypeInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(eventTypeInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        if (throughVersion <= afterVersion || throughVersion - (afterVersion + 1) >= maxCount)
        {
            throw new ArgumentOutOfRangeException(nameof(throughVersion), "The nonempty interval must fit the row bound.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var reader = new Utf8JsonReader(json.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("An archive must contain an event array.");
        }
        var versions = new HashSet<long>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var selected = new List<RowSlice>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = checked((int)reader.TokenStartIndex);
            var version = ValidateRow(ref reader, tenant, aggregateId, aggregateType, ids).Version;
            if (!versions.Add(version)) { throw new InvalidDataException("The archive contains duplicate versions."); }
            if (version > afterVersion && version <= throughVersion)
            {
                if (selected.Count == maxCount) { throw new InvalidDataException("The archive exceeds the requested row bound."); }
                selected.Add(new RowSlice(version, start, checked((int)reader.BytesConsumed - start)));
            }
        }
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read())
        {
            throw new JsonException("The archive array is incomplete or followed by another value.");
        }
        selected.Sort(static (left, right) => left.Version.CompareTo(right.Version));
        var events = new List<StoredEvent>(selected.Count);
        foreach (var row in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = JsonSerializer.Deserialize(json.Span.Slice(row.Start, row.Length), eventTypeInfo)
                ?? throw new JsonException("An archived event cannot be null.");
            if (item.Version != row.Version) { throw new InvalidDataException("Archive decoding changed the selected version."); }
            events.Add(item);
        }
        ColdArchiveBatch.ValidateStream(events, tenant, aggregateId, aggregateType);
        cancellationToken.ThrowIfCancellationRequested();
        return events;
    }

    private static RowDescriptor ValidateRow(ref Utf8JsonReader reader, KeyedTenantPartition tenant, string aggregateId,
        string aggregateType, HashSet<string> ids)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { throw new JsonException("An archived event must be an object."); }
        var seen = Field.None;
        long version = 0; // Same omitted constructor-parameter default as the existing generated decoder.
        string? eventId = null;
        var hasPayload = false;
        var descriptor = new RowDescriptor();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { throw new JsonException("Expected an event property."); }
            var field = IdentifyField(ref reader);
            if ((seen & field) != 0) { throw new JsonException("Duplicate archive event property."); }
            seen |= field;
            if (!reader.Read()) { throw new JsonException("Missing archive property value."); }
            switch (field)
            {
                case Field.EventId:
                    eventId = reader.GetString();
                    descriptor.EventId = eventId;
                    if (string.IsNullOrWhiteSpace(eventId)) { throw new InvalidDataException("Missing archived event identity."); }
                    break;
                case Field.AggregateId:
                    RequireIdentity(reader.GetString(), aggregateId);
                    break;
                case Field.AggregateType:
                    RequireIdentity(reader.GetString(), aggregateType);
                    break;
                case Field.EventType:
                    var eventType = reader.GetString();
                    descriptor.EventType = eventType;
                    if (string.IsNullOrWhiteSpace(eventType) || ErasedEventMarker.IsErased(eventType))
                    { throw new InvalidDataException("An archive must contain a live event type."); }
                    break;
                case Field.TenantId:
                    var recordedTenant = reader.GetString();
                    descriptor.TenantId = recordedTenant;
                    if (recordedTenant is not null) { RequireIdentity(recordedTenant, tenant.TenantId); }
                    break;
                case Field.EventData:
                    hasPayload = ValidateBytes(ref reader);
                    descriptor.Payload = TokenSlice(ref reader);
                    break;
                case Field.Metadata:
                    _ = ValidateBytes(ref reader);
                    descriptor.Metadata = reader.TokenType == JsonTokenType.Null ? null : TokenSlice(ref reader);
                    break;
                case Field.Version:
                    version = reader.GetInt64();
                    ArgumentOutOfRangeException.ThrowIfNegative(version);
                    break;
                case Field.GlobalPosition:
                    // Null is written for a store that allocates no position; 0 is the older encoding of the same.
                    descriptor.GlobalPosition = reader.TokenType == JsonTokenType.Null ? 0 : reader.GetInt64();
                    ArgumentOutOfRangeException.ThrowIfNegative(descriptor.GlobalPosition);
                    break;
                case Field.Timestamp:
                    descriptor.Timestamp = reader.GetDateTimeOffset();
                    break;
                case Field.ArchivedAt:
                    if (reader.TokenType != JsonTokenType.Null) { descriptor.ArchivedAt = reader.GetDateTimeOffset(); }
                    break;
                default:
                    throw new JsonException("Unsupported archive property.");
            }
        }
        const Field required = Field.EventId | Field.AggregateId | Field.AggregateType | Field.EventType | Field.EventData;
        if (reader.TokenType != JsonTokenType.EndObject || (seen & required) != required || !hasPayload
            || eventId is null || !ids.Add(eventId))
        {
            throw new InvalidDataException("The archive contains an incomplete, duplicate or unresolved event.");
        }
        descriptor.Version = version;
        return descriptor;
    }

    // Offsets include the complete JSON token, including quotes and escapes.
    private static ByteSlice TokenSlice(ref Utf8JsonReader reader) =>
        new(checked((int)reader.TokenStartIndex), checked((int)(reader.BytesConsumed - reader.TokenStartIndex)));

    /// <summary>Owns a private copy and validates every row without constructing stored events.</summary>
    internal static ValidatedArchive Validate(ReadOnlyMemory<byte> json, KeyedTenantPartition tenant,
        string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
        ValidatedArchive.Create(json, tenant, aggregateId, aggregateType, cancellationToken);

    /// <summary>A validated, privately owned archive. No caller can mutate its bytes or index.</summary>
    internal sealed class ValidatedArchive
    {
        /// <summary>Owns a private copy and validates every row without constructing stored events.</summary>
        internal static ValidatedArchive Create(ReadOnlyMemory<byte> json, KeyedTenantPartition tenant,
            string aggregateId, string aggregateType, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(tenant);
            ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
            ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
            cancellationToken.ThrowIfCancellationRequested();
            var owned = json.ToArray();
            var reader = new Utf8JsonReader(owned);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            { throw new JsonException("An archive must contain an event array."); }
            var rows = new Dictionary<long, RowDescriptor>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var start = checked((int)reader.TokenStartIndex);
                var row = ValidateRow(ref reader, tenant, aggregateId, aggregateType, ids);
                row.Json = new ByteSlice(start, checked((int)reader.BytesConsumed - start));
                if (!rows.TryAdd(row.Version, row)) { throw new InvalidDataException("The archive contains duplicate versions."); }
            }
            if (reader.TokenType != JsonTokenType.EndArray || reader.Read())
            { throw new JsonException("The archive array is incomplete or followed by another value."); }
            cancellationToken.ThrowIfCancellationRequested();
            return new ValidatedArchive(owned, tenant, aggregateId, aggregateType, rows);
        }

        private readonly byte[] _json;
        private readonly KeyedTenantPartition _tenant;
        private readonly string _aggregateId;
        private readonly string _aggregateType;
        private readonly Dictionary<long, RowDescriptor> _rows;

        private ValidatedArchive(byte[] json, KeyedTenantPartition tenant, string aggregateId,
            string aggregateType, Dictionary<long, RowDescriptor> rows)
        {
            _json = json;
            _tenant = tenant;
            _aggregateId = aggregateId;
            _aggregateType = aggregateType;
            _rows = rows;
        }

        internal IReadOnlyList<StoredEvent> ReadRange(long afterVersion, long throughVersion, int maxCount,
            JsonTypeInfo<StoredEvent> eventTypeInfo, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(eventTypeInfo);
            ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
            if (throughVersion <= afterVersion || throughVersion - (afterVersion + 1) >= maxCount)
            { throw new ArgumentOutOfRangeException(nameof(throughVersion)); }
            cancellationToken.ThrowIfCancellationRequested();
            var selected = _rows.Values.Where(row => row.Version > afterVersion && row.Version <= throughVersion)
                .OrderBy(row => row.Version);
            var result = new List<StoredEvent>();
            foreach (var row in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = JsonSerializer.Deserialize(_json.AsSpan(row.Json.Start, row.Json.Length), eventTypeInfo)
                    ?? throw new JsonException("An archived event cannot be null.");
                if (item.Version != row.Version) { throw new InvalidDataException("Archive decoding changed the selected version."); }
                result.Add(item);
            }
            ColdArchiveBatch.ValidateStream(result, _tenant, _aggregateId, _aggregateType);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        /// <remarks>Byte comparison temporarily allocates one complete source/destination field pair.</remarks>
        internal void VerifyPreservedBy(ValidatedArchive destination, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(destination);
            cancellationToken.ThrowIfCancellationRequested();
            if (_rows.Count == 0) { throw new InvalidOperationException("An empty legacy archive cannot establish migrated stream ownership."); }
            if (_tenant.TenantId != destination._tenant.TenantId || _aggregateId != destination._aggregateId
                || _aggregateType != destination._aggregateType)
            { throw new InvalidOperationException("The migration archives belong to different streams."); }
            foreach (var original in _rows.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!destination._rows.TryGetValue(original.Version, out var copied)
                    || original.EventId != copied.EventId || original.EventType != copied.EventType
                    || original.TenantId != copied.TenantId || original.GlobalPosition != copied.GlobalPosition
                    || !original.Timestamp.EqualsExact(copied.Timestamp)
                    || !SameArchiveTime(original.ArchivedAt, copied.ArchivedAt)
                    || !SameBytes(original.Payload, destination, copied.Payload)
                    || !SameBytes(original.Metadata, destination, copied.Metadata))
                { throw new InvalidOperationException("The typed archive does not preserve the complete migrated baseline."); }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private bool SameBytes(ByteSlice? left, ValidatedArchive destination, ByteSlice? right)
        {
            if (left is not { } source) { return right is null; }
            if (right is not { } target) { return false; }
            var sourceReader = new Utf8JsonReader(_json.AsSpan(source.Start, source.Length));
            var targetReader = new Utf8JsonReader(destination._json.AsSpan(target.Start, target.Length));
            _ = sourceReader.Read();
            _ = targetReader.Read();
            return sourceReader.GetBytesFromBase64().AsSpan().SequenceEqual(targetReader.GetBytesFromBase64());
        }

        private static bool SameArchiveTime(DateTimeOffset? left, DateTimeOffset? right) =>
            left is { } timestamp ? right is { } other && timestamp.EqualsExact(other) : right is null;
    }

    private readonly record struct ByteSlice(int Start, int Length);

    private struct RowDescriptor
    {
        internal long Version;
        internal long GlobalPosition;
        internal string? EventId;
        internal string? EventType;
        internal string? TenantId;
        internal DateTimeOffset Timestamp;
        internal DateTimeOffset? ArchivedAt;
        internal ByteSlice Payload;
        internal ByteSlice? Metadata;
        internal ByteSlice Json;
    }

    private static bool ValidateBytes(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return false; }
        if (reader.TokenType != JsonTokenType.String) { throw new JsonException("An archive byte field must be a base64 string."); }
        var valid = reader.ValueIsEscaped
            ? Base64.IsValid(reader.GetString().AsSpan())
            : Base64.IsValid(reader.ValueSpan);
        if (!valid) { throw new JsonException("Invalid base64 archive field."); }
        return true;
    }

    private static void RequireIdentity(string? actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        { throw new InvalidDataException("The archive contains a different stream identity."); }
    }

    private static Field IdentifyField(ref Utf8JsonReader reader)
    {
        // ValueTextEquals unescapes JSON property names, including duplicate escaped spellings.
        if (reader.ValueTextEquals("eventId"u8)) { return Field.EventId; }
        if (reader.ValueTextEquals("aggregateId"u8)) { return Field.AggregateId; }
        if (reader.ValueTextEquals("aggregateType"u8)) { return Field.AggregateType; }
        if (reader.ValueTextEquals("eventType"u8)) { return Field.EventType; }
        if (reader.ValueTextEquals("eventData"u8)) { return Field.EventData; }
        if (reader.ValueTextEquals("metadata"u8)) { return Field.Metadata; }
        if (reader.ValueTextEquals("version"u8)) { return Field.Version; }
        if (reader.ValueTextEquals("timestamp"u8)) { return Field.Timestamp; }
        if (reader.ValueTextEquals("tenantId"u8)) { return Field.TenantId; }
        if (reader.ValueTextEquals("globalPosition"u8)) { return Field.GlobalPosition; }
        if (reader.ValueTextEquals("archivedAt"u8)) { return Field.ArchivedAt; }
        throw new JsonException("Unsupported archive event property.");
    }

    private readonly record struct RowSlice(long Version, int Start, int Length);

    [Flags]
    private enum Field
    {
        None = 0, EventId = 1, AggregateId = 2, AggregateType = 4, EventType = 8, EventData = 16,
        Metadata = 32, Version = 64, Timestamp = 128, TenantId = 256, GlobalPosition = 512, ArchivedAt = 1024,
    }
}
