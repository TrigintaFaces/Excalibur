// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.EventSourcing.Redis;

/// <summary>
/// Configuration options for the Redis event store.
/// </summary>
public sealed class RedisEventStoreOptions
{
	/// <summary>
	/// Gets or sets the Redis connection string.
	/// </summary>
	/// <value>The Redis connection string.</value>
	[Required]
	public string ConnectionString { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the key prefix for event streams.
	/// </summary>
	/// <value>The key prefix for event streams. Defaults to "es".</value>
	public string StreamKeyPrefix { get; set; } = "es";

	/// <summary>
	/// Gets or sets the Redis database index.
	/// </summary>
	/// <value>The database index. Defaults to -1 (default database).</value>
	[Range(-1, 15)]
	public int DatabaseIndex { get; set; } = -1;

	/// <summary>
	/// Gets or sets the default batch size for reading events from Redis streams.
	/// </summary>
	/// <value>The default batch size. Defaults to 100.</value>
	[Range(1, int.MaxValue)]
	public int DefaultBatchSize { get; set; } = 100;

	/// <summary>
	/// Gets or sets how many of a stream's most recent appends stay recognisable as retries.
	/// </summary>
	/// <remarks>
	/// <para>
    /// A companion sorted set records complete ordered event identifiers and the original expected version
    /// after the event writes and version update succeed. An exact retry within the same tenant and stream
    /// can use that receipt to recover the earlier result after a lost acknowledgement. Anonymous batches
    /// do not produce receipts. A receipt does not establish payload equality, permanent identifier ownership,
    /// or durability beyond the configured Redis persistence and retention guarantees.
	/// </para>
	/// <para>
	/// An exact retry of any of the last <em>N</em> identifiable appends to a stream is recognised, however many other writers
	/// appended in between. A retry older than that is reported as a concurrency conflict — the same answer
	/// a caller minting fresh identifiers per attempt receives, and the reason a caller must be idempotent
	/// downstream rather than relying on this window alone.
	/// </para>
	/// <para>
    /// The window bounds receipt count, not bytes. Each receipt contains the original expected version
    /// and complete ordered event-ID list, so memory also depends on batch sizes and identifier lengths.
    /// Choose the window from the retry horizon and workload rather than assuming compact sorted-set storage.
	/// </para>
	/// </remarks>
	/// <value>The number of recent appends per stream that remain recognisable. Defaults to 64.</value>
	[Range(1, 1024)]
	public int RetryRecognitionWindow { get; set; } = 64;
}
