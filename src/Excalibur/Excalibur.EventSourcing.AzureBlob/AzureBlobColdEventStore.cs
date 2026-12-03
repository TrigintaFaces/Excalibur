// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Polly;
using Polly.Retry;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

using Microsoft.Extensions.Logging;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.TieredStorage;

namespace Excalibur.EventSourcing.AzureBlob;

/// <summary>
/// Azure Blob Storage implementation of <see cref="IColdEventStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Events are stored as gzip-compressed JSON blobs. The default legacy naming convention is
/// <c>{tenantSegment}/{aggregateSegment}.json.gz</c>, relative to the configured
/// container. Both segments are Base64Url-encoded, so neither appears verbatim: write lifecycle rules and
/// access policies against the encoded form, never against a raw tenant or aggregate identifier. No
/// container prefix is prepended to the blob name — the container itself is the only scoping above the
/// tenant segment.
/// </para>
/// <para>
/// TypedV2 uses <see cref="ColdStorageKey.StreamPath"/> and separates aggregate types. It requires explicit
/// namespace activation and migration of occupied legacy slots under an external legacy-operation fence.
/// The layout is frozen at construction; activation does not change an existing instance's selection.
/// </para>
/// <para>
/// Subsequent writes for the same aggregate append events by reading the existing
/// blob, merging, and overwriting. For write-heavy archival scenarios, consider
/// using version-range blobs (future enhancement).
/// </para>
/// </remarks>
internal sealed class AzureBlobColdEventStore : IColdEventStore, IColdEventStoreMigration, IColdEventStoreRangeReader
{
	private const int MaxConcurrencyRetries = 5;

	/// <summary>
	/// Retries the <see cref="WriteAsync" /> read-modify-write body when the conditional upload is
	/// rejected because another writer committed first.
	/// </summary>
	/// <remarks>
	/// Built on Polly rather than a hand-rolled loop. The delegate re-reads the blob on every attempt, so
	/// re-invoking it IS the compare-and-swap retry -- each attempt works against the now-current ETag
	/// rather than replaying a stale one. No backoff: the loop this replaced retried immediately, and a
	/// delay here only widens the window for another writer to win again.
	/// <para>
	/// Both 412 and 409 are retried. A precondition failure is the ETag mismatch; a conflict is the blob
	/// having been created between the read that found none and the create that assumed none.
	/// </para>
	/// </remarks>
	private readonly ResiliencePipeline _writeRetryPipeline;

	private ResiliencePipeline BuildWriteRetryPipeline() =>
		new ResiliencePipelineBuilder()
			.AddRetry(new RetryStrategyOptions
			{
				ShouldHandle = new PredicateBuilder().Handle<RequestFailedException>(
					static ex => ex.Status is 412 or 409),
				MaxRetryAttempts = MaxConcurrencyRetries,
				Delay = TimeSpan.Zero,
				BackoffType = DelayBackoffType.Constant,
				OnRetry = args =>
				{
					_logger.LogDebug(
						"Concurrent archive detected (status {Status}); retrying (attempt {Attempt})",
						(args.Outcome.Exception as RequestFailedException)?.Status,
						args.AttemptNumber + 1);
					return default;
				},
			})
			.Build();

	private readonly BlobContainerClient _containerClient;
	private readonly ColdArchiveLayout _layout;
	private readonly AzureBlobColdArchiveMigrationStorage _migrationStorage;
	private readonly ColdArchiveMigrationCoordinator _migration;
	private readonly ILogger<AzureBlobColdEventStore> _logger;

	/// <summary>
	/// The archive JSON contract: the single canonical event serializer options, with type metadata supplied
	/// by the source-generated context so the archive path needs no runtime reflection.
	/// </summary>
	/// <remarks>
	/// The contract is SOURCED from <see cref="EventSerializationDefaults"/> rather than restated on the
	/// context, so the archive cannot drift from the format the rest of the framework reads and writes. The
	/// context supplies type metadata only.
	/// </remarks>
	internal static readonly JsonTypeInfo<List<StoredEvent>> ArchiveTypeInfo = CreateArchiveTypeInfo();

	private static JsonTypeInfo<List<StoredEvent>> CreateArchiveTypeInfo()
	{
		var options = EventSerializationDefaults.CreateCanonicalOptions();
		_ = EventSerializationDefaults.TryApplyTypeInfoResolver(options, AzureBlobColdStoreJsonContext.Default);
		return (JsonTypeInfo<List<StoredEvent>>)options.GetTypeInfo(typeof(List<StoredEvent>));
	}

	internal AzureBlobColdEventStore(
		BlobContainerClient containerClient,
		ILogger<AzureBlobColdEventStore> logger,
		ColdArchiveLayout layout = ColdArchiveLayout.Legacy)
	{
		ArgumentNullException.ThrowIfNull(containerClient);
		ArgumentNullException.ThrowIfNull(logger);
		if (!Enum.IsDefined(layout))
		{
			throw new ArgumentOutOfRangeException(nameof(layout));
		}

		_containerClient = containerClient;
		_layout = layout;
		_migrationStorage = new AzureBlobColdArchiveMigrationStorage(containerClient);
		_migration = new ColdArchiveMigrationCoordinator(_migrationStorage);
		_logger = logger;
		_writeRetryPipeline = BuildWriteRetryPipeline();
	}

	/// <inheritdoc />
	public Task ActivateTypedLayoutAsync(CancellationToken cancellationToken) =>
		_migration.ActivateTypedLayoutAsync(cancellationToken);

	/// <inheritdoc />
	public Task MigrateAsync(KeyedTenantPartition tenant, string aggregateId, string aggregateType,
		CancellationToken cancellationToken) =>
		_migration.MigrateAsync(tenant, aggregateId, aggregateType, cancellationToken);

	/// <inheritdoc />
	public async Task<long> WriteAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		IReadOnlyList<StoredEvent> events,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentNullException.ThrowIfNull(aggregateId);
		ArgumentException.ThrowIfNullOrEmpty(aggregateType);
		ArgumentNullException.ThrowIfNull(events);

		events = ColdArchiveBatch.Snapshot(events);

		if (events.Count == 0)
		{
			_ = await ReadArchiveAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
			return -1;
		}

		var blobClient = GetBlobClient(tenant, aggregateId, aggregateType);

		// Optimistic-concurrency read-modify-write: a concurrent archive must not silently overwrite
		// (lost update). We capture the source blob's ETag on read and write conditionally (IfMatch for an
		// update, IfNoneMatch=* for a create); a precondition failure means another writer raced us, so we
		// re-read and retry against the now-current blob.
		return await _writeRetryPipeline.ExecuteAsync(
			async ct =>
			{
				var (existingEvents, etag) = await ReadArchiveAsync(tenant, aggregateId, aggregateType, ct)
					.ConfigureAwait(false);

			// Merge by version MEMBERSHIP, not by maximum. Selecting by "version greater than the existing
			// max" silently DROPS a submitted version that falls into a gap below it — cold holding {0,1,5}
			// would discard a submitted {2,3,4} as already-present. Presence is a set question.
			var newEvents = ColdArchiveBatch.GetAdditions(tenant, aggregateId, existingEvents, events, aggregateType);
			if (newEvents.Count == 0)
			{
				_logger.LogDebug("No new events to archive for {AggregateId}; all versions already in cold storage", aggregateId);
				// Every submitted version is already present, but "present" is not "safe to delete up to":
				// the caller may delete only across a CONTIGUOUS durable prefix, so report what is actually
				// contiguous in cold rather than the submitted maximum.
				return ContiguousDurablePrefix(existingEvents);
			}

			existingEvents.AddRange(newEvents);

			// A gap-filling batch appends out of order ({1,2} + {5,6} then {3,4}), and every downstream
			// reader — including the watermark below — assumes ascending order.
			existingEvents.Sort(static (left, right) => left.Version.CompareTo(right.Version));

			// IfMatch=etag when updating an existing blob; IfNoneMatch=* (create-only) when none existed.
			var conditions = etag is { } e
				? new BlobRequestConditions { IfMatch = e }
				: new BlobRequestConditions { IfNoneMatch = ETag.All };

				// A 412 or 409 here means another writer committed between our read and our write. It
				// propagates, and the pipeline re-invokes this whole delegate so the next attempt re-reads
				// the now-current blob.
				await WriteEventsToBlobAsync(blobClient, existingEvents, conditions, ct)
					.ConfigureAwait(false);

				_logger.LogDebug(
					"Archived {NewCount} events for {AggregateId} to blob (total {TotalCount})",
					newEvents.Count, aggregateId, existingEvents.Count);

				// The conditional upload has been awaited and acknowledged, so the merged set is durable —
				// but durability is not contiguity. Report the prefix actually present, so a caller holding
				// the only other copy of a gap never deletes across it.
				return ContiguousDurablePrefix(existingEvents);
			},
			cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<StoredEvent>> ReadAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentNullException.ThrowIfNull(aggregateId);
		ArgumentException.ThrowIfNullOrEmpty(aggregateType);

		var (events, _) = await ReadArchiveAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
		ColdArchiveBatch.ValidateStream(events, tenant, aggregateId, aggregateType);
		events.Sort(static (left, right) => left.Version.CompareTo(right.Version));
		return events;
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<StoredEvent>> ReadAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		var allEvents = await ReadAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
		return allEvents.Where(e => e.Version > fromVersion).ToList();
	}

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<StoredEvent>> ReadRangeAsync(KeyedTenantPartition tenant, string aggregateId,
        string aggregateType, long afterVersion, long throughVersion, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ColdArchiveRangeDecoder.ValidateRange(afterVersion, throughVersion, maxCount);
        cancellationToken.ThrowIfCancellationRequested();
        var eventTypeInfo = (JsonTypeInfo<StoredEvent>)ArchiveTypeInfo.Options.GetTypeInfo(typeof(StoredEvent));
        if (_layout == ColdArchiveLayout.TypedV2)
        {
            var validated = await _migration.ReadValidatedTypedAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return validated is null ? [] : validated.Document.ReadRange(afterVersion, throughVersion, maxCount, eventTypeInfo, cancellationToken);
        }
        await _migration.EnsureLegacyAllowedAsync(tenant, aggregateId, cancellationToken).ConfigureAwait(false);
        var archive = await _migrationStorage.ReadAsync(_migrationStorage.GetLegacyKey(tenant, aggregateId), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (archive is null) { return []; }
        var json = await _migrationStorage.DecodeJsonAsync(archive, cancellationToken).ConfigureAwait(false);
        return ColdArchiveRangeDecoder.Decode(json, tenant, aggregateId, aggregateType, afterVersion, throughVersion,
            maxCount, eventTypeInfo, cancellationToken);
    }

	/// <inheritdoc />
	public async Task<bool> HasArchivedEventsAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		return (await ReadAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false)).Count > 0;
	}

	/// <summary>
	/// Returns the highest version <c>V</c> such that every version from zero through <c>V</c> is
	/// present in <paramref name="ascendingEvents"/>, or <c>-1</c> when no such prefix is proven.
	/// </summary>
	/// <remarks>
	/// The interface promises a <strong>contiguous</strong> durable prefix, and a maximum is not a prefix.
	/// Reporting the maximum over a set containing a gap authorizes the caller to delete hot events across
	/// that gap — destroying the only surviving copy of versions cold never stored. Scanning for the first
	/// discontinuity is what makes the returned watermark mean what the contract says it means.
	/// </remarks>
	private static long ContiguousDurablePrefix(IReadOnlyList<StoredEvent> ascendingEvents) =>
		ColdArchiveBatch.ContiguousDurablePrefix(ascendingEvents);

	private BlobClient GetBlobClient(KeyedTenantPartition tenant, string aggregateId, string aggregateType)
	{
		if (_layout == ColdArchiveLayout.TypedV2)
		{
			return _containerClient.GetBlobClient(_migrationStorage.GetTypedKey(tenant, aggregateId, aggregateType));
		}
		// BOTH components are Base64Url-encoded (injective, alphabet excludes '/' and '\'), so the blob name
		// is a function of the whole (tenant, aggregate) pair and distinct pairs cannot share a blob.
		// Encoding the aggregate term is load-bearing, not belt-and-braces: the Replace-based sanitation this
		// supersedes was many-to-one, and collapsed 'a/b', 'a\b' and 'a_b' onto ONE blob within one tenant.
		var tenantSegment = ColdStorageKey.TenantSegment(tenant);
		var aggregateSegment = ColdStorageKey.AggregateSegment(aggregateId);
		return _containerClient.GetBlobClient($"{tenantSegment}/{aggregateSegment}.json.gz");
	}

	private async Task<(List<StoredEvent> Events, ETag? ETag)> ReadArchiveAsync(
		KeyedTenantPartition tenant, string aggregateId, string aggregateType, CancellationToken cancellationToken)
	{
		ColdArchiveMigrationObject? archive;
		if (_layout == ColdArchiveLayout.TypedV2)
		{
			archive = await _migration.ReadTypedAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await _migration.EnsureLegacyAllowedAsync(tenant, aggregateId, cancellationToken).ConfigureAwait(false);
			archive = await _migrationStorage.ReadAsync(_migrationStorage.GetLegacyKey(tenant, aggregateId), cancellationToken).ConfigureAwait(false);
		}

		if (archive is null)
		{
			return ([], null);
		}

		var events = (await _migrationStorage.DecodeAsync(archive, cancellationToken).ConfigureAwait(false)).ToList();
		ColdArchiveBatch.ValidateStream(events, tenant, aggregateId, aggregateType);
		events.Sort(static (left, right) => left.Version.CompareTo(right.Version));
		return (events, new ETag(archive.Revision));
	}

	private async Task WriteEventsToBlobAsync(
		BlobClient blobClient,
		List<StoredEvent> events,
		BlobRequestConditions conditions,
		CancellationToken cancellationToken)
	{
		using var memoryStream = new MemoryStream();
		{
			await using var gzipStream = new GZipStream(memoryStream, CompressionLevel.Optimal, leaveOpen: true);
			await JsonSerializer.SerializeAsync(gzipStream, events, ArchiveTypeInfo, cancellationToken)
				.ConfigureAwait(false);
		}

		memoryStream.Position = 0;

		await blobClient.UploadAsync(
			memoryStream,
			new BlobUploadOptions
			{
				HttpHeaders = new BlobHttpHeaders
				{
					ContentType = "application/json",
					ContentEncoding = "gzip",
				},
				Conditions = conditions,
			},
			cancellationToken).ConfigureAwait(false);
	}
}
