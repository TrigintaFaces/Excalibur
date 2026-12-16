// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;

namespace Excalibur.Cdc.CosmosDb;

/// <summary>
/// Defines the contract for managing CosmosDb CDC continuation token state.
/// </summary>
/// <remarks>
/// Extends the shared <see cref="ICdcStateStore"/> contract with CosmosDb-specific
/// strongly-typed position accessors.
/// </remarks>
public interface ICosmosDbCdcStateStore : ICdcStateStore, IAsyncDisposable, IDisposable
{
	/// <summary>
	/// Gets the last saved CosmosDb-typed position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>The last saved position, or null if no position exists.</returns>
	new Task<CosmosDbCdcPosition?> GetPositionAsync(
		string processorName,
		CancellationToken cancellationToken);

	/// <summary>
	/// Saves the current CosmosDb-typed position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="position">The position to save.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>
	/// <see cref="CdcPositionSaveOutcome.Advanced"/> when the stored position now is <paramref name="position"/>,
	/// or <see cref="CdcPositionSaveOutcome.Contended"/> when a concurrent writer kept the write from applying,
	/// so nothing was decided and the stored position did not move.
	/// </returns>
	/// <remarks>
	/// <b>A caller MUST treat anything other than <see cref="CdcPositionSaveOutcome.Advanced"/> as not saved</b>,
	/// testing for that member by name rather than by excluding the refusals. Deciding success by exclusion makes
	/// every member added later a success, and <see cref="CdcPositionSaveOutcome.Unknown"/> — the value an
	/// unassigned field or a <c>default</c> produces — would then assert a checkpoint that was never written.
	/// </remarks>
	/// <exception cref="CdcLeadershipSupersededException">
	/// Another instance holds this processor's lease, so the fenced write did not apply. A superseded instance
	/// must stop rather than carry on, which is why this case throws instead of being returned.
	/// </exception>
	Task<CdcPositionSaveOutcome> SavePositionAsync(
		string processorName,
		CosmosDbCdcPosition position,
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
/// Represents a CDC state entry for CosmosDb position tracking.
/// </summary>
public sealed class CosmosDbCdcStateEntry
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
