// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;

using Excalibur.Data.ElasticSearch.Diagnostics;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Dispatch;
using Excalibur.Inbox.Observability;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Excalibur.Data.ElasticSearch.Persistence;

namespace Excalibur.Inbox.ElasticSearch;

/// <summary>
/// Elasticsearch-based implementation of <see cref="IInboxStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Uses an ES document ID composed from the tenant, message id, and handler type for atomic
/// idempotent writes via OpType.Create. The composition is injective, so distinct entries can never
/// share a document and be mistaken for duplicates of each other.
/// Payloads are stored as Base64-encoded strings.
/// </para>
/// <para>
/// The store serializes its own entry with generated metadata and sends and reads it through the client's
/// transport, so what is stored does not depend on how the client was built and is the same on a trimmed or
/// ahead-of-time compiled host. Metadata values may be strings, booleans, numbers, dates, GUIDs, JSON elements
/// and dictionaries or lists of those; on a host without reflection-based serialization any other value type is
/// refused with a <see cref="NotSupportedException"/> naming it, and nothing is stored.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Coordinator store that orchestrates inbox persistence, atomic claim, lease scripts and queries through the Elasticsearch client; high coupling is inherent and cannot be reduced without fragmenting cohesive behavior.")]
public sealed partial class ElasticsearchInboxStore : IInboxStore, IProcessingTrackingInboxStore, IClaimableInboxStore, ILeasedInboxStore, IInboxStoreAdmin
{
	/// <summary>Bounded retries for the optimistic-concurrency conditional delete in <see cref="ReleaseAsync"/>.</summary>

	/// <summary>
	/// Test-only seam: when non-null, invoked once inside <see cref="ReleaseAsync"/> in the window between
	/// the status read and the conditional delete, so a test can deterministically interleave a concurrent
	/// finalize and exercise the conditional-delete guard. Intended for test use;
	/// when the hook is null, no hook delegate is invoked.
	/// </summary>
	internal Func<CancellationToken, Task>? ReleaseRaceHookForTests { get; set; }

	private readonly ElasticsearchClient _client;
	private readonly ElasticsearchInboxOptions _options;

	/// <summary>
	/// The optimistic-concurrency attempt bound, read from configuration rather than fixed, so the
	/// exhaustion branch this store reports <see cref="InboxMarkFailedOutcome.Undecided"/> from is
	/// reachable deterministically and can therefore be asserted.
	/// </summary>
	private int ReleaseMaxRetries => _options.MaxConcurrencyRetries;

	private readonly ILogger<ElasticsearchInboxStore> _logger;

	// Set once the index has been created or its mapping checked. Read before every operation, so that nothing
	// is read from or written to an index the store has not accepted; after the first success that is one
	// field read.
	private volatile bool _indexReady;

	// The check in flight, when there is one. Callers that arrive during it wait for it instead of racing it.
	private Task? _indexCheck;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private KeyedTenantPartition CurrentTenantPartition =>
		KeyedTenantPartition.FromContext(_tenantContext);


	/// <summary>
	/// Initializes a new instance of the <see cref="ElasticsearchInboxStore"/> class.
	/// </summary>
	/// <param name="client">The Elasticsearch client.</param>
	/// <param name="options">The inbox options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public ElasticsearchInboxStore(
		ElasticsearchClient client,
		IOptions<ElasticsearchInboxOptions> options,
		ILogger<ElasticsearchInboxStore> logger,
		ITenantContext tenantContext)
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry> CreateEntryAsync(
		string messageId,
		string handlerType,
		string messageType,
		byte[] payload,
		IDictionary<string, object> metadata,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
		ArgumentNullException.ThrowIfNull(payload);
		ArgumentNullException.ThrowIfNull(metadata);

		var tenant = CurrentTenantPartition;
		var docId = ComposeDocumentId(tenant.TenantId, messageId, handlerType);
		using var activity = InboxActivitySource.StartCreateEntryActivity(messageId, handlerType);

		var entry = new InboxEntry(messageId, handlerType, messageType, payload, metadata)
		{
			TenantId = tenant.TenantId,
		};
		var doc = ToDocument(entry);

		var response = await CreateDocumentAsync(docId, doc, cancellationToken).ConfigureAwait(false);

		if (!response.Success)
		{
			// Version conflict means document already exists
			if (response.StatusCode == 409)
			{
				throw new InvalidOperationException(
					$"Inbox entry already exists for message '{messageId}' and handler '{handlerType}'.");
			}

			throw new InvalidOperationException(
				$"Failed to create inbox entry: {response.DebugInformation}");
		}

		LogCreatedEntry(messageId, handlerType);
		return entry;
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		var docId = GetDocumentId(messageId, handlerType);

		// The processed check and the write are one conditional write: the write names the version the check
		// read, so of two marks that both read an unprocessed entry exactly one lands and the other re-reads,
		// finds it processed, and reports that.
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var get = await InboxDocumentTransport.GetAsync(_client, _options.IndexName, docId, cancellationToken).ConfigureAwait(false);
			var existing = get.Source
				?? throw new InvalidOperationException(
					$"Inbox entry not found for message '{messageId}' and handler '{handlerType}'.");

			if (existing.Status == (int)InboxStatus.Processed)
			{
				throw new InvalidOperationException(
					$"Inbox entry already processed for message '{messageId}' and handler '{handlerType}'.");
			}

			existing.Status = (int)InboxStatus.Processed;
			existing.RecoveryDisposition = (int)InboxRecoveryDisposition.None;
			existing.ProcessedAt = DateTimeOffset.UtcNow;

			if (await TryWriteIfUnchangedAsync(docId, existing, get, cancellationToken).ConfigureAwait(false))
			{
				LogProcessedEntry(messageId, handlerType);
				return;
			}
		}

		throw ContendedWrite("mark as processed", messageId, handlerType);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Processed is terminal under this mark whatever the interleaving. The mark reads the entry, and its write is
	/// accepted only if the entry is still at the version that was read. A processed mark that lands between the
	/// two changes the version, so this write is refused, the entry is read again, found processed, and left alone.
	/// A read-then-unconditional-write would have put the entry back to processing from what it read earlier, and
	/// the message would have been admitted and handled again.
	/// </remarks>
	public async ValueTask MarkProcessingAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var docId = GetDocumentId(messageId, handlerType);

		// Durably persist the in-flight Processing status (and the LastAttemptAt stamp the stuck-processing
		// timeout reads) BEFORE handler execution, so a concurrent delivery observes Processing via
		// GetEntryAsync and is skipped by the at-most-once guard.
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var get = await InboxDocumentTransport.GetAsync(_client, _options.IndexName, docId, cancellationToken).ConfigureAwait(false);
			var existing = get.Source
				?? throw new InvalidOperationException(
					$"Inbox entry not found for message '{messageId}' and handler '{handlerType}'.");

			// Processed is absorbing: refuse rather than demote a finalized entry back to Processing, which
			// would re-admit the message and run the handler again.
			if (existing.Status == (int)InboxStatus.Processed)
			{
				return;
			}

			existing.Status = (int)InboxStatus.Processing;
			existing.RecoveryDisposition = (int)InboxRecoveryDisposition.None;
			existing.LastAttemptAt = DateTimeOffset.UtcNow;

			if (await TryWriteIfUnchangedAsync(docId, existing, get, cancellationToken).ConfigureAwait(false))
			{
				LogProcessingEntry(messageId, handlerType);
				return;
			}
		}

		throw ContendedWrite("mark as processing", messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var tenant = CurrentTenantPartition;
		var docId = ComposeDocumentId(tenant.TenantId, messageId, handlerType);
		var doc = new ElasticsearchInboxDocument
		{
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			Status = (int)InboxStatus.Processed,
			ProcessedAt = DateTimeOffset.UtcNow,
			ReceivedAt = DateTimeOffset.UtcNow,
			TenantId = tenant.TenantId,
		};

		var response = await CreateDocumentAsync(docId, doc, cancellationToken).ConfigureAwait(false);

		if (response.Success)
		{
			LogTryMarkProcessedSuccess(messageId, handlerType);
			return true;
		}

		// 409 = already exists = duplicate
		if (response.StatusCode == 409)
		{
			LogTryMarkProcessedDuplicate(messageId, handlerType);
			return false;
		}

		throw new InvalidOperationException(
			$"Failed to mark inbox entry: {response.DebugInformation}");
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryClaimAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var tenant = CurrentTenantPartition;
		var docId = ComposeDocumentId(tenant.TenantId, messageId, handlerType);
		// Atomic first-writer-wins claim into the NON-TERMINAL Processing state via OpType.Create: the create
		// fails with a 409 conflict on an existing doc (already claimed/processed) => not claimed. Finalized via
		// MarkProcessedAsync, removed via ReleaseAsync.
		var doc = new ElasticsearchInboxDocument
		{
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			Status = (int)InboxStatus.Processing,
			ReceivedAt = DateTimeOffset.UtcNow,
			TenantId = tenant.TenantId,
		};

		var response = await CreateDocumentAsync(docId, doc, cancellationToken).ConfigureAwait(false);

		if (response.Success)
		{
			LogTryClaimSuccess(messageId, handlerType);
			return true;
		}

		// 409 = already exists = already claimed/processed = duplicate.
		if (response.StatusCode == 409)
		{
			LogTryClaimDuplicate(messageId, handlerType);
			return false;
		}

		throw new InvalidOperationException(
			$"Failed to claim inbox entry: {response.DebugInformation}");
	}

	/// <inheritdoc/>
	public async ValueTask ReleaseAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var docId = GetDocumentId(messageId, handlerType);

		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		// Atomic delete-unless-Processed. Capture the document's optimistic-concurrency tokens
		// (_seq_no/_primary_term) on read and issue a CONDITIONAL delete (IfSeqNo/IfPrimaryTerm). A
		// concurrent MarkProcessed bumps the version, so our delete fails with a version conflict instead of
		// removing a now-finalized entry — we then re-read and no-op if it has become Processed. This closes
		// the read-then-delete race the plain delete left open.
		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var get = await InboxDocumentTransport.GetAsync(
				_client, _options.IndexName, docId, cancellationToken).ConfigureAwait(false);

			if (get.Source is null || get.Source.Status == (int)InboxStatus.Processed)
			{
				// Absent or finalized — never delete.
				return;
			}

			// The delete below is conditional on these. Without them it would name no version, and would remove
			// an entry that was finished after this read.
			if (get.SeqNo is null || get.PrimaryTerm is null)
			{
				throw new InvalidOperationException(
					$"Cannot safely release the inbox claim for message '{messageId}' and handler '{handlerType}': the read "
					+ "returned no concurrency tokens. The claim is still held.");
			}

			// Test-only seam (null in production): lets a test interleave a concurrent finalize in the
			// read-then-delete window so the conditional-delete guard can be exercised deterministically.
			if (ReleaseRaceHookForTests is { } raceHook)
			{
				await raceHook(cancellationToken).ConfigureAwait(false);
			}

			var deleteResponse = await _client.DeleteAsync(
				new DeleteRequest(_options.IndexName, docId)
				{
					IfSeqNo = get.SeqNo,
					IfPrimaryTerm = get.PrimaryTerm,
				},
				cancellationToken).ConfigureAwait(false);

			// A 404 means the entry went between the read and the delete: there is no claim left to release.
			if (deleteResponse.IsValidResponse || deleteResponse.ApiCallDetails?.HttpStatusCode == 404)
			{
				return;
			}

			// A 409 means another writer changed the doc between our read and conditional delete — re-read
			// and re-evaluate (it may now be Processed → no-op). Any other failure means the claim is still
			// held, and returning normally would tell the caller a message is retryable when every
			// redelivery of it will be refused.
			if (deleteResponse.ApiCallDetails?.HttpStatusCode != 409)
			{
				throw new InvalidOperationException(
					$"Failed to release the inbox claim for message '{messageId}' and handler '{handlerType}'; the claim "
					+ $"is still held. {deleteResponse.DebugInformation}");
			}
		}

		// Every attempt lost to another writer. If that writer finished or removed the entry there is nothing left
		// to release, and saying so is not an error; otherwise the claim is still held.
		var last = await InboxDocumentTransport.GetAsync(_client, _options.IndexName, docId, cancellationToken).ConfigureAwait(false);
		if (last.Source is null || last.Source.Status == (int)InboxStatus.Processed)
		{
			return;
		}

		throw new InvalidOperationException(
			$"Failed to release the inbox claim for message '{messageId}' and handler '{handlerType}' after "
			+ $"{ReleaseMaxRetries} attempt(s), each refused because the entry changed first; the claim is still held.");
	}

	// Admits a Received or Failed document, or a Processing one whose recorded lease end is earlier than
	// the node's clock, and stamps the new lease from that same clock read. A Processing document with no
	// recorded lease (a caller-governed claim) is refused. A missing document arrives as the upsert, which
	// is Received, so creation and takeover are one script.
	private const string LeaseAcquireScript = """
		long now = System.currentTimeMillis();
		def st = ctx._source.status;
		def exp = ctx._source.leaseExpiresAt;
		if (!((!params.retry && st == params.received) || st == params.failed || (st == params.processing && exp != null && exp < now))) {
			ctx.op = 'noop'; return;
		}
		if (params.recovery && ctx._source.recoveryDisposition != null && ctx._source.recoveryDisposition != 0) {
			ctx.op = 'noop'; return;
		}
		if (params.retry && (ctx._source.retryCount == null || (params.maxAttempts != null && ctx._source.retryCount >= params.maxAttempts)
			|| (ctx._source.lastAttemptAt != null && !ZonedDateTime.parse(ctx._source.lastAttemptAt).toInstant().isBefore(Instant.parse(params.lastAttemptBefore))))) {
			ctx.op = 'noop'; return;
		}
		ctx._source.status = params.processing;
		ctx._source.recoveryDisposition = 0;
		ctx._source.leaseExpiresAt = now + params.leaseMs;
		ctx._source.leaseToken = params.token;
		""";

	// A failure applies only while the document is Processing under the caller's exact term. A completion is
	// not fenced by the term: the handler's effects happened whoever holds the lease now, so the processed mark
	// is recorded by whoever finishes and never undone; removing the token leaves a successor's failure
	// nothing to match.
	private const string LeaseFinalizeScript = """
		if (ctx._source.status == params.processed
			|| (!params.complete && (ctx._source.status != params.processing || ctx._source.leaseToken != params.token
				|| (params.expectedRetryCount != null && ctx._source.retryCount != params.expectedRetryCount)))) {
			ctx.op = 'noop'; return;
		}
		if (params.complete) {
			ctx._source.status = params.processed;
			ctx._source.processedAt = params.at;
			ctx._source.remove('lastError');
		} else {
			ctx._source.status = params.failed;
			ctx._source.lastError = params.error;
			ctx._source.lastAttemptAt = params.at;
			def prior = ctx._source.retryCount;
			ctx._source.retryCount = (prior == null ? 0 : prior) + 1;
		}
		ctx._source.remove('leaseToken');
		ctx._source.remove('leaseExpiresAt');
		ctx._source.recoveryDisposition = 0;
		""";

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// One scripted upsert evaluated on the primary shard: the expiry comparison and the new lease end both
	/// read the node's <c>System.currentTimeMillis()</c>, so no processor's clock takes part in the takeover.
	/// Two concurrent acquisitions are serialized by the document version; the loser's update conflicts, is
	/// re-run, and finds a live lease.
	/// </para>
	/// <para>
	/// A <see cref="InboxStatus.Processing"/> document with no recorded lease (a claim taken through
	/// <see cref="TryClaimAsync(string, string, CancellationToken)"/>) is never admitted.
	/// </para>
	/// </remarks>
	public async ValueTask<LeaseToken?> TryAcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		CancellationToken cancellationToken) =>
		(await AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, default, cancellationToken).ConfigureAwait(false))?.Token;

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
		return AcquireLeaseAsync(messageId, handlerType, leaseDuration, maxAttempts, lastAttemptBefore, cancellationToken);
	}

	private async ValueTask<InboxRetryLease?> AcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int? maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken,
		bool recoveryOnly = false)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

		var tenant = CurrentTenantPartition;
		var docId = ComposeDocumentId(tenant.TenantId, messageId, handlerType);
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		var token = Guid.NewGuid().ToString("N");
		var leaseMs = (long)leaseDuration.TotalMilliseconds;
		var upsert = new ElasticsearchInboxDocument
		{
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			Status = (int)InboxStatus.Received,
			ReceivedAt = DateTimeOffset.UtcNow,
			TenantId = tenant.TenantId,
		};

		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var response = await InboxDocumentTransport.UpdateByScriptAsync(
				_client,
				_options.IndexName,
				docId,
				LeaseAcquireScript,
				parameters =>
				{
					parameters.WriteNumber("received", (int)InboxStatus.Received);
					parameters.WriteNumber("processing", (int)InboxStatus.Processing);
					parameters.WriteNumber("failed", (int)InboxStatus.Failed);
					parameters.WriteNumber("leaseMs", leaseMs);
					parameters.WriteString("token", token);
					parameters.WriteBoolean("retry", maxAttempts.HasValue || recoveryOnly);
					parameters.WriteBoolean("recovery", recoveryOnly);
					if (maxAttempts.HasValue)
					{
						parameters.WriteNumber("maxAttempts", maxAttempts.Value);
					}
					else
					{
						parameters.WriteNull("maxAttempts");
					}

					if (maxAttempts.HasValue || recoveryOnly)
					{
						parameters.WriteString("lastAttemptBefore", lastAttemptBefore.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
					}
				},
				maxAttempts.HasValue || recoveryOnly ? null : upsert,
				maxAttempts.HasValue || recoveryOnly ? RefreshQuery + "&_source_includes=retryCount" : RefreshQuery,
				cancellationToken).ConfigureAwait(false);

			if (response.Success)
			{
				if (response.Result is "created" or "updated")
				{
					LogTryClaimSuccess(messageId, handlerType);
					var retryCount = maxAttempts.HasValue || recoveryOnly
						? response.RetryCount ?? throw new InvalidOperationException("Elasticsearch granted a retry lease without its retry count.")
						: 0;
					return new InboxRetryLease(new LeaseToken(token), retryCount);
				}

				LogTryClaimDuplicate(messageId, handlerType);
				return null;
			}

			if ((maxAttempts.HasValue || recoveryOnly) && response.StatusCode == 404)
			{
				return null;
			}

			// 409: a concurrent writer changed the document under this update. Re-run the script against
			// the new version, which decides afresh.
			if (response.StatusCode != 409)
			{
				throw new InvalidOperationException(
					$"Failed to acquire inbox lease: {response.DebugInformation}");
			}
		}

		// Every attempt lost to another writer, so the script never decided. That is not "a live lease is held
		// elsewhere", which is what null means to the caller, and reporting it as that would have the message
		// skipped as in flight when nobody may be holding it.
		throw ContendedWrite("acquire a lease on", messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> CompleteAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var done = await FinalizeUnderLeaseAsync(messageId, handlerType, lease, complete: true, error: null, cancellationToken)
			.ConfigureAwait(false);

		if (done)
		{
			LogProcessedEntry(messageId, handlerType);
		}

		return done;
	}

	/// <inheritdoc/>
	public async ValueTask<bool> FailAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		var done = await FinalizeUnderLeaseAsync(messageId, handlerType, lease, complete: false, errorMessage, cancellationToken)
			.ConfigureAwait(false);

		if (done)
		{
			LogFailedEntry(messageId, handlerType, errorMessage);
		}

		return done;
	}

	/// <inheritdoc/>
	public async ValueTask<bool> FailRetryAsync(
		string messageId,
		string handlerType,
		InboxRetryLease lease,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		if (nextAttemptAt.HasValue)
		{
			throw new NotSupportedException("This inbox store does not persist per-entry retry schedules.");
		}

		var failed = await FinalizeUnderLeaseAsync(messageId, handlerType, lease.Token, complete: false,
			errorMessage, cancellationToken, lease.RetryCount).ConfigureAwait(false);
		if (failed)
		{
			LogFailedEntry(messageId, handlerType, errorMessage);
		}

		return failed;
	}

	private async Task<bool> FinalizeUnderLeaseAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		bool complete,
		string? error,
		CancellationToken cancellationToken,
		int? expectedRetryCount = null)
	{
		if (!complete && string.IsNullOrEmpty(lease.Value))
		{
			return false;
		}

		var docId = GetDocumentId(messageId, handlerType);
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		var at = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var response = await InboxDocumentTransport.UpdateByScriptAsync(
				_client,
				_options.IndexName,
				docId,
				LeaseFinalizeScript,
				parameters =>
				{
					parameters.WriteNumber("processing", (int)InboxStatus.Processing);
					parameters.WriteNumber("processed", (int)InboxStatus.Processed);
					parameters.WriteNumber("failed", (int)InboxStatus.Failed);
					parameters.WriteString("token", lease.Value);
					parameters.WriteBoolean("complete", complete);
					if (expectedRetryCount.HasValue)
					{
						parameters.WriteNumber("expectedRetryCount", expectedRetryCount.Value);
					}
					else
					{
						parameters.WriteNull("expectedRetryCount");
					}
					parameters.WriteString("error", error ?? string.Empty);
					parameters.WriteString("at", at);
				},
				upsert: null,
				RefreshQuery,
				cancellationToken).ConfigureAwait(false);

			if (response.Success)
			{
				// A completion that found the document already processed reports the mark that stands.
				return response.Result == "updated"
					|| (complete && await IsProcessedAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false));
			}

			if (response.StatusCode == 404)
			{
				return false;
			}

			if (response.StatusCode != 409)
			{
				throw new InvalidOperationException(
					$"Failed to finalize inbox lease for message '{messageId}' and handler '{handlerType}': "
					+ response.DebugInformation);
			}
		}

		// Every attempt lost to another writer, so nothing was decided and nothing was written. False means the
		// lease had lapsed or the entry is gone; neither has been established here.
		throw ContendedWrite(complete ? "complete the lease on" : "record a failure under the lease on", messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartExistsActivity(messageId, handlerType);

		var docId = GetDocumentId(messageId, handlerType);
		var doc = await GetDocumentAsync(docId, cancellationToken).ConfigureAwait(false);

		return doc is { Status: (int)InboxStatus.Processed };
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var docId = GetDocumentId(messageId, handlerType);
		var doc = await GetDocumentAsync(docId, cancellationToken).ConfigureAwait(false);

		return doc == null ? null : FromDocument(doc);
	}

	/// <inheritdoc/>
	public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		// The retry count is INCREMENTED here rather than set: this is the delivery path, where the attempt
		// the caller just spent is the thing being recorded. The administrative overload sets it exactly.
		return new ValueTask<InboxMarkFailedOutcome>(
			MarkFailedConditionalAsync(
				GetDocumentId(messageId, handlerType),
				messageId,
				handlerType,
				errorMessage,
				exactRetryCount: null,
				cancellationToken));
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		// THE TENANT IS THE CALLER'S, NOT THE AMBIENT ONE. A caller reading the estate-wide drain sees
		// documents from every partition, so a document id composed from ambient context would address a
		// different partition than the read that produced the entry, with nothing in either signature to say
		// so.
		var docId = ComposeDocumentId(tenant.TenantId, messageId, handlerType);

		// Set the retry count EXACTLY (no increment) so a transient short-circuit leaves the entry
		// re-admittable without consuming a delivery attempt.
		return await MarkFailedConditionalAsync(
			docId,
			messageId,
			handlerType,
			errorMessage,
			retryCount,
			cancellationToken).ConfigureAwait(false);
	}

	// Atomic guarded Failed transition, shared by the delivery and administrative marks: the two differ
	// only in the document addressed and in whether the retry count is incremented or set exactly.
	//
	// THE READ IS PART OF THE WRITE, NOT A CLASSIFICATION TAKEN BEFORE IT. Elasticsearch has no conditional
	// update expression this store can push the terminal-state guard into, so the optimistic-concurrency
	// tokens replace one: the conditional index below is refused with a 409 if anything changed the document
	// after the read, so the status this method decided on is provably the status the write acted upon.
	// Without them the plain index was a lost-update race as well as an unclassifiable one -- a concurrent
	// finalize landing in the window was silently overwritten with a Failed document, re-admitting a message
	// whose handler had already run. Same shape as the conditional delete in ReleaseAsync.
	//
	// Absence is REPORTED, NOT THROWN. The delivery path used to raise InvalidOperationException while the
	// SQL stores affected zero rows in silence, so no caller could be written correct against both. The call
	// is issued from inside a drain's failure handling, where an exception abandons every other entry the
	// caller still holds -- a refusal on one entry must cost that entry only.
	private async Task<InboxMarkFailedOutcome> MarkFailedConditionalAsync(
		string docId,
		string messageId,
		string handlerType,
		string errorMessage,
		int? exactRetryCount,
		CancellationToken cancellationToken)
	{
		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var get = await InboxDocumentTransport.GetAsync(
				_client, _options.IndexName, docId, cancellationToken).ConfigureAwait(false);

			if (get.Source is null)
			{
				return InboxMarkFailedOutcome.EntryNotFound;
			}

			var existing = get.Source;

			// Processed is absorbing: refuse rather than demote a finalized entry to Failed, which would make
			// it re-admittable and run the handler again.
			if (existing.Status == (int)InboxStatus.Processed)
			{
				return InboxMarkFailedOutcome.AlreadyProcessed;
			}

			existing.Status = (int)InboxStatus.Failed;
			existing.RecoveryDisposition = (int)InboxRecoveryDisposition.None;
			existing.LastError = errorMessage;
			existing.LeaseToken = null;
			existing.LeaseExpiresAt = null;
			existing.RetryCount = exactRetryCount ?? (existing.RetryCount + 1);
			existing.LastAttemptAt = DateTimeOffset.UtcNow;

			var response = await FrameworkDocumentTransport.WriteAsync(
				_client,
				_options.IndexName,
				docId,
				existing,
				ElasticsearchInboxJson.Document,
				string.Create(CultureInfo.InvariantCulture, $"if_seq_no={get.SeqNo}&if_primary_term={get.PrimaryTerm}&{RefreshQuery}"),
				configuration: null,
				cancellationToken).ConfigureAwait(false);

			if (response.Success)
			{
				LogFailedEntry(messageId, handlerType, errorMessage);

				return InboxMarkFailedOutcome.Applied;
			}

			// A 409 means another writer changed the document between the read and the conditional index, so
			// the status this iteration decided on is stale. Nothing was written; re-read and decide again.
			// Any other failure is not retriable here and is not silently reported as an outcome.
			if (response.StatusCode != 409)
			{
				throw new InvalidOperationException(
					$"Failed to mark inbox entry as failed for message '{messageId}' and handler '{handlerType}': "
					+ response.DebugInformation);
			}
		}

		// Contention that outlasts the bounded retries is reported as Undecided, not thrown. Every losing
		// attempt wrote nothing, so the entry is exactly as it was found and the call is safe to re-drive.
		// It is a RETURNED value because the caller is typically already handling a failure -- the message
		// it was recording is the thing that went wrong -- and throwing here would replace that original
		// error with one about the store. Throw only when the store could not be ASKED; this one answered.
		return InboxMarkFailedOutcome.Undecided;
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		// A Processing document whose lease has run out belongs to a processor that died holding it, and this
		// read is the only one that ever offers it again; its expired lease is its own age criterion. The
		// lease acquisition the drain issues next decides the takeover on the node's clock, so this read only
		// nominates candidates.
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

		var response = await FrameworkDocumentTransport.SearchAsync(
			_client,
			_options.IndexName,
			body =>
			{
				body.WriteNumber("size", batchSize);
				body.WriteStartObject("query");
				body.WriteStartObject("bool");
				body.WriteStartArray("must");
				WriteLessThan(body, "retryCount", maxRetries);
				body.WriteEndArray();
				body.WriteStartArray("should");

				// Failed, and last attempted before the cutoff when one is given.
				body.WriteStartObject();
				body.WriteStartObject("bool");
				body.WriteStartArray("must");
				WriteStatusTerm(body, InboxStatus.Failed);
				if (olderThan.HasValue)
				{
					body.WriteStartObject();
					body.WriteStartObject("range");
					body.WriteStartObject("lastAttemptAt");
					body.WriteString("lt", olderThan.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
					body.WriteEndObject();
					body.WriteEndObject();
					body.WriteEndObject();
				}

				body.WriteEndArray();
				body.WriteEndObject();
				body.WriteEndObject();

				// Processing under a lease that has run out.
				body.WriteStartObject();
				body.WriteStartObject("bool");
				body.WriteStartArray("must");
				WriteStatusTerm(body, InboxStatus.Processing);
				WriteLessThan(body, "leaseExpiresAt", now);
				body.WriteEndArray();
				body.WriteEndObject();
				body.WriteEndObject();

				body.WriteEndArray();
				body.WriteNumber("minimum_should_match", 1);
				body.WriteEndObject();
				body.WriteEndObject();
			},
			ElasticsearchInboxJson.Document,
			scroll: null,
			cancellationToken).ConfigureAwait(false);

		// A search Elasticsearch did not answer is not an empty inbox.
		if (!response.Success)
		{
			throw new InvalidOperationException($"Failed to search inbox index '{_options.IndexName}': {response.DebugInformation}");
		}

		return response.Hits.Select(static hit => FromDocument(hit.Source));
	}

	private static void WriteStatusTerm(Utf8JsonWriter writer, InboxStatus status)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("term");
		writer.WriteNumber("status", (int)status);
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	private static void WriteLessThan(Utf8JsonWriter writer, string field, long value)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("range");
		writer.WriteStartObject(field);
		writer.WriteNumber("lt", value);
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken)
	{
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		var response = await FrameworkDocumentTransport.SearchAsync(
			_client,
			_options.IndexName,
			static body =>
			{
				body.WriteNumber("size", 10000);
				FrameworkDocumentTransport.WriteMatchAll(body);
			},
			ElasticsearchInboxJson.Document,
			scroll: null,
			cancellationToken).ConfigureAwait(false);

		// A search Elasticsearch did not answer is not an empty inbox.
		if (!response.Success)
		{
			throw new InvalidOperationException($"Failed to search inbox index '{_options.IndexName}': {response.DebugInformation}");
		}

		return response.Hits.Select(static hit => FromDocument(hit.Source));
	}

	/// <inheritdoc/>
	public async ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		// Compute statistics with server-side counts rather than materializing up to 10k documents
		// into memory and aggregating client-side.
		var total = await CountAsync(new MatchAllQuery(), cancellationToken).ConfigureAwait(false);
		var processed = await CountAsync(
			new TermQuery { Field = "status", Value = (int)InboxStatus.Processed }, cancellationToken).ConfigureAwait(false);
		var failed = await CountAsync(
			new TermQuery { Field = "status", Value = (int)InboxStatus.Failed }, cancellationToken).ConfigureAwait(false);
		var received = await CountAsync(
			new TermQuery { Field = "status", Value = (int)InboxStatus.Received }, cancellationToken).ConfigureAwait(false);
		var processing = await CountAsync(
			new TermQuery { Field = "status", Value = (int)InboxStatus.Processing }, cancellationToken).ConfigureAwait(false);

		return new InboxStatistics
		{
			TotalEntries = total,
			ProcessedEntries = processed,
			FailedEntries = failed,
			PendingEntries = received + processing,
		};
	}

	/// <summary>
	/// Returns the server-side document count matching <paramref name="query"/> without materializing documents.
	/// </summary>
	private async ValueTask<int> CountAsync(Query query, CancellationToken cancellationToken)
	{
		var request = new CountRequest(_options.IndexName) { Query = query };
		var response = await _client.CountAsync(request, cancellationToken).ConfigureAwait(false);
		// Zero is an answer; a count Elasticsearch refused is not zero.
		return response.IsValidResponse
			? (int)response.Count
			: throw new InvalidOperationException($"Failed to count inbox entries in '{_options.IndexName}': {response.DebugInformation}");
	}

	/// <inheritdoc/>
	public async ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
	{
		using var activity = InboxActivitySource.StartCleanupActivity();
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);

		// Strictly older-than cutoff: only entries PROCESSED before `olderThan` are deleted. An entry
		// processed exactly at `olderThan` is retained. Previously this issued a MatchAll query
		// that deleted every inbox document regardless of age, which was a data-loss bug.
		//
		// Two further conditions, both load-bearing, both previously absent:
		//
		//   status = Processed  — retention removes entries whose work is DONE. Without it, cleanup also
		//                         deleted Failed entries (dropping the record of work that still needs
		//                         attention) and Pending ones (dropping the deduplication record, so the
		//                         message would be processed a second time on redelivery — the one thing
		//                         an inbox exists to prevent).
		//   range on ProcessedAt — the age that matters is when the entry was completed, not when it
		//                         arrived. Keying on ReceivedAt deletes a long-running or recently-retried
		//                         entry purely for having arrived early.
		//
		// This is the predicate the SQL providers already use:
		//   DELETE ... WHERE status = @ProcessedStatus AND processed_at < @CutoffDate
		var cutoff = DateMath.Anchored(olderThan.UtcDateTime);

		var response = await _client.DeleteByQueryAsync<ElasticsearchInboxDocument>(
			d => d
				.Indices(_options.IndexName)
				.Query(q => q
					.Bool(b => b
						.Filter(
							f => f.Term(t => t.Field(doc => doc.Status).Value((int)InboxStatus.Processed)),
							f => f.Range(r => r
								.DateRange(dr => dr
									.Field(doc => doc.ProcessedAt)
									.Lt(cutoff)))))),
			cancellationToken).ConfigureAwait(false);

		if (!response.IsValidResponse)
		{
			throw new InvalidOperationException(
				$"Failed to clean up processed inbox entries in '{_options.IndexName}': {response.DebugInformation}");
		}

		var deleted = (int)(response.Deleted ?? 0);
		LogCleanedUpEntries(deleted);
		return deleted;
	}

	/// <summary>
	/// Composes the deduplication document id for an entry, discriminated by the ambient tenant.
	/// </summary>
	/// <remarks>
	/// The tenant term is part of the id, not merely a field on the document. Carrying TenantId as an
	/// attribute while keying on (messageId, handlerType) leaves the dedup decision tenant-blind: two
	/// tenants processing messages that share a message id resolve to the same document, so the second
	/// is treated as a duplicate and silently dropped. That is a cross-tenant isolation breach and a
	/// message-loss bug, and it fails on the success path where nothing prompts an investigation.
	/// <para>
	/// Every call site routes through here, so the write id and the lookup id cannot drift apart.
	/// </para>
	/// </remarks>
	private string GetDocumentId(string messageId, string handlerType) =>
		ComposeDocumentId(CurrentTenantPartition.TenantId, messageId, handlerType);

	/// <summary>
	/// The store's document-id contract, expressed as a pure function of its three terms so it can be
	/// exercised directly. It delegates to the shared injective composition: putting the tenant term in
	/// the id is only sound if the composition is unambiguous, and joining on a separator the terms may
	/// themselves contain is not — distinct entries render one id and the later message is dropped as a
	/// duplicate that never existed.
	/// </summary>
	/// <param name="tenantId">The tenant term the entry belongs to.</param>
	/// <param name="messageId">The message identifier being deduplicated.</param>
	/// <param name="handlerType">The handler the message is being deduplicated for.</param>
	/// <returns>The document id for the entry.</returns>
	internal static string ComposeDocumentId(string tenantId, string messageId, string handlerType)
	{
		var documentId = InboxDocumentKey.Compose(tenantId, messageId, handlerType);
		InboxDocumentKey.ThrowIfExceedsIdLimit(documentId, MaxDocumentIdUtf8Bytes, "Elasticsearch");
		return documentId;
	}

	/// <summary>
	/// Elasticsearch refuses a document <c>_id</c> longer than 512 bytes. The limit is checked when the id
	/// is composed rather than left to the server, so the failure names the cause instead of arriving as a
	/// generic rejection on the write path — and so it surfaces identically on the read path, where a
	/// server-side limit would not have been consulted at all.
	/// </summary>
	private const int MaxDocumentIdUtf8Bytes = 512;

	// The refresh policy, as the query-string term the document writes carry.
	private string RefreshQuery =>
		_options.RefreshPolicy switch
		{
			// Total over the enumeration by construction. The string form this replaced compared ordinally
			// against two literals and quietly used the fall-through for everything else, so a typo
			// configured a policy the consumer never chose.
			ElasticsearchRefreshPolicy.Immediate => "refresh=true",
			ElasticsearchRefreshPolicy.None => "refresh=false",
			_ => "refresh=wait_for",
		};

	// Stores the entry only if no document has its identifier yet; an existing one is reported as a 409.
	private async Task<DocumentWriteResult> CreateDocumentAsync(string docId, ElasticsearchInboxDocument doc, CancellationToken cancellationToken)
	{
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		return await FrameworkDocumentTransport.CreateAsync(
			_client,
			_options.IndexName,
			docId,
			doc,
			ElasticsearchInboxJson.Document,
			RefreshQuery,
			configuration: null,
			cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Creates the index with the store's mapping, or checks the mapping of one that exists, before the first
	/// operation of any kind against it.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The index exists with a mapping the store did not give it, or Elasticsearch could not be asked. Nothing is
	/// created in or searched from an index the store has not accepted, and the check is made again on the next call.
	/// </exception>
	private async ValueTask EnsureIndexAsync(CancellationToken cancellationToken)
	{
		while (!_indexReady)
		{
			var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			if (Interlocked.CompareExchange(ref _indexCheck, mine.Task, null) is { } inFlight)
			{
				// Another caller is creating or checking the index. A request sent to an index that is still being
				// created is refused, so wait for that caller and then look again; if it failed, this one tries.
				await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
				continue;
			}

			try
			{
				if (await InboxIndex.EnsureAsync(_client, _options.IndexName, cancellationToken).ConfigureAwait(false) is { } unusable)
				{
					throw new InvalidOperationException(unusable);
				}

				_indexReady = true;
			}
			finally
			{
				Volatile.Write(ref _indexCheck, null);
				mine.SetResult();
			}
		}
	}

	private static ElasticsearchInboxDocument ToDocument(InboxEntry entry) =>
		new()
		{
			MessageId = entry.MessageId,
			HandlerType = entry.HandlerType,
			MessageType = entry.MessageType,
			PayloadBase64 = Convert.ToBase64String(entry.Payload),
			Metadata = new Dictionary<string, object>(entry.Metadata, StringComparer.Ordinal),
			ReceivedAt = entry.ReceivedAt,
			ProcessedAt = entry.ProcessedAt,
			Status = (int)entry.Status,
			LastError = entry.LastError,
			RetryCount = entry.RetryCount,
			RecoveryDisposition = (int)entry.RecoveryDisposition,
			LastAttemptAt = entry.LastAttemptAt,
			CorrelationId = entry.CorrelationId,
			TenantId = entry.TenantId,
			Source = entry.Source,
		};

	private static InboxEntry FromDocument(ElasticsearchInboxDocument doc) =>
		new()
		{
			MessageId = doc.MessageId,
			HandlerType = doc.HandlerType,
			MessageType = doc.MessageType,
			Payload = doc.PayloadBase64 != null ? Convert.FromBase64String(doc.PayloadBase64) : [],
			Metadata = doc.Metadata ?? new Dictionary<string, object>(StringComparer.Ordinal),
			ReceivedAt = doc.ReceivedAt,
			ProcessedAt = doc.ProcessedAt,
			Status = (InboxStatus)doc.Status,
			LastError = doc.LastError,
			RetryCount = doc.RetryCount,
			RecoveryDisposition = (InboxRecoveryDisposition)doc.RecoveryDisposition,
			LastAttemptAt = doc.LastAttemptAt,
			CorrelationId = doc.CorrelationId,
			TenantId = doc.TenantId,
			Source = doc.Source,
		};

	private async Task<ElasticsearchInboxDocument?> GetDocumentAsync(string docId, CancellationToken cancellationToken)
	{
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		var response = await InboxDocumentTransport.GetAsync(
			_client,
			_options.IndexName,
			docId,
			cancellationToken).ConfigureAwait(false);

		return response.Source;
	}

	/// <summary>
	/// Writes <paramref name="doc"/> only if the stored entry is still at the version <paramref name="read"/> was
	/// read at. This is the store's only way to rewrite an entry it read, so a status decided on a read cannot be
	/// written over an entry that has since changed.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the write landed; <see langword="false"/> when the entry changed first and
	/// nothing was written.
	/// </returns>
	private async Task<bool> TryWriteIfUnchangedAsync(
		string docId, ElasticsearchInboxDocument doc, InboxDocumentRead read, CancellationToken cancellationToken)
	{
		var response = await FrameworkDocumentTransport.WriteAsync(
			_client,
			_options.IndexName,
			docId,
			doc,
			ElasticsearchInboxJson.Document,
			string.Create(CultureInfo.InvariantCulture, $"if_seq_no={read.SeqNo}&if_primary_term={read.PrimaryTerm}&{RefreshQuery}"),
			configuration: null,
			cancellationToken).ConfigureAwait(false);

		if (response.Success)
		{
			return true;
		}

		return response.StatusCode == 409
			? false
			: throw new InvalidOperationException($"Failed to update inbox document: {response.DebugInformation}");
	}

	private InvalidOperationException ContendedWrite(string operation, string messageId, string handlerType) =>
		new(
			$"Failed to {operation} the inbox entry for message '{messageId}' and handler '{handlerType}' after "
			+ $"{ReleaseMaxRetries} attempt(s), each refused because the entry changed first. Nothing was written.");

	[LoggerMessage(DataElasticsearchEventId.DocumentIndexed, LogLevel.Debug,
		"Created inbox entry for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogCreatedEntry(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.DocumentUpdated, LogLevel.Debug,
		"Marked inbox entry as processed for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogProcessedEntry(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.DocumentProcessing, LogLevel.Debug,
		"Marked inbox entry as processing for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogProcessingEntry(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.DocumentRetrieved, LogLevel.Debug,
		"TryMarkAsProcessed succeeded for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogTryMarkProcessedSuccess(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.DocumentExistsChecked, LogLevel.Debug,
		"TryMarkAsProcessed detected duplicate for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogTryMarkProcessedDuplicate(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.InboxTryClaimSuccess, LogLevel.Debug,
		"TryClaim succeeded for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogTryClaimSuccess(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.InboxTryClaimDuplicate, LogLevel.Debug,
		"TryClaim detected duplicate for message '{MessageId}' and handler '{HandlerType}'")]
	private partial void LogTryClaimDuplicate(string messageId, string handlerType);

	[LoggerMessage(DataElasticsearchEventId.VersionConflict, LogLevel.Warning,
		"Marked inbox entry as failed for message '{MessageId}' and handler '{HandlerType}': {ErrorMessage}")]
	private partial void LogFailedEntry(string messageId, string handlerType, string errorMessage);

	[LoggerMessage(DataElasticsearchEventId.BulkOperationCompleted, LogLevel.Information,
		"Cleaned up {Count} inbox entries")]
	private partial void LogCleanedUpEntries(int count);
}
