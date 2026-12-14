// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.DataProcessing;

/// <summary>
/// Represents a data task request stored in the system for processing.
/// </summary>
/// <remarks> A data task request is used to track the progress and state of a processing job for a specific record type. </remarks>
public sealed class DataTaskRequest
{
    /// <summary>Gets the immutable historical window, or null for ordinary processing.</summary>
    /// <value>The persisted backfill window used on every retry.</value>
    public BackfillWindow? BackfillWindow { get; init; }

	/// <summary>
	/// Gets the unique identifier for the data task.
	/// </summary>
	/// <value> A <see cref="Guid" /> representing the ID of the data task. </value>
	public Guid DataTaskId { get; init; } = Guid.NewGuid();

	/// <summary>
	/// Gets the timestamp when the data task request was created.
	/// </summary>
	/// <value> A <see cref="DateTimeOffset" /> in UTC representing the creation time of the data task. </value>
	public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

	/// <summary>
	/// Gets the type of record associated with the data task request.
	/// </summary>
	/// <value> A string representing the record type for the task. </value>
	/// <remarks> The record type corresponds to the type of data the task processes. It must not be empty. </remarks>
	public string RecordType { get; init; } = string.Empty;

	/// <summary>
	/// Gets the number of observed processing failures charged to the data task.
	/// </summary>
	/// <value> An integer representing observed failures; host cancellation and process crashes do not increment it. </value>
	public int Attempts { get; init; }

	/// <summary>
	/// Gets the maximum number of processing attempts allowed for the data task.
	/// </summary>
	/// <value> An integer representing the maximum allowed processing attempts. </value>
	public int MaxAttempts { get; init; }

	/// <summary>
	/// Gets the cumulative number of successful record-processing attempts checkpointed for this task.
	/// </summary>
	/// <value> A long counting successful processing attempts, including repeated work after page replay and already-covered backfill records. </value>
	public long CompletedCount { get; init; }

	/// <summary>
	/// Gets the opaque cursor identifying the highest position that the producer has
	/// queried up to. This is a transient bookmark — it is NOT durable across crashes.
	/// </summary>
	/// <value> The fetch cursor string, or <see langword="null"/> if fetching has not started. </value>
	public string? FetchCursor { get; init; }

	/// <summary>
	/// Gets the opaque cursor identifying the last position that was durably processed.
	/// On crash recovery, the fetch cursor resets to this value so no records are skipped.
	/// </summary>
	/// <value> The processed cursor string, or <see langword="null"/> if processing has not started. </value>
	public string? ProcessedCursor { get; init; }
}
