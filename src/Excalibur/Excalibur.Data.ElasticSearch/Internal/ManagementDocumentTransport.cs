// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Data.ElasticSearch.Internal;

/// <summary>
/// Stores and reads the framework's own projection-management documents as JSON this package serializes itself.
/// </summary>
/// <remarks>
/// The documents never pass through the client's source serializer. That serializer belongs to whoever built the
/// client, and one without metadata for these types writes an empty object on a trimmed or ahead-of-time compiled
/// host and reports success. Serializing here with generated metadata makes the stored document independent of
/// how the client was configured; the client still supplies the connection, authentication and node pool.
/// </remarks>
internal static class ManagementDocumentTransport
{
	internal static async Task<bool> IndexAsync<T>(
		ElasticsearchClient client,
		string index,
		string id,
		T document,
		JsonTypeInfo<T> typeInfo,
		CancellationToken cancellationToken)
	{
		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.PUT,
				$"/{Uri.EscapeDataString(index)}/_doc/{Uri.EscapeDataString(id)}",
				PostData.Bytes(JsonSerializer.SerializeToUtf8Bytes(document, typeInfo)),
				cancellationToken)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode;
	}

	internal static async Task<T?> GetAsync<T>(
		ElasticsearchClient client,
		string index,
		string id,
		JsonTypeInfo<T> typeInfo,
		CancellationToken cancellationToken)
		where T : class
	{
		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.GET,
				$"/{Uri.EscapeDataString(index)}/_source/{Uri.EscapeDataString(id)}",
				cancellationToken)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode && response.Body is { Length: > 0 }
			? JsonSerializer.Deserialize(response.Body, typeInfo)
			: null;
	}

	/// <summary>Runs a search and returns the matching documents, or <see langword="null"/> when the search failed.</summary>
	internal static async Task<IReadOnlyList<T>?> SearchAsync<T>(
		ElasticsearchClient client,
		string index,
		Action<Utf8JsonWriter> writeBody,
		JsonTypeInfo<T> typeInfo,
		CancellationToken cancellationToken)
	{
		using var result = await SearchAsync(client, index, writeBody, cancellationToken).ConfigureAwait(false);
		if (result is null)
		{
			return null;
		}

		var documents = new List<T>();
		foreach (var hit in Hits(result))
		{
			if (hit.TryGetProperty("_source", out var source) && source.ValueKind == JsonValueKind.Object
				&& source.Deserialize(typeInfo) is { } document)
			{
				documents.Add(document);
			}
		}

		return documents;
	}

	internal static void WriteTermQuery(Utf8JsonWriter writer, string field, string value)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("term");
		writer.WriteString(field, value);
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	internal static void WriteDateRangeQuery(Utf8JsonWriter writer, string field, DateTime? from, DateTime? to)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("range");
		writer.WriteStartObject(field);
		if (from.HasValue)
		{
			writer.WriteString("gte", new DateTimeOffset(from.Value));
		}

		if (to.HasValue)
		{
			writer.WriteString("lte", new DateTimeOffset(to.Value));
		}

		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	internal static void WriteSort(Utf8JsonWriter writer, string field, bool descending)
	{
		writer.WriteStartArray("sort");
		writer.WriteStartObject();
		writer.WriteString(field, descending ? "desc" : "asc");
		writer.WriteEndObject();
		writer.WriteEndArray();
	}

	private static IEnumerable<JsonElement> Hits(JsonDocument result) =>
		result.RootElement.TryGetProperty("hits", out var outer) && outer.TryGetProperty("hits", out var hits)
			&& hits.ValueKind == JsonValueKind.Array
			? hits.EnumerateArray()
			: [];

	private static async Task<JsonDocument?> SearchAsync(
		ElasticsearchClient client,
		string index,
		Action<Utf8JsonWriter> writeBody,
		CancellationToken cancellationToken)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writeBody(writer);
			writer.WriteEndObject();
		}

		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.POST,
				$"/{Uri.EscapeDataString(index)}/_search",
				PostData.ReadOnlyMemory(buffer.WrittenMemory),
				cancellationToken)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode && response.Body is { Length: > 0 }
			? JsonDocument.Parse(response.Body)
			: null;
	}
}
