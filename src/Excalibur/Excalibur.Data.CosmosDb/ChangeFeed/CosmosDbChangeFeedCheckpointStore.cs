// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Text.Json.Serialization;

using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Azure.Cosmos;

namespace Excalibur.Data.CosmosDb;

/// <summary>
/// Durable <see cref="IChangeFeedCheckpointStore"/> that persists change-feed continuation tokens as
/// documents in a Cosmos DB container, so a subscription resumes across process restarts.
/// </summary>
/// <remarks>
/// <para>
/// One document per subscription (id = subscription id, partition key path <c>/subscriptionId</c>),
/// advanced by compare-and-set after each processed batch and read on start. Mirrors the persistence pattern of
/// <c>CosmosDbCdcStateStore</c>. Register this in place of the default
/// <see cref="InMemoryChangeFeedCheckpointStore"/> to get durable continuation.
/// </para>
/// <para>
/// The caller supplies the target <see cref="Container"/> (a dedicated checkpoints container or a shared
/// one with the <c>/subscriptionId</c> partition key path); this type does not create the container.
/// </para>
/// </remarks>
internal sealed class CosmosDbChangeFeedCheckpointStore : IChangeFeedCheckpointStore
{
    private readonly Container _container;

    /// <summary>
    /// Initializes a new instance of the <see cref="CosmosDbChangeFeedCheckpointStore"/> class.
    /// </summary>
    /// <param name="container">The Cosmos DB container that stores checkpoint documents.</param>
    public CosmosDbChangeFeedCheckpointStore(Container container)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
    }

    /// <inheritdoc />
    public async Task<string?> LoadAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(subscriptionId);

        try
        {
            var response = await _container.ReadItemAsync<CheckpointDocument>(
                subscriptionId,
                new PartitionKey(subscriptionId),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // Returned exactly as stored: "no checkpoint" is the absent document and nothing else.
            return response.Resource?.ContinuationToken;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No checkpoint persisted yet — start from the configured position.
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The comparison and the write are made one step by Cosmos DB optimistic concurrency, never by state
    /// held in this process, so a second instance supersedes correctly from a cold start. A first
    /// checkpoint is a create, which the service refuses when a document already exists. A later one reads
    /// the document, verifies that it holds the expected token, and replaces it on condition that its
    /// ETag is still the one that was read; any writer in between changes the ETag and the replace is
    /// refused.
    /// </remarks>
    public async Task<CheckpointAdvanceOutcome> AdvanceAsync(
        string subscriptionId,
        string? expectedContinuationToken,
        string newContinuationToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(subscriptionId);
        ArgumentException.ThrowIfNullOrEmpty(newContinuationToken);
        if (expectedContinuationToken is { Length: 0 })
        {
            throw new ArgumentException(
                "An empty expected continuation token is not valid: pass null when no checkpoint is stored.",
                nameof(expectedContinuationToken));
        }

        var partitionKey = new PartitionKey(subscriptionId);
        var document = new CheckpointDocument
        {
            Id = subscriptionId,
            SubscriptionId = subscriptionId,
            ContinuationToken = newContinuationToken,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        try
        {
            if (expectedContinuationToken is null)
            {
                _ = await _container.CreateItemAsync(document, partitionKey, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return CheckpointAdvanceOutcome.Advanced;
            }

            var stored = await _container.ReadItemAsync<CheckpointDocument>(
                subscriptionId,
                partitionKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!string.Equals(stored.Resource?.ContinuationToken, expectedContinuationToken, StringComparison.Ordinal))
            {
                return CheckpointAdvanceOutcome.Superseded;
            }

            _ = await _container.ReplaceItemAsync(
                document,
                subscriptionId,
                partitionKey,
                new ItemRequestOptions { IfMatchEtag = stored.ETag },
                cancellationToken).ConfigureAwait(false);
            return CheckpointAdvanceOutcome.Advanced;
        }
        catch (CosmosException ex) when (
            ex.StatusCode is HttpStatusCode.Conflict             // create: a checkpoint already exists
                or HttpStatusCode.PreconditionFailed             // replace: the document changed after it was read
            || (ex.StatusCode == HttpStatusCode.NotFound         // an expected checkpoint is not there; on a
                && expectedContinuationToken is not null))       // create, 404 is a missing container and is thrown
        {
            return CheckpointAdvanceOutcome.Superseded;
        }
    }

    /// <summary>
    /// Internal document structure for a persisted change-feed checkpoint. Every property carries BOTH a
    /// <see cref="JsonPropertyNameAttribute"/> (System.Text.Json) and a
    /// <see cref="Newtonsoft.Json.JsonPropertyAttribute"/> with the same lowercase name, so the document
    /// serializes deterministically regardless of the DI-supplied <see cref="CosmosClient"/>'s serializer.
    /// This is load-bearing: the Cosmos SDK v3 <b>default serializer is Newtonsoft</b> (System.Text.Json is
    /// opt-in), which ignores STJ attributes — so an STJ-only annotation would emit PascalCase
    /// <c>"Id"</c>/<c>"SubscriptionId"</c>, leaving the Cosmos-required system key <c>id</c> absent and the
    /// document's partition-key field mismatched against the <c>/subscriptionId</c> path. The result is a
    /// point-read that never finds the checkpoint, so continuation silently resumes from the beginning every
 /// restart (durable continuation inert). /.
    /// </summary>
    private sealed class CheckpointDocument
    {
        /// <summary>Gets or sets the document id (matches the subscription id; Cosmos-required lowercase <c>id</c>).</summary>
        [JsonPropertyName("id")]
        [Newtonsoft.Json.JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>Gets or sets the subscription id (partition key, path <c>/subscriptionId</c>).</summary>
        [JsonPropertyName("subscriptionId")]
        [Newtonsoft.Json.JsonProperty("subscriptionId")]
        public string SubscriptionId { get; set; } = string.Empty;

        /// <summary>Gets or sets the persisted change-feed continuation token.</summary>
        [JsonPropertyName("continuationToken")]
        [Newtonsoft.Json.JsonProperty("continuationToken")]
        public string ContinuationToken { get; set; } = string.Empty;

        /// <summary>Gets or sets when this checkpoint was last updated.</summary>
        [JsonPropertyName("updatedAt")]
        [Newtonsoft.Json.JsonProperty("updatedAt")]
        public DateTimeOffset UpdatedAt { get; set; }
    }
}
