// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Microsoft.Azure.Cosmos;

namespace Excalibur.EventSourcing.CosmosDb;

public sealed partial class CosmosDbEventStore
{
    internal const string HeadDocumentId = "__excalibur_stream_head_v1__";
    internal const string ManifestDocumentId = "__excalibur_store_protocol_v1__";
    private const string ManifestPartition = "t:__excalibur_store_protocol_v1__";
    // Conditional validation writes also contend with one another. Leave room for
    // an ordinary fan-in of writers while retaining a finite uncertainty boundary.
    private const int AdmissionAttempts = 16;
    private const long MaximumExactVersion = 9_007_199_254_740_991;
    private const int MaximumAppendEvents = 99;

    // Test seam for replaying an actual earlier service response across a concurrent append.
    internal Func<ItemResponse<EventDocument>, ItemResponse<EventDocument>>? HeadReadInterceptor { get; init; }

    // The clock the admission and head-barrier retries wait on; a test substitutes a fake one.
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Waits a jittered, exponentially growing interval before retry <paramref name="retry"/> (0-based).
    /// </summary>
    /// <remarks>
    /// Contenders on one stream head (appends and head barriers) each invalidate the others' ETag. Retrying
    /// immediately keeps them in lockstep, so a polling reader can exhaust an append's attempts. Full jitter
    /// over a window of 2 ms doubling to 128 ms desynchronises them, matching the snapshot store's retry jitter.
    /// </remarks>
    private Task DelayBeforeRetryAsync(int retry, CancellationToken cancellationToken)
    {
        var window = 2 << Math.Min(retry, 6);
        return Task.Delay(TimeSpan.FromMilliseconds(System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, window + 1)), TimeProvider, cancellationToken);
    }

    private async Task InitializeAdmissionProtocolAsync(bool created, CancellationToken cancellationToken)
    {
        var account = await _cosmosClient.ReadAccountAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (account.WritableRegions.Take(2).Count() != 1)
        {
            throw new InvalidOperationException("Cosmos event sourcing requires exactly one reported writable region. Quiesce all writers before changing account topology.");
        }

        var container = await _container!.ReadContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!string.Equals(container.Resource.PartitionKeyPath, "/streamId", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The Cosmos events container must be partitioned by exactly /streamId.");
        }

        var partition = new Microsoft.Azure.Cosmos.PartitionKey(ManifestPartition);
        if (created)
        {
            _ = await _container.CreateItemAsync(new EventDocument
            {
                Id = ManifestDocumentId, StreamId = ManifestPartition, DocumentKind = "manifest", Version = 1, TimeToLive = -1,
            }, partition, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; attempt < AdmissionAttempts; attempt++)
        {
            try
            {
                var response = await _container.ReadItemAsync<EventDocument>(ManifestDocumentId, partition,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var manifest = response.Resource;
                if (manifest.Id != ManifestDocumentId || manifest.StreamId != ManifestPartition ||
                    manifest.DocumentKind != "manifest" || manifest.Version != 1 || manifest.TimeToLive != -1)
                {
                    throw new InvalidOperationException("The Cosmos event-store protocol manifest is invalid.");
                }
                return;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                if (attempt + 1 < AdmissionAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        throw new InvalidOperationException("The existing Cosmos container has no event-store protocol manifest. Provisioning is incomplete or the container predates this protocol. Provision a fresh container; automatic adoption is not safe.");
    }

    private async Task<ItemResponse<EventDocument>> ReadOrCreateHeadAsync(
        string streamId, string aggregateId, string aggregateType,
        Microsoft.Azure.Cosmos.PartitionKey partition, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < AdmissionAttempts; attempt++)
        {
            try
            {
                var head = await _container!.ReadItemAsync<EventDocument>(HeadDocumentId, partition,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                head = HeadReadInterceptor?.Invoke(head) ?? head;
                ValidateHead(head.Resource, streamId, aggregateId, aggregateType);
                ValidateHeadEtag(head.ETag);
                return head;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                try
                {
                    var created = await _container!.CreateItemAsync(CreateHead(streamId, aggregateId, aggregateType, -1),
                        partition, new ItemRequestOptions { EnableContentResponseOnWrite = true }, cancellationToken).ConfigureAwait(false);
                    ValidateHead(created.Resource, streamId, aggregateId, aggregateType);
                    ValidateHeadEtag(created.ETag);
                    return created;
                }
                catch (CosmosException conflict) when (conflict.StatusCode == HttpStatusCode.Conflict)
                {
                    // Another creator won. Never overwrite a head with the initial version.
                }
            }
        }
        throw new CosmosException("Stream head could not be observed after competing initialization.",
            HttpStatusCode.ServiceUnavailable, 0, string.Empty, 0);
    }

    private static EventDocument CreateHead(string streamId, string aggregateId, string aggregateType, long version) => new()
    {
        Id = HeadDocumentId, StreamId = streamId, AggregateId = aggregateId, AggregateType = aggregateType,
        DocumentKind = "head", Version = version, TimeToLive = -1,
    };

    private static void ValidateHead(EventDocument head, string streamId, string aggregateId, string aggregateType)
    {
        if (head.Id != HeadDocumentId || head.StreamId != streamId || head.AggregateId != aggregateId ||
            head.AggregateType != aggregateType || head.DocumentKind != "head" || head.TimeToLive != -1 ||
            head.Version < -1 || head.Version > MaximumExactVersion)
        {
            throw new InvalidOperationException("The Cosmos stream head identity, version or retention contract is invalid.");
        }
    }

    private static void ValidateHeadEtag(string etag)
    {
        if (string.IsNullOrWhiteSpace(etag))
        {
            throw new InvalidOperationException("A Cosmos stream head must have an ETag before conditional admission.");
        }
    }

    private async Task<CloudAppendResult> AppendAuthoritativelyAsync(string streamId, string aggregateId, string aggregateType,
        List<EventData> events, string[] eventIds, long expectedVersion,
        Microsoft.Azure.Cosmos.PartitionKey partition, CancellationToken cancellationToken)
    {
        double charge = 0;
        var rejectedConflict = false;
        for (var attempt = 0; attempt < AdmissionAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await DelayBeforeRetryAsync(attempt - 1, cancellationToken).ConfigureAwait(false);
            }

            var head = await ReadOrCreateHeadAsync(streamId, aggregateId, aggregateType, partition, cancellationToken).ConfigureAwait(false);
            charge += head.RequestCharge;
            if (head.Resource.Version != expectedVersion || rejectedConflict)
            {
                // A read may be stale. Successful conditional replacement establishes the
                // head's version at a write linearization point without advancing it.
                try
                {
                    head = await _container!.ReplaceItemAsync(CreateHead(streamId, aggregateId, aggregateType, head.Resource.Version),
                        HeadDocumentId, partition, new ItemRequestOptions { IfMatchEtag = head.ETag, EnableContentResponseOnWrite = true }, cancellationToken).ConfigureAwait(false);
                    charge += head.RequestCharge;
                    ValidateHead(head.Resource, streamId, aggregateId, aggregateType);
                    ValidateHeadEtag(head.ETag);
                }
                catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    charge += ex.RequestCharge;
                    continue;
                }
                if (head.Resource.Version == expectedVersion)
                {
                    return CloudAppendResult.CreateFailure("The atomic append was rejected without a changed stream head.", charge,
                        ClassifyAppendFailure(HttpStatusCode.Conflict));
                }
                if (head.Resource.Version > expectedVersion)
                {
                    var witness = await ReadCommittedAppendOutcomeAsync(streamId, aggregateId, aggregateType, partition,
                        expectedVersion, eventIds, cancellationToken, charge).ConfigureAwait(false);
                    if (witness is not null)
                    {
                        return witness;
                    }
                }
                return CloudAppendResult.CreateConcurrencyConflict(expectedVersion, head.Resource.Version, charge);
            }

            var retryAdmission = false;
            async Task<CloudAppendResult> WriteAsync(CancellationToken token)
            {
                var nextVersion = checked(expectedVersion + events.Count);
                var batch = _container!.CreateTransactionalBatch(partition)
                    .ReplaceItem(HeadDocumentId, CreateHead(streamId, aggregateId, aggregateType, nextVersion),
                        new TransactionalBatchItemRequestOptions { IfMatchEtag = head.ETag });
                var version = expectedVersion;
                foreach (var evt in events)
                {
                    version++;
                    batch.CreateItem(CreateEventDocument(streamId, aggregateId, aggregateType, evt, version,
                        eventIds[checked((int)(version - expectedVersion - 1))], expectedVersion, events.Count));
                }
                using var response = await batch.ExecuteAsync(token).ConfigureAwait(false);
                charge += response.RequestCharge;
                if (response.IsSuccessStatusCode)
                {
                    return CloudAppendResult.CreateSuccess(nextVersion, charge, response.Headers.Session);
                }
                if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
                {
                    retryAdmission = true;
                    rejectedConflict = response.StatusCode == HttpStatusCode.Conflict;
                    // Re-enter through a head read and conditional write. Status alone
                    // proves neither a changed version nor an earlier attempt's outcome.
                    return CloudAppendResult.CreateUnknown("Concurrent admission must be reconciled.", charge,
                        ClassifyAppendFailure(response.StatusCode));
                }
                return IsTransientStatusCode(response.StatusCode)
                    ? CloudAppendResult.CreateUnknown($"Transactional batch returned {response.StatusCode}.", charge, ClassifyAppendFailure(response.StatusCode))
                    : CloudAppendResult.CreateFailure($"Transactional batch returned {response.StatusCode}.", charge, ClassifyAppendFailure(response.StatusCode));
            }

            var result = AppendWriteInterceptor is { } intercept
                ? await intercept(WriteAsync, cancellationToken).ConfigureAwait(false)
                : await WriteAsync(cancellationToken).ConfigureAwait(false);
            if (!retryAdmission)
            {
                return result;
            }
        }
        return CloudAppendResult.CreateUnknown("Cosmos stream admission contention exceeded its bounded retry budget.", charge,
            ClassifyAppendFailure(HttpStatusCode.ServiceUnavailable));
    }

    internal static bool IsMetadataDocument(EventDocument document) =>
        document.Id is HeadDocumentId or ManifestDocumentId;
}
