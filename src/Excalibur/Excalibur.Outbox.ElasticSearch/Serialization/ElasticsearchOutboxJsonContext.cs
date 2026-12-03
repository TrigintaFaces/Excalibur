// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Data.ElasticSearch.Internal;

namespace Excalibur.Outbox.ElasticSearch;

/// <summary>
/// Source-generated JSON metadata for the outbox message document.
/// </summary>
/// <remarks>
/// <para>
/// The options reproduce what the client's default source serializer wrote for this document, because that is
/// what existing indices hold and what the store's queries and scripts name: camel-case property names, null
/// values omitted, numbers accepted from strings on read, and a floating-point value always written with a
/// fractional part. Changing any of them makes staged messages unreadable.
/// </para>
/// <para>
/// The primitive and collection entries cover the values of the message's free-form headers. On a host without
/// reflection-based serialization a header value of any other type needs metadata from
/// <see cref="ElasticsearchOutboxOptions.HeaderTypeInfoResolver"/>; without it the value is refused with a
/// <see cref="NotSupportedException"/> naming its type, and nothing is stored.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	UseStringEnumConverter = true,
	IncludeFields = true,
	NumberHandling = JsonNumberHandling.AllowReadingFromString,
	Converters = [typeof(FractionalDoubleConverter), typeof(FractionalSingleConverter)])]
[JsonSerializable(typeof(ElasticsearchOutboxDocument))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonDocument))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(char))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Uri))]
internal sealed partial class ElasticsearchOutboxJsonContext : JsonSerializerContext;

/// <summary>
/// The serializer metadata the outbox message document is written and read with.
/// </summary>
internal static class ElasticsearchOutboxJson
{
	/// <summary>Gets the metadata for the outbox message document, with no application header types.</summary>
	internal static JsonTypeInfo<ElasticsearchOutboxDocument> Document { get; } = Create(headerTypes: null);

	/// <summary>
	/// Builds the document metadata on <see cref="ElasticsearchOutboxJsonContext"/>. Where reflection-based
	/// serialization is available it resolves a header type the generated metadata does not cover, as the
	/// client's default source serializer did; elsewhere <paramref name="headerTypes"/> does, and a type neither
	/// covers is refused.
	/// </summary>
	internal static JsonTypeInfo<ElasticsearchOutboxDocument> Create(IJsonTypeInfoResolver? headerTypes)
	{
		var options = new JsonSerializerOptions(ElasticsearchOutboxJsonContext.Default.Options);

		// Tested inline, so a trimmed or ahead-of-time compiled build drops the reflection resolver altogether.
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts use the generated metadata alone.
			options.Converters.Add(new JsonStringEnumConverter());
			options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
#pragma warning restore IL2026, IL3050
		}
		else if (headerTypes is not null)
		{
			options.TypeInfoResolverChain.Add(headerTypes);
		}

		return (JsonTypeInfo<ElasticsearchOutboxDocument>)options.GetTypeInfo(typeof(ElasticsearchOutboxDocument));
	}
}
