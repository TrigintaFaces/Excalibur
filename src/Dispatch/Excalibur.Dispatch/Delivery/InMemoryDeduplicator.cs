// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Options.Delivery;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// High-performance in-memory implementation of message deduplication for light mode inbox processing.
/// </summary>
/// <remarks>
/// This implementation provides:
/// <list type="bullet">
/// <item> Thread-safe concurrent operations for high-throughput scenarios </item>
/// <item> Automatic cleanup of expired entries to prevent memory growth </item>
/// <item> Efficient memory usage with timestamp-based expiry tracking </item>
/// <item> Performance statistics for monitoring and optimization </item>
/// </list>
/// The deduplicator uses a concurrent dictionary for thread-safe operations and periodic cleanup to manage memory usage. It's optimized for
/// scenarios where message volumes are predictable and memory constraints are well-understood.
/// <para>
/// <b>Related deduplication components:</b>
/// For persistent, store-backed deduplication, see <c>InboxMiddleware</c>.
/// For content-based outbox deduplication, see <c>ContentHashDeduplicationStrategy</c> in Excalibur.Outbox.
/// </para>
/// </remarks>
internal sealed partial class InMemoryDeduplicator : IInMemoryDeduplicator, IClaimableDeduplicator, IDisposable
{
	/// <summary>
	/// Maximum number of tracked entries to prevent unbounded memory growth, sourced from
	/// <see cref="InMemoryDeduplicatorOptions.MaxEntries"/>. Deduplication is a correctness guarantee,
	/// so the cap is never honored by silently admitting an un-trackable message:
	/// <list type="bullet">
	/// <item> ALL THREE paths — <see cref="TryClaimAsync"/>, <see cref="IsDuplicateAsync"/> and
	/// <see cref="MarkProcessedAsync"/> — throw a transient <see cref="DeduplicationCapacityExceededException"/>
	/// at capacity, so the message is not acked and is redelivered, never silently skipped. </item>
	/// <item> The claim path throws rather than returning <see langword="null"/> because its
	/// <see langword="null"/> means "already claimed" — a DUPLICATE. Reporting capacity exhaustion through
	/// that value tells the caller the opposite of the truth, and the inbox middleware acts on it by
	/// acknowledging a message nothing ever processed. Capacity is not a duplicate, so it cannot share
	/// the duplicate's representation. </item>
	/// </list>
	/// A value of <c>0</c> (or negative) means unbounded (no cap).
	/// </summary>
	private readonly int _maxTrackedEntries;

	private readonly ConcurrentDictionary<string, ProcessedEntry> _processedMessages = new(StringComparer.Ordinal);
	private readonly ILogger<InMemoryDeduplicator> _logger;
	private readonly TimeProvider _timeProvider;
	private readonly ITimer? _cleanupTimer;
	private readonly Lock _statsLock = new();

	private readonly ValueStopwatch _uptime = ValueStopwatch.StartNew();
	private readonly SemaphoreSlim _cleanupGuard = new(1, 1);

	/// <summary>
	/// Statistics tracking.
	/// </summary>
	private long _totalChecks;

	private long _duplicatesDetected;
	private long _entriesExpired;

	private readonly Meter _meter;
	private readonly Counter<long> _duplicatesSuppressedCounter;

	/// <summary>
	/// Initializes a new instance of the <see cref="InMemoryDeduplicator"/> class.
	/// </summary>
	/// <param name="options">Configuration options for the deduplicator.</param>
	/// <param name="meterFactory"> The meter factory that owns the deduplicator's meter. </param>
	/// <param name="timeProvider"> Optional time source for entry expiry and the cleanup timer; when null <see cref="TimeProvider.System"/> is used. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	public InMemoryDeduplicator(
		IOptions<InMemoryDeduplicatorOptions> options,
		IMeterFactory meterFactory,
		TimeProvider? timeProvider,
		ILogger<InMemoryDeduplicator> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(meterFactory);
		ArgumentNullException.ThrowIfNull(logger);

		_logger = logger;
		_timeProvider = timeProvider ?? TimeProvider.System;

		_meter = meterFactory.Create(DispatchTelemetryConstants.Meters.ExactlyOnce, "1.0.0");
		_duplicatesSuppressedCounter = _meter.CreateCounter<long>(
			"dispatch.exactlyonce.duplicates.suppressed",
			unit: "{duplicates}",
			description: "Number of duplicate messages suppressed by exactly-once deduplication.");

		var opts = options.Value;

		// 0 (or negative) means unbounded; otherwise enforce the configured cap.
		_maxTrackedEntries = opts.MaxEntries <= 0 ? int.MaxValue : opts.MaxEntries;

		// Only start the cleanup timer when EnableAutomaticCleanup is true
		if (opts.EnableAutomaticCleanup)
		{
			var interval = opts.CleanupInterval;
			_cleanupTimer = _timeProvider.CreateTimer(
				static state => _ = ((InMemoryDeduplicator)state!).PerformScheduledCleanupAsync(),
				state: this,
				interval,
				interval);

			LogDeduplicatorInitialized(interval);
		}
	}

	/// <inheritdoc />
	public Task<bool> IsDuplicateAsync(
		string messageId,
		TimeSpan expiry,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		if (expiry <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(expiry), ErrorMessages.ArgumentMustBePositive);
		}

		_ = Interlocked.Increment(ref _totalChecks);

		var now = _timeProvider.GetUtcNow();

		// Check if message exists and hasn't expired
		if (_processedMessages.TryGetValue(messageId, out var entry))
		{
			if (entry.ExpiresAt > now)
			{
				// Message is a duplicate
				_ = Interlocked.Increment(ref _duplicatesDetected);
				_duplicatesSuppressedCounter.Add(1);

				LogDuplicateDetected(messageId, entry.ExpiresAt);

				return Task.FromResult(true);
			}

			// Entry has expired, remove it -- but only if it is still the entry we just judged expired.
			// A blind TryRemove(key) deletes whatever occupies the key NOW, which may be a live entry a
			// concurrent caller installed after our read; deleting it would let the same message be
			// admitted twice. The value-comparing overload makes that inexpressible.
			if (_processedMessages.TryRemove(new KeyValuePair<string, ProcessedEntry>(messageId, entry)))
			{
				_ = Interlocked.Increment(ref _entriesExpired);
				LogExpiredEntryRemoved(messageId);
			}
		}

		// Not tracked (or expired). At capacity we cannot guarantee the absence of a prior record for
		// this id (it may never have been admitted), so returning false could silently DROP a real
		// message. Fail closed: throw transient so the message is not acked and is redelivered.
		EnsureCapacityOrThrow();

		return Task.FromResult(false);
	}

	/// <inheritdoc />
	public Task MarkProcessedAsync(
		string messageId,
		TimeSpan expiry,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		if (expiry <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(expiry), ErrorMessages.ArgumentMustBePositive);
		}

		// Bounded growth guard: never silently skip caching (that would defeat dedup for the next
		// delivery of this message). Fail closed: at capacity throw transient so the message is not
		// acked and is redelivered, rather than recording nothing and missing a later duplicate.
		EnsureCapacityOrThrow();

		var now = _timeProvider.GetUtcNow();
		var expiresAt = now.Add(expiry);

		var entry = new ProcessedEntry { ClaimId = NewClaimId(), MessageId = messageId, ProcessedAt = now, ExpiresAt = expiresAt, Completed = true };

		// Atomic TryAdd to prevent race conditions between concurrent IsDuplicate/MarkProcessed calls.
		// If the key already exists (another thread raced ahead), we keep the existing entry.
		if (!_processedMessages.TryAdd(messageId, entry))
		{
			// Key already exists -- extend expiry if the new one is later
			_processedMessages.AddOrUpdate(
				messageId,
				static (_, state) => state,
				static (_, existing, state) => state.ExpiresAt > existing.ExpiresAt ? state : existing,
				entry);
		}

		LogMessageMarkedProcessed(messageId, expiresAt);

		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public Task<LeaseToken?> TryClaimAsync(string messageId, TimeSpan expiry, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		if (expiry <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(expiry), ErrorMessages.ArgumentMustBePositive);
		}

		_ = Interlocked.Increment(ref _totalChecks);

		var now = _timeProvider.GetUtcNow();

		// An unexpired entry means the message is already claimed or processed -> duplicate.
		if (_processedMessages.TryGetValue(messageId, out var existing))
		{
			if (existing.ExpiresAt > now)
			{
				_ = Interlocked.Increment(ref _duplicatesDetected);
				_duplicatesSuppressedCounter.Add(1);
				return Task.FromResult<LeaseToken?>(null);
			}

			// Expired -- drop it so the slot can be re-claimed below, but only if it is still the entry we
			// judged expired. A blind TryRemove(key) would delete a live claim installed by a concurrent
			// caller between our read and our removal, and both callers would then hold the same message id.
			if (_processedMessages.TryRemove(new KeyValuePair<string, ProcessedEntry>(messageId, existing)))
			{
				_ = Interlocked.Increment(ref _entriesExpired);
			}
		}

		// Bounded growth guard: a claim is an exclusive ownership grant, so we must NOT evict another
		// in-flight claim to make room (that could let the evicted message be processed twice). At
		// capacity we therefore fail CLOSED.
		//
		// THROWING IS THE FAIL-CLOSED SHAPE; RETURNING NULL IS NOT. This method's contract defines null
		// as "the message id is already present" — a duplicate. Returning it for a message that has never
		// been seen tells the caller the opposite of the truth, and the caller acts on it: the inbox
		// middleware maps a null claim to a successful duplicate suppression, so a message nothing has
		// ever processed is acknowledged as already handled and is never redelivered. The sibling paths
		// on this type (MarkProcessedAsync, IsDuplicateAsync) already throw here; only the claim path
		// reported capacity exhaustion through a value that means something else.
		if (_maxTrackedEntries != int.MaxValue && _processedMessages.Count >= _maxTrackedEntries)
		{
			LogCapacityReached(_maxTrackedEntries);
			throw new DeduplicationCapacityExceededException(_maxTrackedEntries);
		}

		var entry = new ProcessedEntry { ClaimId = NewClaimId(), MessageId = messageId, ProcessedAt = now, ExpiresAt = now.Add(expiry) };

		// Atomic first-writer-wins: only the caller whose TryAdd succeeds holds the claim.
		// A concurrent duplicate loses the race and is told it is a duplicate.
		if (_processedMessages.TryAdd(messageId, entry))
		{
			LogMessageMarkedProcessed(messageId, entry.ExpiresAt);
			return Task.FromResult<LeaseToken?>(new LeaseToken(entry.ClaimId));
		}

		_ = Interlocked.Increment(ref _duplicatesDetected);
		_duplicatesSuppressedCounter.Add(1);
		return Task.FromResult<LeaseToken?>(null);
	}

	/// <inheritdoc />
	public Task<bool> ReleaseAsync(string messageId, LeaseToken claim, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		// Remove the claim so a redelivery can re-admit -- but ONLY this caller's own claim.
		//
		// A blind TryRemove(key) deletes whatever occupies the key NOW. This claim carries an expiry, so a
		// caller that outran it can arrive here after a second caller has already re-claimed the id; the
		// blind removal would delete that LIVE claim and let the same message be admitted twice. Comparing
		// the term first makes releasing someone else's claim inexpressible.
		//
		// No status predicate substitutes for this: at the instant of the bad removal the entry is a
		// perfectly valid, unexpired claim -- its successor's.
		// A completed entry is never removed: the completion records effects that happened, whoever finished.
		if (!_processedMessages.TryGetValue(messageId, out var entry) ||
			entry.Completed ||
			!string.Equals(entry.ClaimId, claim.Value, StringComparison.Ordinal))
		{
			return Task.FromResult(false);
		}

		// Remove the exact entry whose term matched. The value-comparing overload closes the remaining
		// window in which a concurrent caller swaps the entry between the check above and the removal.
		return Task.FromResult(_processedMessages.TryRemove(new KeyValuePair<string, ProcessedEntry>(messageId, entry)));
	}

	/// <inheritdoc />
	public Task<bool> CompleteAsync(string messageId, LeaseToken claim, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		// Not fenced by the term: the handler's effects happened whoever holds the claim now, so the completion
		// is recorded by whoever finishes and never undone. It lands on whatever entry occupies the id (a
		// successor's claim keeps its expiry), and the release above refuses a completed entry.
		_ = claim;
		while (_processedMessages.TryGetValue(messageId, out var entry))
		{
			if (entry.Completed)
			{
				return Task.FromResult(true);
			}

			var completed = new ProcessedEntry
			{
				ClaimId = entry.ClaimId,
				MessageId = entry.MessageId,
				ProcessedAt = entry.ProcessedAt,
				ExpiresAt = entry.ExpiresAt,
				Completed = true,
			};

			if (_processedMessages.TryUpdate(messageId, completed, entry))
			{
				return Task.FromResult(true);
			}
		}

		return Task.FromResult(false);
	}

	/// <inheritdoc />
	public Task<bool> IsCompletedAsync(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		return Task.FromResult(
			_processedMessages.TryGetValue(messageId, out var entry) &&
			entry.Completed &&
			entry.ExpiresAt > _timeProvider.GetUtcNow());
	}

	/// <summary>
	/// Mints an opaque, unique ownership term for a newly installed entry.
	/// </summary>
	private static string NewClaimId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

	/// <inheritdoc />
	public Task<int> CleanupExpiredEntriesAsync(CancellationToken cancellationToken)
	{
		var now = _timeProvider.GetUtcNow();
		var removedCount = 0;

		// Capture the whole entry, not just the key. The scan and the removal are separate passes, so a
		// concurrent caller can replace an expired entry with a live claim in between; removing by key
		// alone would delete that live claim and let the message be admitted twice.
		var expired = new List<KeyValuePair<string, ProcessedEntry>>();

		// Identify expired entries
		foreach (var kvp in _processedMessages)
		{
			if (kvp.Value.ExpiresAt <= now)
			{
				expired.Add(kvp);
			}

			// Check for cancellation periodically (use expired.Count, not removedCount which is always 0 here)
			if (expired.Count % 100 == 0 && cancellationToken.IsCancellationRequested)
			{
				break;
			}
		}

		// Remove expired entries -- each only if it is still the exact entry the scan judged expired.
		foreach (var entry in expired)
		{
			if (_processedMessages.TryRemove(entry))
			{
				removedCount++;
				_ = Interlocked.Increment(ref _entriesExpired);
			}
		}

		if (removedCount > 0)
		{
			LogCleanedUpExpiredEntries(removedCount);
		}

		return Task.FromResult(removedCount);
	}

	/// <inheritdoc />
	public DeduplicationStatistics GetStatistics()
	{
		lock (_statsLock)
		{
			var entryCount = _processedMessages.Count;

			// Estimate memory usage (rough approximation) Each entry: string key (~40 bytes avg) + ProcessedEntry (~48 bytes) + dictionary
			// overhead (~32 bytes)
			const long estimatedBytesPerEntry = 120L;
			var estimatedMemoryBytes = entryCount * estimatedBytesPerEntry;

			return new DeduplicationStatistics
			{
				TrackedMessageCount = entryCount,
				TotalChecks = _totalChecks,
				DuplicatesDetected = _duplicatesDetected,
				EstimatedMemoryUsageBytes = estimatedMemoryBytes,
				CapturedAt = _timeProvider.GetUtcNow(),
			};
		}
	}

	/// <inheritdoc />
	public Task ClearAsync(CancellationToken cancellationToken)
	{
		var clearedCount = _processedMessages.Count;
		_processedMessages.Clear();

		LogClearedEntries(clearedCount);

		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public void Dispose()
	{
		_cleanupTimer?.Dispose();
		_cleanupGuard.Dispose();
		_meter.Dispose();
		_processedMessages.Clear();

		var finalStats = GetStatistics();
		LogDeduplicatorDisposed(finalStats, _uptime.Elapsed);
	}

	/// <summary>
	/// Throws a transient <see cref="DeduplicationCapacityExceededException"/> when the tracking map is at
	/// capacity. Routing both record-producing entry points (<see cref="IsDuplicateAsync"/> and
	/// <see cref="MarkProcessedAsync"/>) through this single guard makes "succeed without tracking"
	/// structurally inexpressible for them — the invariant is <i>never succeed without tracking</i>.
	/// </summary>
	private void EnsureCapacityOrThrow()
	{
		if (_maxTrackedEntries != int.MaxValue && _processedMessages.Count >= _maxTrackedEntries)
		{
			LogCapacityReached(_maxTrackedEntries);
			throw new DeduplicationCapacityExceededException(_maxTrackedEntries);
		}
	}

	/// <summary>
	/// Performs scheduled cleanup of expired entries.
	/// </summary>
	private async Task PerformScheduledCleanupAsync()
	{
		// Guard against concurrent timer callbacks -- skip if already running
		if (!_cleanupGuard.Wait(0))
		{
			return;
		}

		try
		{
			var removedCount = await CleanupExpiredEntriesAsync(CancellationToken.None).ConfigureAwait(false);

			if (removedCount > 0)
			{
				LogScheduledCleanupRemoved(removedCount);
			}

			// Log statistics periodically (every 10 cleanups)
			if (_entriesExpired % 50 == 0 && _entriesExpired > 0)
			{
				var stats = GetStatistics();
				LogDeduplicatorStats(stats);
			}
		}
		catch (Exception ex)
		{
			LogScheduledCleanupError(ex);
		}
		finally
		{
			_cleanupGuard.Release();
		}
	}

	/// <summary>
	/// Internal structure to track processed message information.
	/// </summary>
	/// <remarks>
	/// Instances are immutable and every write installs a fresh one, so reference identity means
	/// "the exact version I read". The removal paths rely on that: they use the value-comparing
	/// <c>TryRemove(KeyValuePair{TKey,TValue})</c> overload, which compares through
	/// <see cref="EqualityComparer{T}.Default"/> — reference equality for this type. Do not give this
	/// type value equality (do not convert it to a record or add <c>Equals</c>): two distinct claims
	/// that happened to share a timestamp would then compare equal, and a caller holding a stale entry
	/// could delete a live claim — the defect the comparing overload exists to prevent.
	/// </remarks>
	private sealed class ProcessedEntry
	{
		/// <summary>
		/// Gets the opaque term identifying the caller that installed this entry.
		/// </summary>
		/// <remarks>
		/// Drawn from a cryptographic RNG rather than derived from the timestamps, so it is unique by
		/// construction and stays valid even when a later write extends <see cref="ExpiresAt"/>. A term
		/// derived from the expiry would silently change underneath a live holder when that happens.
		/// </remarks>
		/// <value>The current <see cref="ClaimId"/> value.</value>
		public required string ClaimId { get; init; }

		/// <summary>
		/// Gets the message identifier.
		/// </summary>
		/// <value>The current <see cref="MessageId"/> value.</value>
		public required string MessageId { get; init; }

		/// <summary>
		/// Gets when the message was processed.
		/// </summary>
		/// <value>The current <see cref="ProcessedAt"/> value.</value>
		public required DateTimeOffset ProcessedAt { get; init; }

		/// <summary>
		/// Gets when this entry should expire.
		/// </summary>
		/// <value>The current <see cref="ExpiresAt"/> value.</value>
		public required DateTimeOffset ExpiresAt { get; init; }

		/// <summary>
		/// Gets a value indicating whether the holder finished handling the message; a claim still running reads false.
		/// </summary>
		/// <value><see langword="true"/> once the message was handled.</value>
		public bool Completed { get; init; }
	}

	// Source-generated logging methods
	[LoggerMessage(DeliveryEventId.DeduplicatorInitialized, LogLevel.Debug,
		"InMemoryDeduplicator initialized with cleanup interval: {CleanupInterval}")]
	private partial void LogDeduplicatorInitialized(TimeSpan cleanupInterval);

	[LoggerMessage(DeliveryEventId.DuplicateDetected, LogLevel.Trace,
		"Message {MessageId} detected as duplicate, expires at {ExpiresAt}")]
	private partial void LogDuplicateDetected(string messageId, DateTimeOffset expiresAt);

	[LoggerMessage(DeliveryEventId.ExpiredEntryRemoved, LogLevel.Trace,
		"Expired entry removed for message {MessageId}")]
	private partial void LogExpiredEntryRemoved(string messageId);

	[LoggerMessage(DeliveryEventId.MessageMarkedProcessed, LogLevel.Trace,
		"Message {MessageId} marked as processed, expires at {ExpiresAt}")]
	private partial void LogMessageMarkedProcessed(string messageId, DateTimeOffset expiresAt);

	[LoggerMessage(DeliveryEventId.CleanedUpExpiredEntries, LogLevel.Debug,
		"Cleaned up {RemovedCount} expired deduplication entries")]
	private partial void LogCleanedUpExpiredEntries(int removedCount);

	[LoggerMessage(DeliveryEventId.ClearedEntries, LogLevel.Information,
		"Cleared {ClearedCount} entries from in-memory deduplicator")]
	private partial void LogClearedEntries(int clearedCount);

	[LoggerMessage(DeliveryEventId.DeduplicatorDisposed, LogLevel.Information,
		"InMemoryDeduplicator disposed. Final stats: {Statistics}, Uptime: {Uptime}")]
	private partial void LogDeduplicatorDisposed(object statistics, TimeSpan uptime);

	[LoggerMessage(DeliveryEventId.ScheduledCleanupRemoved, LogLevel.Trace,
		"Scheduled cleanup removed {RemovedCount} expired entries")]
	private partial void LogScheduledCleanupRemoved(int removedCount);

	[LoggerMessage(DeliveryEventId.DeduplicatorStats, LogLevel.Information,
		"Deduplicator stats: {Statistics}")]
	private partial void LogDeduplicatorStats(object statistics);

	[LoggerMessage(DeliveryEventId.ScheduledCleanupError, LogLevel.Error,
		"Error during scheduled deduplication cleanup")]
	private partial void LogScheduledCleanupError(Exception ex);

	[LoggerMessage(DeliveryEventId.DeduplicatorCapacityReached, LogLevel.Warning,
		"InMemoryDeduplicator capacity reached ({MaxEntries} entries). Record-producing operations fail closed (transient) until cleanup or expiry reclaims space.")]
	private partial void LogCapacityReached(int maxEntries);
}
