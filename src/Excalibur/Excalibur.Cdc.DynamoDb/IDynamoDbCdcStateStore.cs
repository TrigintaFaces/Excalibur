// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;

namespace Excalibur.Cdc.DynamoDb;

/// <summary>
/// Defines the contract for managing DynamoDB CDC position state.
/// </summary>
/// <remarks>
/// Extends the shared <see cref="ICdcStateStore"/> contract with DynamoDB-specific
/// strongly-typed position accessors.
/// </remarks>
public interface IDynamoDbCdcStateStore : ICdcStateStore, IAsyncDisposable, IDisposable
{
	/// <summary>
	/// Gets the last saved position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>The last saved position, or null if no position exists.</returns>
	new Task<DynamoDbCdcPosition?> GetPositionAsync(
		string processorName,
		CancellationToken cancellationToken);

	/// <summary>
	/// Saves the current position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="position">The position to save.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>
	/// <see cref="CdcPositionSaveOutcome.Advanced"/> when the stored position now is <paramref name="position"/>;
	/// <see cref="CdcPositionSaveOutcome.RefusedAsStale"/> when the stored position is already at or beyond it on
	/// every shard it names, so nothing was written; or <see cref="CdcPositionSaveOutcome.Contended"/> when the
	/// compare-and-set lost to a concurrent writer for its whole retry budget and nothing was decided.
	/// </returns>
	/// <remarks>
	/// <b>A caller MUST treat anything other than <see cref="CdcPositionSaveOutcome.Advanced"/> as not saved</b>,
	/// testing for that member by name rather than by excluding the refusals. Deciding success by exclusion makes
	/// every member added later a success, and <see cref="CdcPositionSaveOutcome.Unknown"/> — the value an
	/// unassigned field or a <c>default</c> produces — would then assert a checkpoint that was never written.
	/// </remarks>
	Task<CdcPositionSaveOutcome> SavePositionAsync(
		string processorName,
		DynamoDbCdcPosition position,
		CancellationToken cancellationToken);

	/// <summary>
	/// Deletes the saved position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	new Task DeletePositionAsync(
		string processorName,
		CancellationToken cancellationToken);
}

/// <summary>
/// Represents a CDC state entry for DynamoDB position tracking.
/// </summary>
public sealed class DynamoDbCdcStateEntry
{
	/// <summary>
	/// Gets or sets the processor name.
	/// </summary>
	public string ProcessorName { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the serialized position (base64).
	/// </summary>
	public string PositionData { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets when this state was last updated.
	/// </summary>
	public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

	/// <summary>
	/// Gets or sets the total number of events processed.
	/// </summary>
	public long EventCount { get; set; }
}
