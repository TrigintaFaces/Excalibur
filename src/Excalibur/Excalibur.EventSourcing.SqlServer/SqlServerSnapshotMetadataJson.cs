// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Excalibur.EventSourcing.SqlServer;

/// <summary>
/// Writes snapshot metadata as JSON: through the reflection serializer where reflection is available, and
/// through generated metadata where it is not.
/// </summary>
/// <remarks>
/// A trimmed or ahead-of-time compiled host has no reflection serializer to fall back on, so the generated
/// branch covers the value types this package declares (string, bool, byte, short, int, long, float, double,
/// decimal, Guid, DateTime, DateTimeOffset, JsonElement and null) plus whatever the host's own resolver
/// describes. A value of any other type fails with the serializer's own <see cref="NotSupportedException"/>
/// naming that type; it is never converted to a string or dropped.
/// </remarks>
internal static class SqlServerSnapshotMetadataJson
{
	internal static byte[] Serialize(IDictionary<string, object> metadata, IJsonTypeInfoResolver? resolver)
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts take the generated branch below.
			return JsonSerializer.SerializeToUtf8Bytes(metadata);
#pragma warning restore IL2026, IL3050
		}

		return SerializeGenerated(metadata, resolver);
	}

	internal static byte[] SerializeGenerated(IDictionary<string, object> metadata, IJsonTypeInfoResolver? resolver)
	{
		if (resolver is null)
		{
			return JsonSerializer.SerializeToUtf8Bytes(metadata, SqlServerSnapshotJsonContext.Default.IDictionaryStringObject);
		}

		// The host's resolver is consulted first so it can describe its own metadata value types.
		var options = new JsonSerializerOptions
		{
			TypeInfoResolver = JsonTypeInfoResolver.Combine(resolver, SqlServerSnapshotJsonContext.Default),
		};
		var typeInfo = (JsonTypeInfo<IDictionary<string, object>>)options.GetTypeInfo(typeof(IDictionary<string, object>));
		return JsonSerializer.SerializeToUtf8Bytes(metadata, typeInfo);
	}
}
