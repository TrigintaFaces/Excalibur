// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Compliance;

/// <summary>
/// The capability of an erasure store to seal a data subject while an erasure enumerates and destroys the
/// subject's keys, so that a completion is never recorded over key material a writer was told it may use.
/// </summary>
/// <remarks>
/// <para>
/// A store presents this through <see cref="IErasureStore.GetService"/>. It may do so only when it is also
/// the deployment's <see cref="IKeyMintLedger"/>: the seal, the subject's epoch and the mint rows must be
/// read and written together, which is possible only in one store.
/// </para>
/// <para>
/// <b>What every member must hold, however many statements it takes.</b> Each decision is made on ONE read
/// of the seal row taken inside the call, and the write that follows from it is made in the same statement or
/// the same transaction as that read: a member never decides on a seal it read in an earlier call. Every
/// write an erasure makes while sealed presents the holder and the epoch again, so a seal that changed hands
/// refuses it. The steps on the writer's side are <see cref="IKeyMintLedger.RecordMintIntentAsync"/> and
/// <see cref="IKeyMintLedger.MarkMintedAsync"/>, held to the same rule. A store held in memory does each under
/// one lock; the shipped SQL stores do each in one statement, or in one batch or transaction in which exactly
/// one statement decides.
/// </para>
/// <para>
/// <b>A recorded seal always names a request some executor will claim again.</b> Every write that takes an
/// erasure request out of its run — any status write, and the completion — clears that request's seal in
/// the same transaction. A seal therefore outlives its erasure only when the process stopped mid-pass, and
/// that request is still in its run and is offered again when its claim lapses.
/// </para>
/// <para>
/// <b>The state.</b> Per owner and data subject: an epoch, starting at zero, and at most one seal naming the
/// claim that holds it. A subject is sealed while a seal is recorded, whether or not its lease has lapsed. A
/// lapse does not release a seal; it only lets another erasure take it.
/// </para>
/// </remarks>
public interface IErasureSubjectSealStore
{
	/// <summary>
	/// Seals the request's data subject for the holder of the request's claim and raises the subject's epoch
	/// by one.
	/// </summary>
	/// <param name="requestId">The erasure request the caller is executing.</param>
	/// <param name="owner">The owner the subject's key handles were derived from.</param>
	/// <param name="dataSubjectIdHash">The data subject's pseudonymisation token.</param>
	/// <param name="claimIdentity">The identity of the claim the caller holds on the request.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see cref="ErasureSealOutcome.Granted"/> with the seal when the subject was unsealed, or was sealed by
	/// a claim whose lease has lapsed by the STORE's clock, read inside the same step, or by this same
	/// claim already: a holder whose release did not reach the store seals again, at the next epoch.
	/// <see cref="ErasureSealOutcome.HeldByAnother"/> when another claim's seal with a live lease is
	/// recorded. <see cref="ErasureSealOutcome.ClaimLost"/> when the request does not carry
	/// <paramref name="claimIdentity"/>.
	/// </returns>
	/// <remarks>
	/// The seal's lease is the lease of the request's claim as it stands when the seal is taken: it lapses at
	/// the instant the claim does, so the execution that re-claims a stopped request can take the seal at
	/// once. It is not renewed. A seal taken after the claim has already lapsed is lapsed from the start:
	/// its holder keeps it until another erasure of the subject takes it.
	/// </remarks>
	Task<ErasureSealResult> SealAsync(
		Guid requestId,
		TenantId owner,
		string dataSubjectIdHash,
		string claimIdentity,
		CancellationToken cancellationToken);

	/// <summary>
	/// Lists every key handle recorded for the sealed subject, and abandons the mint intents that never
	/// completed.
	/// </summary>
	/// <param name="seal">The seal the caller holds.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// The complete snapshot, with every intent that was neither confirmed nor already abandoned reported as
	/// abandoned; or <see langword="null"/> when the subject is no longer sealed by this claim at this
	/// epoch, in which case nothing was read for the caller and nothing changed.
	/// </returns>
	/// <remarks>
	/// Abandoning an intent and a writer confirming it are two writes to one row: exactly one of them takes
	/// effect first, and the other then sees its result. An abandoned row is still listed, because a key may
	/// exist behind it.
	/// </remarks>
	Task<MintLedgerSnapshot?> ListHandlesAsync(ErasureSealGrant seal, CancellationToken cancellationToken);

	/// <summary>
	/// Stages the generation about to be destroyed, only while the caller still holds the seal.
	/// </summary>
	/// <param name="seal">The seal the caller holds.</param>
	/// <param name="requestId">The request whose pass is about to destroy the key.</param>
	/// <param name="keyHandle">The key handle whose material is about to be destroyed.</param>
	/// <param name="keyGeneration">The generation of the material about to be destroyed.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see cref="ErasureJournalWriteOutcome.Applied"/> when staged;
	/// <see cref="ErasureJournalWriteOutcome.SealLost"/> or <see cref="ErasureJournalWriteOutcome.ClaimLost"/>
	/// when the caller no longer holds the seal or the claim, in which case nothing was staged and the key
	/// must not be sent for destruction.
	/// </returns>
	/// <exception cref="KeyNotFoundException">No such request exists in this tenant.</exception>
	Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
		ErasureSealGrant seal,
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		CancellationToken cancellationToken);

	/// <summary>
	/// Records the completion of the request and releases the seal, only while the caller still holds the
	/// seal and no mint intent for the subject is unresolved.
	/// </summary>
	/// <param name="seal">The seal the caller holds.</param>
	/// <param name="requestId">The request being completed.</param>
	/// <param name="keysDeleted">The number of keys destroyed.</param>
	/// <param name="recordsAffected">The number of records affected.</param>
	/// <param name="certificateId">The identifier the completion certificate will carry.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see cref="ErasureWriteOutcome.Applied"/> when the completion is recorded and the seal released, both
	/// or neither. <see cref="ErasureWriteOutcome.SealLost"/> when the subject is not sealed by this claim
	/// at this epoch; <see cref="ErasureWriteOutcome.ClaimLost"/> when the request no longer carries the
	/// claim; <see cref="ErasureWriteOutcome.MintInFlight"/> when a mint intent for the subject is neither
	/// confirmed nor abandoned. In those three nothing is recorded and no seal is released.
	/// </returns>
	/// <exception cref="KeyNotFoundException">
	/// The request does not exist in this tenant, or is not in a status a completion may be recorded from.
	/// </exception>
	Task<ErasureWriteOutcome> RecordCompletionAsync(
		ErasureSealGrant seal,
		Guid requestId,
		int keysDeleted,
		int recordsAffected,
		Guid certificateId,
		CancellationToken cancellationToken);

	/// <summary>
	/// Reads whether the caller still holds the seal: the same claim, at the same epoch.
	/// </summary>
	/// <param name="seal">The seal the caller holds.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns><see langword="true"/> while the subject is sealed by this claim at this epoch.</returns>
	/// <remarks>
	/// An erasure asks this immediately before each call that destroys a key, and stops when the answer is
	/// <see langword="false"/>. It is a read followed by an act at another system, so one key-store call can
	/// still follow a seal that was lost in between; nothing at this store can close that.
	/// </remarks>
	Task<bool> IsHeldAsync(ErasureSealGrant seal, CancellationToken cancellationToken);

	/// <summary>
	/// Releases the seal without recording a completion.
	/// </summary>
	/// <param name="seal">The seal the caller holds.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> when the caller's seal was released; <see langword="false"/> when the subject
	/// was not sealed by this claim at this epoch, in which case nothing changed. The epoch never moves here.
	/// </returns>
	Task<bool> ReleaseAsync(ErasureSealGrant seal, CancellationToken cancellationToken);
}
