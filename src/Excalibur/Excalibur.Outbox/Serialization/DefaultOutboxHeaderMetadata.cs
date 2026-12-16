// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Excalibur.Outbox;

/// <summary>
/// The header metadata a store uses when the host registered none.
/// </summary>
/// <remarks>
/// Header values are written by their runtime type, so a store can only stage a message whose header
/// value types it has generated metadata for. Without a default, a host that configured nothing could
/// not stage an integration event at all. This covers the scalar types a header normally carries, plus
/// a nested object and the <see cref="JsonElement"/> a value read back from a store arrives as.
/// A host whose headers carry its own object types registers <see cref="OutboxMetadataSerialization"/>
/// explicitly and replaces this; nothing here is a reflection fallback.
/// </remarks>
internal static class DefaultOutboxHeaderMetadata
{
	/// <summary>Gets the shared default configuration. Each store still builds its own frozen options.</summary>
	internal static OutboxMetadataSerialization Serialization { get; } =
		new(static options => new DefaultOutboxHeaderJsonContext(options));
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class DefaultOutboxHeaderJsonContext : JsonSerializerContext;
