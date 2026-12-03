// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Excalibur.Data.MongoDB.Snapshots;

/// <summary>
/// Writes snapshot metadata as JSON through the reflection serializer where reflection is available and
/// through this package's generated metadata where it is not, and reads it back without reflection.
/// </summary>
/// <remarks>
/// A trimmed or ahead-of-time compiled host has no reflection serializer to fall back on, so the generated
/// branch covers a fixed set of value types (string, bool, byte, short, int, long, float, double, decimal,
/// Guid, DateTime, DateTimeOffset, JsonElement and null). A value of any other type fails with the
/// serializer's own <see cref="NotSupportedException"/> naming that type; it is never converted to a string
/// or dropped.
/// </remarks>
internal static class MongoDbSnapshotMetadataJson
{
	internal static byte[] Serialize(IDictionary<string, object> metadata)
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts take the generated branch below.
			return JsonSerializer.SerializeToUtf8Bytes(metadata);
#pragma warning restore IL2026, IL3050
		}

		return SerializeGenerated(metadata);
	}

	internal static byte[] SerializeGenerated(IDictionary<string, object> metadata) =>
		JsonSerializer.SerializeToUtf8Bytes(metadata, MongoDbSnapshotJsonContext.Default.IDictionaryStringObject);

	/// <summary>
	/// Reads stored metadata back through generated metadata, inferring CLR primitives from the JSON: a
	/// string, an int, long or double for a number, a bool, and a <see cref="JsonElement"/> for an object
	/// or array.
	/// </summary>
	internal static IDictionary<string, object>? Deserialize(byte[] stored)
	{
		var raw = JsonSerializer.Deserialize(stored, MongoDbSnapshotJsonContext.Default.DictionaryStringJsonElement);
		if (raw is null)
		{
			return null;
		}

		var result = new Dictionary<string, object>(raw.Count);
		foreach (var (key, element) in raw)
		{
			result[key] = element.ValueKind switch
			{
				JsonValueKind.String => element.GetString()!,
				JsonValueKind.Number when element.TryGetInt32(out var number) => number,
				JsonValueKind.Number when element.TryGetInt64(out var number) => number,
				JsonValueKind.Number => element.GetDouble(),
				JsonValueKind.True => true,
				JsonValueKind.False => false,
				JsonValueKind.Null or JsonValueKind.Undefined => null!,
				_ => element.Clone(),
			};
		}

		return result;
	}
}
