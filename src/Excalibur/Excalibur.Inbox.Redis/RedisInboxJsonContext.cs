// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Excalibur.Inbox.Redis;

/// <summary>
/// Generated metadata for the Redis inbox's existing document representation.
/// </summary>
/// <remarks>
/// Redis uses the default serializer's PascalCase property names, included nulls, unchanged dictionary
/// keys and base64 byte arrays. Object-valued metadata requires explicit runtime type registrations;
/// undeclared application types are refused on hosts without reflection serialization.
/// </remarks>
[JsonSourceGenerationOptions(
	GenerationMode = JsonSourceGenerationMode.Metadata,
	PropertyNamingPolicy = JsonKnownNamingPolicy.Unspecified,
	DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(RedisInboxDocument))]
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
internal sealed partial class RedisInboxJsonContext : JsonSerializerContext;

/// <summary>
/// Owns the Redis document codec policy: generated reads, and generated writes when reflection is unavailable.
/// </summary>
internal static class RedisInboxJson
{
	internal static RedisInboxDocument Deserialize(string json) =>
		JsonSerializer.Deserialize(json, RedisInboxJsonContext.Default.RedisInboxDocument)
			?? throw new InvalidOperationException("Failed to deserialize inbox entry.");

	internal static string Serialize(RedisInboxDocument document)
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where reflection serialization is available; native hosts use generated metadata below.
			return JsonSerializer.Serialize(document);
#pragma warning restore IL2026, IL3050
		}

		return JsonSerializer.Serialize(document, RedisInboxJsonContext.Default.RedisInboxDocument);
	}
}
