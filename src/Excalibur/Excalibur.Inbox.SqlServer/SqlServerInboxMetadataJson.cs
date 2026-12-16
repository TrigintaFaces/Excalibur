// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;

using Excalibur.Dispatch;

namespace Excalibur.Inbox.SqlServer;

/// <summary>
/// Reads persisted inbox metadata with generated JSON metadata. Writes use the reflection serializer where
/// reflection is available, and this package's generated metadata where it is not.
/// </summary>
/// <remarks>
/// A trimmed or ahead-of-time compiled host has no reflection serializer to fall back on, so the generated
/// branch covers a fixed set of value types (string, bool, byte, short, int, long, float, double, decimal,
/// Guid, DateTime, DateTimeOffset, JsonElement and null). A value of any other type fails with the
/// serializer's own <see cref="NotSupportedException"/> naming that type; it is never converted to a string
/// or dropped.
/// </remarks>
internal static class SqlServerInboxMetadataJson
{
	internal static IDictionary<string, object> Deserialize(string? json) =>
		string.IsNullOrEmpty(json)
			? new Dictionary<string, object>(StringComparer.Ordinal)
			: JsonSerializer.Deserialize(json, SqlServerInboxJsonContext.Default.IDictionaryStringObject)
				?? new Dictionary<string, object>(StringComparer.Ordinal);

	internal static string Serialize(IDictionary<string, object> metadata)
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts take the generated branch below.
			return JsonSerializer.Serialize(metadata, EventSerializationDefaults.Canonical);
#pragma warning restore IL2026, IL3050
		}

		return SerializeGenerated(metadata);
	}

	internal static string SerializeGenerated(IDictionary<string, object> metadata) =>
		JsonSerializer.Serialize(metadata, SqlServerInboxJsonContext.Default.IDictionaryStringObject);
}
