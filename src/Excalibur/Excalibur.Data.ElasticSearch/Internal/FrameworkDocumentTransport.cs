// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Data.ElasticSearch.Internal;

/// <summary>The outcome of storing one document through <see cref="FrameworkDocumentTransport"/>.</summary>
internal readonly record struct DocumentWriteResult(bool Success, int? StatusCode, string? Id, string DebugInformation);

/// <summary>One item of a bulk response: which operation, on which document, with which status.</summary>
internal readonly record struct BulkItemResult(string Operation, string? Id, int Status, bool HasError);

/// <summary>The outcome of a bulk request. <see cref="Success"/> is false when the call or any item failed.</summary>
internal sealed record BulkWriteResult(bool Success, int? StatusCode, IReadOnlyList<BulkItemResult> Items, string DebugInformation);

/// <summary>One search hit: the document identifier and the document.</summary>
internal readonly record struct DocumentHit<T>(string? Id, T Source)
{
	/// <summary>Gets the sequence number of the document's last change, when the search asked for it (<c>seq_no_primary_term</c>).</summary>
	internal long? SeqNo { get; init; }

	/// <summary>Gets the primary term of the document's last change, when the search asked for it.</summary>
	internal long? PrimaryTerm { get; init; }
}

/// <summary>The outcome of a search or scroll request.</summary>
internal sealed record DocumentSearchResult<T>(bool Success, IReadOnlyList<DocumentHit<T>> Hits, string? ScrollId, string DebugInformation)
{
	/// <summary>Gets the HTTP status of the response, or <see langword="null"/> when no response arrived.</summary>
	internal int? StatusCode { get; init; }

	/// <summary>
	/// Gets the number of hits Elasticsearch returned. It can exceed the count of <see cref="Hits"/>, which leaves out
	/// a hit that carries no document.
	/// </summary>
	internal int Returned { get; init; }

	/// <summary>
	/// Gets the sort values of the last hit Elasticsearch returned, as the JSON array it sent, for a sorted search:
	/// the value to pass as <c>search_after</c> to read the next page.
	/// </summary>
	internal string? LastSort { get; init; }
}

/// <summary>
/// Stores and reads the documents this package owns as JSON it serializes itself with generated metadata,
/// for the components whose requests need more than <see cref="ManagementDocumentTransport"/> offers: bulk
/// writes, create-only writes, routing, per-request configuration, hit identifiers and scrolling.
/// </summary>
/// <remarks>
/// As with <see cref="ManagementDocumentTransport"/>, the documents never pass through the client's source
/// serializer, so what is stored does not depend on how the client was built or on what the trimmer kept. The
/// client still supplies the connection, authentication and node pool.
/// </remarks>
internal static class FrameworkDocumentTransport
{
	/// <summary>
	/// Stores one document. A <see langword="null"/> <paramref name="id"/> lets Elasticsearch assign one;
	/// <paramref name="query"/> is the raw query string (for example <c>op_type=create&amp;refresh=true</c>).
	/// </summary>
	internal static Task<DocumentWriteResult> WriteAsync<T>(
		ElasticsearchClient client,
		string index,
		string? id,
		T document,
		JsonTypeInfo<T> typeInfo,
		string? query,
		IRequestConfiguration? configuration,
		CancellationToken cancellationToken) =>
		WriteAsync(
			client,
			id is null ? $"/{Uri.EscapeDataString(index)}/_doc" : $"/{Uri.EscapeDataString(index)}/_doc/{Uri.EscapeDataString(id)}",
			id is null ? HttpMethod.POST : HttpMethod.PUT,
			document,
			typeInfo,
			query,
			configuration,
			cancellationToken);

	/// <summary>
	/// Stores one document under <paramref name="id"/> only if no document has that identifier yet, through the
	/// create endpoint. An existing document is reported as a conflict (409), never overwritten.
	/// </summary>
	internal static Task<DocumentWriteResult> CreateAsync<T>(
		ElasticsearchClient client,
		string index,
		string id,
		T document,
		JsonTypeInfo<T> typeInfo,
		string? query,
		IRequestConfiguration? configuration,
		CancellationToken cancellationToken) =>
		WriteAsync(
			client,
			$"/{Uri.EscapeDataString(index)}/_create/{Uri.EscapeDataString(id)}",
			HttpMethod.PUT,
			document,
			typeInfo,
			query,
			configuration,
			cancellationToken);

	private static async Task<DocumentWriteResult> WriteAsync<T>(
		ElasticsearchClient client,
		string path,
		HttpMethod method,
		T document,
		JsonTypeInfo<T> typeInfo,
		string? query,
		IRequestConfiguration? configuration,
		CancellationToken cancellationToken)
	{
		if (!string.IsNullOrEmpty(query))
		{
			path += "?" + query;
		}

		var response = await SendAsync(
				client,
				method,
				path,
				PostData.Bytes(JsonSerializer.SerializeToUtf8Bytes(document, typeInfo)),
				configuration,
				cancellationToken)
			.ConfigureAwait(false);

		string? storedId = null;
		if (response.ApiCallDetails.HasSuccessfulStatusCode && response.Body is { Length: > 0 })
		{
			using var body = JsonDocument.Parse(response.Body);
			storedId = body.RootElement.TryGetProperty("_id", out var value) ? value.GetString() : null;
		}

		return new DocumentWriteResult(
			response.ApiCallDetails.HasSuccessfulStatusCode,
			response.ApiCallDetails.HttpStatusCode,
			storedId,
			response.ApiCallDetails.DebugInformation);
	}

	/// <summary>
	/// Sends one bulk request of a single operation kind (<c>index</c> or <c>create</c>). A document with a
	/// <see langword="null"/> key is given an identifier by Elasticsearch.
	/// </summary>
	internal static async Task<BulkWriteResult> BulkAsync<T>(
		ElasticsearchClient client,
		string? index,
		string operation,
		IEnumerable<KeyValuePair<string?, T>> documents,
		JsonTypeInfo<T> typeInfo,
		string? routing,
		IRequestConfiguration? configuration,
		CancellationToken cancellationToken)
	{
		var buffer = new ArrayBufferWriter<byte>();
		foreach (var (id, document) in documents)
		{
			using (var action = new Utf8JsonWriter(buffer))
			{
				action.WriteStartObject();
				action.WriteStartObject(operation);
				if (id is not null)
				{
					action.WriteString("_id", id);
				}

				action.WriteEndObject();
				action.WriteEndObject();
			}

			buffer.Write("\n"u8);
			using (var source = new Utf8JsonWriter(buffer))
			{
				JsonSerializer.Serialize(source, document, typeInfo);
			}

			buffer.Write("\n"u8);
		}

		var path = index is null ? "/_bulk" : $"/{Uri.EscapeDataString(index)}/_bulk";
		if (routing is not null)
		{
			path += "?routing=" + Uri.EscapeDataString(routing);
		}

		var response = await SendAsync(client, HttpMethod.POST, path, PostData.ReadOnlyMemory(buffer.WrittenMemory), configuration, cancellationToken)
			.ConfigureAwait(false);

		var items = new List<BulkItemResult>();
		var errors = false;
		if (response.Body is { Length: > 0 } && TryParse(response.Body) is { } parsed)
		{
			using (parsed)
			{
				errors = parsed.RootElement.ValueKind == JsonValueKind.Object
					&& parsed.RootElement.TryGetProperty("errors", out var flag) && flag.ValueKind == JsonValueKind.True;
				if (parsed.RootElement.ValueKind == JsonValueKind.Object
					&& parsed.RootElement.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array)
				{
					foreach (var item in array.EnumerateArray())
					{
						foreach (var entry in item.EnumerateObject())
						{
							items.Add(new BulkItemResult(
								entry.Name,
								entry.Value.TryGetProperty("_id", out var itemId) ? itemId.GetString() : null,
								entry.Value.TryGetProperty("status", out var status) && status.TryGetInt32(out var code) ? code : 0,
								entry.Value.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null));
						}
					}
				}
			}
		}

		return new BulkWriteResult(
			response.ApiCallDetails.HasSuccessfulStatusCode && !errors,
			response.ApiCallDetails.HttpStatusCode,
			items,
			response.ApiCallDetails.DebugInformation);
	}

	/// <summary>
	/// Runs a search and returns its hits with their identifiers. A <see langword="null"/>
	/// <paramref name="index"/> searches every index; a non-null <paramref name="scroll"/> opens a scroll.
	/// </summary>
	internal static async Task<DocumentSearchResult<T>> SearchAsync<T>(
		ElasticsearchClient client,
		string? index,
		Action<Utf8JsonWriter> writeBody,
		JsonTypeInfo<T> typeInfo,
		string? scroll,
		CancellationToken cancellationToken)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writeBody(writer);
			writer.WriteEndObject();
		}

		var path = index is null ? "/_search" : $"/{Uri.EscapeDataString(index)}/_search";
		if (scroll is not null)
		{
			path += "?scroll=" + Uri.EscapeDataString(scroll);
		}

		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.POST,
				path,
				PostData.ReadOnlyMemory(buffer.WrittenMemory),
				cancellationToken)
			.ConfigureAwait(false);

		return ReadHits(response, typeInfo);
	}

	/// <summary>Fetches the next page of an open scroll.</summary>
	internal static async Task<DocumentSearchResult<T>> ScrollAsync<T>(
		ElasticsearchClient client,
		string scrollId,
		string scroll,
		JsonTypeInfo<T> typeInfo,
		CancellationToken cancellationToken)
	{
		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.POST,
				"/_search/scroll",
				PostData.ReadOnlyMemory(ScrollBody(scrollId, scroll)),
				cancellationToken)
			.ConfigureAwait(false);

		return ReadHits(response, typeInfo);
	}

	/// <summary>Releases a scroll. A failure is not reported: the scroll expires by itself.</summary>
	internal static async Task ClearScrollAsync(ElasticsearchClient client, string scrollId, CancellationToken cancellationToken) =>
		_ = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.DELETE,
				"/_search/scroll",
				PostData.ReadOnlyMemory(ScrollBody(scrollId, null)),
				cancellationToken)
			.ConfigureAwait(false);

	/// <summary>Writes <c>"query":{"match_all":{}}</c>.</summary>
	internal static void WriteMatchAll(Utf8JsonWriter writer)
	{
		writer.WriteStartObject("query");
		writer.WriteStartObject("match_all");
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	/// <summary>Writes a range clause over a date field whose bounds are date-math or ISO-8601 strings.</summary>
	internal static void WriteRangeClause(Utf8JsonWriter writer, string field, string? gte, string? lte)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("range");
		writer.WriteStartObject(field);
		if (gte is not null)
		{
			writer.WriteString("gte", gte);
		}

		if (lte is not null)
		{
			writer.WriteString("lte", lte);
		}

		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	private static Task<BytesResponse> SendAsync(
		ElasticsearchClient client,
		HttpMethod method,
		string path,
		PostData body,
		IRequestConfiguration? configuration,
		CancellationToken cancellationToken) =>
		configuration is null
			? client.Transport.RequestAsync<BytesResponse>(method, path, body, cancellationToken)
			: client.Transport.RequestAsync<BytesResponse>(method, path, body, configuration, cancellationToken);

	private static ReadOnlyMemory<byte> ScrollBody(string scrollId, string? scroll)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			if (scroll is not null)
			{
				writer.WriteString("scroll", scroll);
			}

			writer.WriteString("scroll_id", scrollId);
			writer.WriteEndObject();
		}

		return buffer.WrittenMemory;
	}

	private static DocumentSearchResult<T> ReadHits<T>(BytesResponse response, JsonTypeInfo<T> typeInfo)
	{
		if (!response.ApiCallDetails.HasSuccessfulStatusCode || response.Body is not { Length: > 0 })
		{
			return new DocumentSearchResult<T>(false, [], null, response.ApiCallDetails.DebugInformation) { StatusCode = response.ApiCallDetails.HttpStatusCode };
		}

		using var result = JsonDocument.Parse(response.Body);
		var hits = new List<DocumentHit<T>>();
		var returned = 0;
		string? lastSort = null;
		if (result.RootElement.TryGetProperty("hits", out var outer) && outer.TryGetProperty("hits", out var array)
			&& array.ValueKind == JsonValueKind.Array)
		{
			foreach (var hit in array.EnumerateArray())
			{
				returned++;
				lastSort = hit.TryGetProperty("sort", out var sort) && sort.ValueKind == JsonValueKind.Array ? sort.GetRawText() : null;
				if (hit.TryGetProperty("_source", out var source) && source.ValueKind == JsonValueKind.Object
					&& source.Deserialize(typeInfo) is { } document)
				{
					hits.Add(new DocumentHit<T>(hit.TryGetProperty("_id", out var id) ? id.GetString() : null, document)
					{
						SeqNo = hit.TryGetProperty("_seq_no", out var sequence) && sequence.TryGetInt64(out var sequenceValue) ? sequenceValue : null,
						PrimaryTerm = hit.TryGetProperty("_primary_term", out var term) && term.TryGetInt64(out var termValue) ? termValue : null,
					});
				}
			}
		}

		return new DocumentSearchResult<T>(
			true,
			hits,
			result.RootElement.TryGetProperty("_scroll_id", out var scrollId) ? scrollId.GetString() : null,
			response.ApiCallDetails.DebugInformation)
		{
			StatusCode = response.ApiCallDetails.HttpStatusCode,
			Returned = returned,
			LastSort = lastSort,
		};
	}

	private static JsonDocument? TryParse(byte[] body)
	{
		try
		{
			return JsonDocument.Parse(body);
		}
		catch (JsonException)
		{
			return null;
		}
	}
}
