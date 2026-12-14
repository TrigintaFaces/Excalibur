// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Inbox.ElasticSearch;

/// <summary>
/// The index the inbox store keeps its entries in: created by the store with an explicit mapping, and refused
/// when it exists with any other.
/// </summary>
/// <remarks>
/// An entry's metadata is the application's, so its names and value types are not the store's to predict. Left to
/// a dynamic mapping, the first entry to carry a metadata name fixes that name's type for the whole index, and a
/// later entry carrying another type under the same name is refused: one message decides whether an unrelated
/// one can be recorded. The mapping here stores metadata without indexing it and indexes only the fields the
/// store's own queries filter on, so no document's shape can conflict with another's.
/// </remarks>
internal static class InboxIndex
{
	// Stored whole, never indexed: the store reads it back and never searches it.
	private const string Unindexed = "metadata";

	// Every field a query of this store filters on, with the type that query needs. The lease end is a number:
	// the acquiring script stamps it in epoch milliseconds from the node's clock.
	private static readonly (string Field, string Type)[] Queried =
	[
		("status", "integer"),
		("retryCount", "integer"),
		("recoveryDisposition", "integer"),
		("lastAttemptAt", "date"),
		("processedAt", "date"),
		("leaseExpiresAt", "long"),
	];

	/// <summary>Creates the index when it does not exist, and checks its mapping when it does.</summary>
	/// <returns>
	/// <see langword="null"/> when the index is the store's own; otherwise why an existing index cannot be used.
	/// </returns>
	/// <exception cref="InvalidOperationException">Elasticsearch could not be asked, or refused to create the index.</exception>
	internal static async Task<string?> EnsureAsync(ElasticsearchClient client, string index, CancellationToken cancellationToken)
	{
		var path = "/" + Uri.EscapeDataString(index);
		var existing = await client.Transport.RequestAsync<BytesResponse>(HttpMethod.GET, path + "/_mapping", cancellationToken)
			.ConfigureAwait(false);

		if (existing.ApiCallDetails.HttpStatusCode == 404)
		{
			var created = await client.Transport.RequestAsync<BytesResponse>(
				HttpMethod.PUT, path, PostData.ReadOnlyMemory(CreateBody()), cancellationToken).ConfigureAwait(false);
			if (created.ApiCallDetails.HasSuccessfulStatusCode)
			{
				return null;
			}

			// Another instance may have created it between the two requests; what it created is then checked.
			existing = await client.Transport.RequestAsync<BytesResponse>(HttpMethod.GET, path + "/_mapping", cancellationToken)
				.ConfigureAwait(false);
			if (!existing.ApiCallDetails.HasSuccessfulStatusCode)
			{
				throw new InvalidOperationException(
					$"Failed to create inbox index '{index}': {created.ApiCallDetails.DebugInformation}");
			}
		}

		if (!existing.ApiCallDetails.HasSuccessfulStatusCode || existing.Body is not { Length: > 0 })
		{
			throw new InvalidOperationException(
				$"Failed to read the mapping of inbox index '{index}': {existing.ApiCallDetails.DebugInformation}");
		}

		var problems = Problems(existing.Body);
		return problems.Count == 0
			? null
			: $"Elasticsearch index '{index}' cannot be used by the inbox store: {string.Join("; ", problems)}. The store "
				+ "keeps entry metadata unindexed and maps only the fields it queries, so that one message's metadata "
				+ "values can never prevent another message from being recorded. Nothing is read from or written to "
				+ "this index until it has the store's mapping. To keep the record of processed messages, create a new "
				+ "index with the mapping in the Excalibur.Inbox.ElasticSearch README, reindex into it, and point "
				+ "IndexName at it. Otherwise delete the index and let the store recreate it at start-up: deleting it "
				+ "deletes the record of which messages were processed, so a message processed before the deletion "
				+ "and delivered again after it is processed again.";
	}

	// The request that creates the index: the mapping the store requires, and nothing else.
	internal static ReadOnlyMemory<byte> CreateBody()
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writer.WriteStartObject("mappings");
			writer.WriteBoolean("dynamic", false);
			writer.WriteStartObject("properties");
			foreach (var (field, type) in Queried)
			{
				writer.WriteStartObject(field);
				writer.WriteString("type", type);
				writer.WriteEndObject();
			}

			writer.WriteStartObject(Unindexed);
			writer.WriteString("type", "object");
			writer.WriteBoolean("enabled", false);
			writer.WriteEndObject();
			writer.WriteEndObject();
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		return buffer.WrittenMemory;
	}

	// The name may be an alias over several indices; every one of them must carry the mapping.
	private static List<string> Problems(ReadOnlyMemory<byte> mappingResponse)
	{
		var problems = new List<string>();
		using var document = JsonDocument.Parse(mappingResponse);
		foreach (var index in document.RootElement.EnumerateObject())
		{
			var mappings = index.Value.TryGetProperty("mappings", out var found) ? found : default;
			var properties = mappings.ValueKind == JsonValueKind.Object && mappings.TryGetProperty("properties", out var declared)
				? declared
				: default;

			if (mappings.ValueKind != JsonValueKind.Object || !mappings.TryGetProperty("dynamic", out var dynamic)
				|| !string.Equals(dynamic.ToString(), "false", StringComparison.OrdinalIgnoreCase))
			{
				problems.Add("its mapping is dynamic, so every field of every entry is indexed");
			}

			if (!TryGetField(properties, Unindexed, out var unindexed)
				|| !unindexed.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False)
			{
				problems.Add($"'{Unindexed}' is not mapped as an object that is stored without being indexed");
			}

			foreach (var (field, type) in Queried)
			{
				if (!TryGetField(properties, field, out var mapped) || !mapped.TryGetProperty("type", out var actual)
					|| actual.GetString() != type)
				{
					problems.Add($"'{field}' is not mapped as {type}");
				}
			}
		}

		return problems;
	}

	private static bool TryGetField(JsonElement properties, string field, out JsonElement mapped)
	{
		mapped = default;
		return properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(field, out mapped)
			&& mapped.ValueKind == JsonValueKind.Object;
	}
}
