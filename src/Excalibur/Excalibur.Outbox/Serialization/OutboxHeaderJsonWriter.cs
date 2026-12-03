// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;

namespace Excalibur.Outbox;

/// <summary>
/// Writes outbound message headers as JSON: through the reflection serializer where reflection is
/// available, and through this package's generated metadata where it is not.
/// </summary>
/// <remarks>
/// A trimmed or ahead-of-time compiled host has no reflection serializer to fall back on, so the generated
/// branch covers a fixed set of value types (string, bool, byte, short, int, long, float, double, decimal,
/// Guid, DateTime, DateTimeOffset, JsonElement and null). A value of any other type fails with the
/// serializer's own <see cref="NotSupportedException"/> naming that type; it is never converted to a string
/// or dropped. A store configured with <see cref="OutboxMetadataSerialization"/> does not come through here
/// and accepts whatever the supplied resolver describes.
/// </remarks>
internal static class OutboxHeaderJsonWriter
{
	internal static string Serialize(IDictionary<string, object> headers)
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts take the generated branch below.
			return JsonSerializer.Serialize(headers, EventSerializationDefaults.Canonical);
#pragma warning restore IL2026, IL3050
		}

		return SerializeGenerated(headers);
	}

	internal static string SerializeGenerated(IDictionary<string, object> headers) =>
		JsonSerializer.Serialize(headers, OutboxHeaderWriterJsonContext.Default.IDictionaryStringObject);
}

/// <summary>
/// Source-generated JSON metadata for the outbound header dictionary.
/// </summary>
/// <remarks>
/// The generation options repeat the canonical event serialization settings (camelCase property names, null
/// properties omitted) so the generated branch stores the same bytes as the reflection-based one. Dictionary
/// keys are written verbatim under both.
/// </remarks>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IDictionary<string, object>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class OutboxHeaderWriterJsonContext : JsonSerializerContext;
