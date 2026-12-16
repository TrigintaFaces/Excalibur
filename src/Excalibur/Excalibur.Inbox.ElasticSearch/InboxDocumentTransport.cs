// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Inbox.ElasticSearch;

/// <summary>
/// An inbox entry as Elasticsearch answered for it, with the concurrency tokens a conditional write names. A read
/// Elasticsearch did not answer is never one of these: it throws.
/// </summary>
/// <param name="Source">The entry, or <see langword="null"/> when Elasticsearch answered that there is none.</param>
/// <param name="SeqNo">The sequence number the document was read at.</param>
/// <param name="PrimaryTerm">The primary term the document was read at.</param>
internal readonly record struct InboxDocumentRead(ElasticsearchInboxDocument? Source, long? SeqNo, long? PrimaryTerm);

/// <summary>The outcome of a scripted update: the HTTP status, and what Elasticsearch did with the document.</summary>
/// <param name="StatusCode">The HTTP status, or <see langword="null"/> when no response arrived.</param>
/// <param name="Result">The result Elasticsearch reported (<c>created</c>, <c>updated</c> or <c>noop</c>).</param>
/// <param name="DebugInformation">The transport's account of the call, for a failure message.</param>
/// <param name="RetryCount">The count from this update's post-image, when source retrieval was requested.</param>
internal readonly record struct InboxUpsertResult(int? StatusCode, string? Result, string DebugInformation, int? RetryCount = null)
{
	/// <summary>Gets a value indicating whether Elasticsearch accepted the request.</summary>
	internal bool Success => StatusCode is >= 200 and < 300;
}

/// <summary>
/// The two inbox requests the shared document transport does not offer: a read that returns the concurrency
/// tokens, and a scripted update. Both carry the entry and the script parameters as JSON this package writes
/// itself, so what is stored and read does not depend on how the client was built or on what the trimmer kept.
/// </summary>
internal static class InboxDocumentTransport
{
	/// <summary>Reads one entry with its sequence number and primary term.</summary>
	/// <exception cref="InvalidOperationException">
	/// Elasticsearch did not answer the read. Only a 404 means there is no entry; any other failure says nothing
	/// about the message, and reporting it as absent would let a message that was processed run again.
	/// </exception>
	internal static async Task<InboxDocumentRead> GetAsync(
		ElasticsearchClient client,
		string index,
		string id,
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
			throw new InvalidOperationException($"Failed to read inbox entry '{id}': {response.ApiCallDetails.DebugInformation}");
		}

		using var body = JsonDocument.Parse(response.Body);
		var root = body.RootElement;
		if (!root.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True
			|| !root.TryGetProperty("_source", out var source) || source.ValueKind != JsonValueKind.Object)
		{
			return default;
		}

		return new InboxDocumentRead(
			source.Deserialize(ElasticsearchInboxJson.Document),
			root.TryGetProperty("_seq_no", out var seqNo) && seqNo.TryGetInt64(out var sequence) ? sequence : null,
			root.TryGetProperty("_primary_term", out var primaryTerm) && primaryTerm.TryGetInt64(out var term) ? term : null);
	}

	/// <summary>
	/// Runs <paramref name="script"/> against the entry. With an <paramref name="upsert"/> document the script
	/// runs against that document when no entry exists; without one a missing entry is reported as a 404.
	/// </summary>
	internal static async Task<InboxUpsertResult> UpdateByScriptAsync(
		ElasticsearchClient client,
		string index,
		string id,
		string script,
		Action<Utf8JsonWriter> writeParameters,
		ElasticsearchInboxDocument? upsert,
		string query,
		CancellationToken cancellationToken)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writer.WriteStartObject("script");
			writer.WriteString("source", script);
			writer.WriteStartObject("params");
			writeParameters(writer);
			writer.WriteEndObject();
			writer.WriteEndObject();
			if (upsert is not null)
			{
				writer.WriteBoolean("scripted_upsert", true);
				writer.WritePropertyName("upsert");
				JsonSerializer.Serialize(writer, upsert, ElasticsearchInboxJson.Document);
			}

			writer.WriteEndObject();
		}

		var response = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.POST,
				$"/{Uri.EscapeDataString(index)}/_update/{Uri.EscapeDataString(id)}?{query}",
				PostData.ReadOnlyMemory(buffer.WrittenMemory),
				cancellationToken)
			.ConfigureAwait(false);

		string? result = null;
		int? retryCount = null;
		if (response.ApiCallDetails.HasSuccessfulStatusCode && response.Body is { Length: > 0 })
		{
			using var body = JsonDocument.Parse(response.Body);
			result = body.RootElement.TryGetProperty("result", out var value) ? value.GetString() : null;
			if (body.RootElement.TryGetProperty("get", out var get) && get.ValueKind == JsonValueKind.Object
				&& get.TryGetProperty("_source", out var source) && source.ValueKind == JsonValueKind.Object
				&& source.TryGetProperty("retryCount", out var count) && count.ValueKind == JsonValueKind.Number
				&& count.TryGetInt32(out var currentCount))
			{
				retryCount = currentCount;
			}
		}

		return new InboxUpsertResult(response.ApiCallDetails.HttpStatusCode, result, response.ApiCallDetails.DebugInformation, retryCount);
	}
}
