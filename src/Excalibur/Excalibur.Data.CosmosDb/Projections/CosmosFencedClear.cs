// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Text.Json.Nodes;

using Microsoft.Azure.Cosmos;

namespace Excalibur.Data.CosmosDb.Projections;

/// <summary>
/// Clears one projection partition behind a rebuild fence held in a retired document of that partition.
/// </summary>
/// <remarks>
/// <para>
/// The fence is advanced first: created if absent, or replaced on its ETag when it records a token no higher
/// than the caller's. A higher recorded token refuses the clear before anything is deleted.
/// </para>
/// <para>
/// Live documents are then deleted in transactional batches. Each batch also replaces the fence on the ETag
/// this clear last wrote it with, so a batch commits only while the fence is still this clear's. A newer
/// clear that advanced the fence makes every later batch fail on the fence operation, and the clear reports
/// the refusal. A batch that committed did so before the newer clear advanced the fence, so it deleted only
/// rows that existed before that clear started.
/// </para>
/// </remarks>
internal static class CosmosFencedClear
{
	/// <summary>The reserved projection id of the fence document.</summary>
	internal const string FenceKey = "_excalibur_rebuild_fence";

	/// <summary>The metadata field holding the highest accepted fencing token.</summary>
	internal const string FenceField = "rebuildFence";

	// One fence replacement plus 99 deletes: the transactional-batch operation limit is 100.
	private const int DeletesPerBatch = 99;

	internal static async Task<bool> ClearAsync(Container container, PartitionKey partition, string fenceId,
		string metadataKey, byte[] fence, long token, Func<CancellationToken, Task<List<(string Id, string? ETag)>>> listLive,
		CancellationToken cancellationToken)
	{
		var etag = await AdvanceFenceAsync(container, partition, fenceId, metadataKey, fence, token, cancellationToken)
			.ConfigureAwait(false);
		if (etag is null)
		{
			return false;
		}

		while (true)
		{
			var live = await listLive(cancellationToken).ConfigureAwait(false);
			if (live.Count == 0)
			{
				return true;
			}

			foreach (var chunk in live.Chunk(DeletesPerBatch))
			{
				var batch = container.CreateTransactionalBatch(partition)
					.ReplaceItemStream(fenceId, new MemoryStream(fence, writable: false),
						new TransactionalBatchItemRequestOptions { IfMatchEtag = etag });
				foreach (var (id, itemEtag) in chunk)
				{
					batch = batch.DeleteItem(id, new TransactionalBatchItemRequestOptions { IfMatchEtag = itemEtag });
				}

				using var response = await batch.ExecuteAsync(cancellationToken).ConfigureAwait(false);
				if (response.IsSuccessStatusCode)
				{
					etag = response[0].ETag;
					continue;
				}

				if (response.Count > 0 && response[0].StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
				{
					// The fence moved: a newer clear owns this destination.
					return false;
				}

				if (response.StatusCode is not (HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound or HttpStatusCode.Conflict))
				{
					throw new CosmosException($"Clearing the projection partition failed: {response.ErrorMessage}",
						response.StatusCode, 0, response.ActivityId, response.RequestCharge);
				}

				// A listed document changed after it was listed; list again and continue.
				break;
			}
		}
	}

	/// <summary>Reads the token the fence document records, or <see langword="null"/> when there is none.</summary>
	internal static async Task<long?> ReadAsync(Container container, PartitionKey partition, string fenceId, string metadataKey,
		CancellationToken cancellationToken)
	{
		// A transactional batch executes on the partition's primary, so the read observes every committed clear; a plain
		// point read is served at the account's consistency level, which under session consistency need not.
		using var response = await container.CreateTransactionalBatch(partition).ReadItem(fenceId)
			.ExecuteAsync(cancellationToken).ConfigureAwait(false);
		if (response.Count > 0 && response[0].StatusCode == HttpStatusCode.NotFound)
		{
			return null;
		}

		if (!response.IsSuccessStatusCode)
		{
			throw new CosmosException($"Reading the rebuild fence failed: {response.ErrorMessage}",
				response.StatusCode, 0, response.ActivityId, response.RequestCharge);
		}

		var node = await JsonNode.ParseAsync(response[0].ResourceStream, cancellationToken: cancellationToken).ConfigureAwait(false);
		return node?[metadataKey]?[FenceField]?.GetValue<long>();
	}

	/// <summary>What a fenced write's batch did.</summary>
	internal enum FencedWrite
	{
		/// <summary>The fence and the write committed together.</summary>
		Committed,

		/// <summary>The fence records a higher token, or no fence exists; nothing was written.</summary>
		Fenced,

		/// <summary>The fence changed between its read and the batch; read it again.</summary>
		FenceMoved,

		/// <summary>The projection document's own condition refused the write.</summary>
		WriteRefused,
	}

	/// <summary>
	/// Writes one projection document in a transactional batch with a replacement of the fence on the ETag it was read
	/// with, after checking the fence records no token higher than <paramref name="token"/>.
	/// </summary>
	/// <remarks>
	/// A clear advances the fence before it deletes, so a batch that commits either precedes the advance (and the clear
	/// deletes what it wrote) or reads the advanced fence and is refused.
	/// </remarks>
	internal static async Task<FencedWrite> WriteAsync(Container container, PartitionKey partition, string fenceId,
		string metadataKey, long token, Func<TransactionalBatch, TransactionalBatch> write, CancellationToken cancellationToken)
	{
		using var current = await container.ReadItemStreamAsync(fenceId, partition, cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		// An absent fence record is the epoch-0 fence: every rebuild write presents the epoch of a clear that recorded one.
		if (current.StatusCode == HttpStatusCode.NotFound)
		{
			return FencedWrite.Fenced;
		}

		_ = current.EnsureSuccessStatusCode();
		var node = await JsonNode.ParseAsync(current.Content, cancellationToken: cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException("The rebuild fence document is empty.");
		if (node[metadataKey]?[FenceField] is not { } recorded || token < recorded.GetValue<long>())
		{
			return FencedWrite.Fenced;
		}

		foreach (var system in (string[])["_rid", "_self", "_etag", "_attachments", "_ts"])
		{
			_ = node.AsObject().Remove(system);
		}

		var body = System.Text.Encoding.UTF8.GetBytes(node.ToJsonString());
		using var response = await write(container.CreateTransactionalBatch(partition)
				.ReplaceItemStream(fenceId, new MemoryStream(body, writable: false),
					new TransactionalBatchItemRequestOptions { IfMatchEtag = current.Headers.ETag }))
			.ExecuteAsync(cancellationToken).ConfigureAwait(false);
		if (response.IsSuccessStatusCode)
		{
			return FencedWrite.Committed;
		}

		if (response.Count > 0 && response[0].StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
		{
			return FencedWrite.FenceMoved;
		}

		if (response.Count > 1 && response[1].StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound
			or HttpStatusCode.Conflict)
		{
			return FencedWrite.WriteRefused;
		}

		throw new CosmosException($"A fenced projection write failed: {response.ErrorMessage}",
			response.StatusCode, 0, response.ActivityId, response.RequestCharge);
	}

	private static async Task<string?> AdvanceFenceAsync(Container container, PartitionKey partition, string fenceId,
		string metadataKey, byte[] fence, long token, CancellationToken cancellationToken)
	{
		for (var attempt = 0; attempt < 16; attempt++)
		{
			using var current = await container.ReadItemStreamAsync(fenceId, partition, cancellationToken: cancellationToken)
				.ConfigureAwait(false);
			ResponseMessage written;
			if (current.StatusCode == HttpStatusCode.NotFound)
			{
				written = await container.CreateItemStreamAsync(new MemoryStream(fence, writable: false), partition,
					cancellationToken: cancellationToken).ConfigureAwait(false);
			}
			else
			{
				_ = current.EnsureSuccessStatusCode();
				var node = await JsonNode.ParseAsync(current.Content, cancellationToken: cancellationToken).ConfigureAwait(false);
				if (node?[metadataKey]?[FenceField] is { } recorded && token < recorded.GetValue<long>())
				{
					return null;
				}

				written = await container.ReplaceItemStreamAsync(new MemoryStream(fence, writable: false), fenceId, partition,
					new ItemRequestOptions { IfMatchEtag = current.Headers.ETag }, cancellationToken).ConfigureAwait(false);
			}

			using (written)
			{
				if (written.IsSuccessStatusCode)
				{
					return written.Headers.ETag;
				}

				if (written.StatusCode is not (HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict))
				{
					_ = written.EnsureSuccessStatusCode();
				}
			}
		}

		throw new InvalidOperationException("The rebuild fence kept changing while this clear tried to advance it.");
	}
}
