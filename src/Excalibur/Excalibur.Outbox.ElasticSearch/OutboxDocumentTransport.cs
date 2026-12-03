// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Outbox.ElasticSearch;

/// <summary>
/// An outbox message as Elasticsearch answered for it, with the concurrency tokens a conditional write names. A
/// read Elasticsearch did not answer is never one of these: it throws.
/// </summary>
/// <param name="Source">The message, or <see langword="null"/> when Elasticsearch answered that there is none.</param>
/// <param name="SeqNo">The sequence number the document was read at.</param>
/// <param name="PrimaryTerm">The primary term the document was read at.</param>
internal readonly record struct OutboxDocumentRead(ElasticsearchOutboxDocument? Source, long? SeqNo, long? PrimaryTerm);

/// <summary>One search hit: the identifier, the message, and the concurrency tokens when they were requested.</summary>
internal readonly record struct OutboxDocumentHit(string? Id, ElasticsearchOutboxDocument Source, long? SeqNo, long? PrimaryTerm);

/// <summary>The outcome of a request whose answer is a status and, for a scripted update, a result word.</summary>
/// <param name="StatusCode">The HTTP status, or <see langword="null"/> when no response arrived.</param>
/// <param name="Result">The result Elasticsearch reported (<c>updated</c> or <c>noop</c>), when it reported one.</param>
/// <param name="DebugInformation">The transport's account of the call, for a failure message.</param>
internal readonly record struct OutboxUpdateResult(int? StatusCode, string? Result, string DebugInformation)
{
	/// <summary>Gets a value indicating whether Elasticsearch accepted the request.</summary>
	internal bool Success => StatusCode is >= 200 and < 300;
}

/// <summary>
/// The outbox requests the shared document transport does not offer: a read and a search that return the
/// concurrency tokens, a scripted update, and requests answered with a single number. Every body is JSON this
/// package writes itself, so what is sent and read does not depend on how the client was built or on what the
/// trimmer kept. The client supplies the connection, authentication and node pool.
/// </summary>
internal static class OutboxDocumentTransport
{
	/// <summary>Reads one message with its sequence number and primary term.</summary>
	/// <exception cref="InvalidOperationException">
	/// Elasticsearch did not answer the read. Only a 404 means the message is not there; any other failure says
	/// nothing about the message, and reporting it as missing would let a caller act on a message it never read.
	/// </exception>
	internal static async Task<OutboxDocumentRead> GetAsync(
		ElasticsearchClient client,
		string index,
		string id,
		JsonTypeInfo<ElasticsearchOutboxDocument> typeInfo,
		CancellationToken cancellationToken)
	{
		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.GET,
				$"/{Uri.EscapeDataString(index)}/_doc/{Uri.EscapeDataString(id)}",
				cancellationToken)
			.ConfigureAwait(false);

		if (response.ApiCallDetails.HttpStatusCode == 404)
		{
			return default;
		}

		if (!response.ApiCallDetails.HasSuccessfulStatusCode || response.Body is not { Length: > 0 })
		{
			throw new InvalidOperationException($"Failed to read outbox message '{id}': {response.ApiCallDetails.DebugInformation}");
		}

		using var body = JsonDocument.Parse(response.Body);
		var root = body.RootElement;
		if (!root.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True
			|| !root.TryGetProperty("_source", out var source) || source.ValueKind != JsonValueKind.Object)
		{
			return default;
		}

		return new OutboxDocumentRead(source.Deserialize(typeInfo), Token(root, "_seq_no"), Token(root, "_primary_term"));
	}

	/// <summary>
	/// Runs a search and returns its hits. The concurrency tokens are present when the body asks for them with
	/// <c>seq_no_primary_term</c>.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// Elasticsearch did not answer the search. There is no empty result for that: a search that failed and a
	/// search that matched nothing are different observations, and an outbox whose search fails is not idle.
	/// </exception>
	internal static async Task<IReadOnlyList<OutboxDocumentHit>> SearchAsync(
		ElasticsearchClient client,
		string index,
		Action<Utf8JsonWriter> writeBody,
		JsonTypeInfo<ElasticsearchOutboxDocument> typeInfo,
		CancellationToken cancellationToken)
	{
		// Asked for whole answers only: when a shard fails or times out Elasticsearch then refuses the search
		// instead of answering with the hits of the shards that did respond, which would read as a complete batch.
		var response = await PostAsync(
			client, $"/{Uri.EscapeDataString(index)}/_search?allow_partial_search_results=false", writeBody, cancellationToken).ConfigureAwait(false);
		if (!response.ApiCallDetails.HasSuccessfulStatusCode || response.Body is not { Length: > 0 })
		{
			throw new InvalidOperationException($"Failed to search outbox index '{index}': {response.ApiCallDetails.DebugInformation}");
		}

		using var result = JsonDocument.Parse(response.Body);
		var hits = new List<OutboxDocumentHit>();
		if (result.RootElement.TryGetProperty("hits", out var outer) && outer.TryGetProperty("hits", out var array)
			&& array.ValueKind == JsonValueKind.Array)
		{
			foreach (var hit in array.EnumerateArray())
			{
				if (hit.TryGetProperty("_source", out var source) && source.ValueKind == JsonValueKind.Object
					&& source.Deserialize(typeInfo) is { } document)
				{
					hits.Add(new OutboxDocumentHit(
						hit.TryGetProperty("_id", out var id) ? id.GetString() : null,
						document,
						Token(hit, "_seq_no"),
						Token(hit, "_primary_term")));
				}
			}
		}

		return hits;
	}

	/// <summary>Runs <paramref name="script"/> against one message. A missing message is reported as a 404.</summary>
	internal static async Task<OutboxUpdateResult> UpdateByScriptAsync(
		ElasticsearchClient client,
		string index,
		string id,
		string script,
		Action<Utf8JsonWriter> writeParameters,
		string query,
		CancellationToken cancellationToken)
	{
		var response = await PostAsync(
				client,
				$"/{Uri.EscapeDataString(index)}/_update/{Uri.EscapeDataString(id)}?{query}",
				writer =>
				{
					writer.WriteStartObject("script");
					writer.WriteString("source", script);
					writer.WriteStartObject("params");
					writeParameters(writer);
					writer.WriteEndObject();
					writer.WriteEndObject();
				},
				cancellationToken)
			.ConfigureAwait(false);

		string? result = null;
		if (response.ApiCallDetails.HasSuccessfulStatusCode && response.Body is { Length: > 0 })
		{
			using var body = JsonDocument.Parse(response.Body);
			result = body.RootElement.TryGetProperty("result", out var value) ? value.GetString() : null;
		}

		return new OutboxUpdateResult(response.ApiCallDetails.HttpStatusCode, result, response.ApiCallDetails.DebugInformation);
	}

	/// <summary>Posts a request whose answer carries one number (<c>count</c>, <c>deleted</c>) and returns it.</summary>
	/// <exception cref="InvalidOperationException">
	/// Elasticsearch did not accept the request or answered without the number. Zero is an answer; a failure is not zero.
	/// </exception>
	internal static async Task<long> NumberAsync(
		ElasticsearchClient client,
		string path,
		string property,
		Action<Utf8JsonWriter> writeBody,
		CancellationToken cancellationToken)
	{
		var response = await PostAsync(client, path, writeBody, cancellationToken).ConfigureAwait(false);
		if (response.ApiCallDetails.HasSuccessfulStatusCode && response.Body is { Length: > 0 })
		{
			using var body = JsonDocument.Parse(response.Body);
			var root = body.RootElement;

			// A number computed without every shard is not the number that was asked for.
			if ((root.TryGetProperty("_shards", out var shards) && Token(shards, "failed") is > 0)
				|| (root.TryGetProperty("timed_out", out var timedOut) && timedOut.ValueKind == JsonValueKind.True)
				|| (root.TryGetProperty("failures", out var failures) && failures.ValueKind == JsonValueKind.Array && failures.GetArrayLength() > 0))
			{
				throw new InvalidOperationException(
					$"Outbox request to '{path}' did not answer in full: {System.Text.Encoding.UTF8.GetString(response.Body)}");
			}

			if (Token(root, property) is { } number)
			{
				return number;
			}
		}

		throw new InvalidOperationException($"Outbox request to '{path}' failed: {response.ApiCallDetails.DebugInformation}");
	}

	/// <summary>Makes what has been written searchable. A failure is not reported: a read is then merely as stale as it was.</summary>
	internal static async Task RefreshAsync(ElasticsearchClient client, string index, CancellationToken cancellationToken) =>
		_ = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.POST,
				$"/{Uri.EscapeDataString(index)}/_refresh",
				cancellationToken)
			.ConfigureAwait(false);

	private static Task<BytesResponse> PostAsync(
		ElasticsearchClient client,
		string path,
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

		return client.Transport.RequestAsync<BytesResponse>(
			HttpMethod.POST, path, PostData.ReadOnlyMemory(buffer.WrittenMemory), cancellationToken);
	}

	private static long? Token(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
			? number
			: null;
}
