// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Saga;

/// <summary>
/// Configuration options for the saga pattern.
/// </summary>
/// <remarks>
/// Optimistic concurrency is always enforced: every saga store performs a version-gated write and throws
/// <see cref="Excalibur.Data.ConcurrencyException"/> on a stale-version save. It is not configurable.
/// </remarks>
public sealed class SagaOptions
{
	/// <summary>
	/// Gets or sets the maximum number of concurrent saga operations.
	/// </summary>
	/// <value>The maximum concurrency, default is 10.</value>
	[Range(1, int.MaxValue)]
	public int MaxConcurrency { get; set; } = 10;

	/// <summary>
	/// Gets or sets the default timeout for saga operations.
	/// </summary>
	/// <value>The default timeout, default is 30 minutes.</value>
	public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromMinutes(30);

	/// <summary>
	/// Gets or sets the retention period for completed sagas before cleanup.
	/// </summary>
	/// <value>The saga retention period, default is 30 days.</value>
	public TimeSpan SagaRetentionPeriod { get; set; } = TimeSpan.FromDays(30);

	/// <summary>
	/// Gets or sets the longest interval after a saga completes within which its start event can still be
	/// delivered again (a dead-letter replay, an outbox republish, a broker redelivery).
	/// </summary>
	/// <remarks>
	/// A completed saga's stored state is what refuses a redelivered start event. Once the purge deletes it,
	/// the next start event for that saga id creates fresh state and runs the completed process again. So
	/// when <see cref="EnableAutomaticCleanup"/> is <see langword="true"/>, <see cref="SagaRetentionPeriod"/>
	/// must be at least this window, and a configuration that purges sooner is refused at startup. Set it to
	/// the longest redelivery horizon of your deployment; lower it only if no start event can arrive later.
	/// </remarks>
	/// <value>
	/// The minimum period a completed saga's state must survive so that a redelivered start event is
	/// still refused. The duration actually achieved is <see cref="SagaRetentionPeriod"/>; this value is
	/// the floor that configuration must satisfy, not a ceiling that shortens it. Default is 14 days.
	/// </value>
	public TimeSpan CompletedSagaDedupWindow { get; set; } = TimeSpan.FromDays(14);

	/// <summary>
	/// Gets or sets whether to enable automatic cleanup of completed sagas.
	/// </summary>
	/// <remarks>
	/// When <see langword="true"/>, a hosted background service periodically invokes the purge primitive
	/// <see cref="Excalibur.Dispatch.Messaging.ISagaStore.PurgeCompletedBeforeAsync"/> on
	/// <see cref="CleanupInterval"/>, deleting completed sagas older than <see cref="SagaRetentionPeriod"/>.
	/// When <see langword="false"/> (the default) no background purge runs; the purge primitive remains
	/// available to call from your own scheduler. The configured saga store must support purge-by-age.
	/// </remarks>
	/// <value><see langword="true"/> to enable automatic periodic cleanup; default <see langword="false"/>.</value>
	public bool EnableAutomaticCleanup { get; set; }

	/// <summary>
	/// Gets or sets the interval between cleanup cycles.
	/// </summary>
	/// <value>The cleanup interval, default is 1 hour.</value>
	public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);

	/// <summary>
	/// Gets or sets the total local attempt ceiling for a saga event, including the initial attempt.
	/// </summary>
	/// <remarks>
    /// Further attempts require a transient or uncertain shared failure classification. Permanent,
    /// poison and unknown failures stop without automatic replay; caller cancellation is not retried.
    /// Values below one still permit one initial attempt.
    /// </remarks>
    /// <value>The total local attempt ceiling, default is 3.</value>
	[Range(0, 100)]
	public int MaxAttempts { get; set; } = 3;

	/// <summary>
	/// Gets or sets the delay between retry attempts.
	/// </summary>
	/// <value>The retry delay, default is 1 minute.</value>
	public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}
