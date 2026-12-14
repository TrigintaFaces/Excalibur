// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;

namespace Excalibur.Cdc.Firestore;

/// <summary>
/// Defines the contract for managing Firestore CDC position state.
/// </summary>
/// <remarks>
/// Extends the shared <see cref="ICdcStateStore"/> contract with Firestore-specific
/// strongly-typed position accessors.
/// </remarks>
public interface IFirestoreCdcStateStore : ICdcStateStore, IAsyncDisposable, IDisposable
{
	/// <summary>
	/// Gets the last saved position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>The last saved position, or null if no position exists.</returns>
	new Task<FirestoreCdcPosition?> GetPositionAsync(
		string processorName,
		CancellationToken cancellationToken);

	/// <summary>
	/// Saves the current position for a processor.
	/// </summary>
	/// <param name="processorName">The unique processor name.</param>
	/// <param name="position">The position to save.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>
	/// <see cref="CdcPositionSaveOutcome.Advanced"/> when the stored position now is <paramref name="position"/>,
	/// or <see cref="CdcPositionSaveOutcome.Contended"/> when the transaction was aborted by a concurrent writer,
	/// so nothing was decided and the stored position did not move.
	/// </returns>
	/// <remarks>
	/// <b>A caller MUST treat anything other than <see cref="CdcPositionSaveOutcome.Advanced"/> as not saved</b>,
	/// testing for that member by name rather than by excluding the refusals. Deciding success by exclusion makes
	/// every member added later a success, and <see cref="CdcPositionSaveOutcome.Unknown"/> — the value an
	/// unassigned field or a <c>default</c> produces — would then assert a checkpoint that was never written.
	/// </remarks>
	/// <exception cref="FirestoreStalePositionException">
	/// The stored watermark is later than <paramref name="position"/>, so the monotonic guard refused the write.
	/// The exception carries this store's reading of both positions, which a returned value cannot; the
	/// <see cref="ICdcStateStore"/> overload reports the same case as
	/// <see cref="CdcPositionSaveOutcome.RefusedAsStale"/>.
	/// </exception>
	Task<CdcPositionSaveOutcome> SavePositionAsync(
		string processorName,
		FirestoreCdcPosition position,
		CancellationToken cancellationToken);
}

/// <summary>
/// Represents a CDC state entry for Firestore position tracking.
/// </summary>
public sealed class FirestoreCdcStateEntry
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
