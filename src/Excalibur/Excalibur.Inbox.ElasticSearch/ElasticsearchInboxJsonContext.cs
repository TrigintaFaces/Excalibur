// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Data.ElasticSearch.Internal;

namespace Excalibur.Inbox.ElasticSearch;

/// <summary>
/// Source-generated JSON metadata for the inbox entry document.
/// </summary>
/// <remarks>
/// <para>
/// The options reproduce what the client's default source serializer wrote for this document, because that is
/// what existing indices hold and what the store's queries and scripts name: camel-case property names, null
/// values omitted, numbers accepted from strings on read, and a floating-point value always written with a
/// fractional part. Changing any of them makes existing entries unreadable, and an inbox that cannot read an
/// entry cannot recognise the message it records.
/// </para>
/// <para>
/// The primitive and collection entries cover the values of the entry's free-form metadata. On a host without
/// reflection-based serialization a metadata value of any other type is refused with a
/// <see cref="NotSupportedException"/> naming it, and nothing is stored.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	UseStringEnumConverter = true,
	IncludeFields = true,
	NumberHandling = JsonNumberHandling.AllowReadingFromString,
	Converters = [typeof(FractionalDoubleConverter), typeof(FractionalSingleConverter)])]
[JsonSerializable(typeof(ElasticsearchInboxDocument))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class ElasticsearchInboxJsonContext : JsonSerializerContext;

/// <summary>
/// The serializer options the inbox entry document is written and read with.
/// </summary>
internal static class ElasticsearchInboxJson
{
	/// <summary>
	/// Gets the options built on <see cref="ElasticsearchInboxJsonContext"/>. Where reflection-based serialization
	/// is available it also resolves a type the generated metadata does not cover, so a metadata value of an
	/// application type is written as the client's default source serializer wrote it.
	/// </summary>
	internal static JsonSerializerOptions Options { get; } = Create();

	/// <summary>Gets the metadata for the inbox entry document.</summary>
	internal static JsonTypeInfo<ElasticsearchInboxDocument> Document { get; } =
		(JsonTypeInfo<ElasticsearchInboxDocument>)Options.GetTypeInfo(typeof(ElasticsearchInboxDocument));

	private static JsonSerializerOptions Create()
	{
		var options = new JsonSerializerOptions(ElasticsearchInboxJsonContext.Default.Options);

		// Tested inline, so a trimmed or ahead-of-time compiled build drops the reflection resolver altogether.
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts use the generated metadata alone.
			options.Converters.Add(new JsonStringEnumConverter());
			options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
#pragma warning restore IL2026, IL3050
		}

		return options;
	}
}
