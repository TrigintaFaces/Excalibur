// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.Testing.Conformance;

/// <content>
/// The arms that hold a store to each atomic step of the erasure subject seal.
/// </content>
public abstract partial class ErasureStoreConformanceTestKit
{
	/// <summary>
	/// Gets a value indicating whether the store under test presents <see cref="IErasureSubjectSealStore"/>.
	/// </summary>
	/// <value>
	/// <see langword="false"/> by default. A suite for a store that presents the capability overrides this to
	/// <see langword="true"/>; the seal arms fail when the declaration and the store disagree, in either
	/// direction, so the capability can neither ship unexercised nor be claimed and absent.
	/// </value>
	protected virtual bool PresentsSubjectSeal => false;

	/// <summary>
	/// Verifies that a seal is granted to one erasure at a time, raises the epoch by one each time it is taken,
	/// and is cleared by its holder's release without moving the epoch.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the seal and its release.</returns>
	public virtual async Task SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken()
	{
		var fixture = await SealFixtureAsync(nameof(SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken))
			.ConfigureAwait(false);
		if (fixture is not { } f)
		{
			return;
		}

		var first = await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
			.ConfigureAwait(false);

		if (first.Outcome != ErasureSealOutcome.Granted || first.Grant is null)
		{
			throw new TestFixtureAssertionException(
				$"Sealing an unsealed data subject for the holder of the request's claim answered {first.Outcome}. "
				+ "It must be granted, or no erasure of the subject can ever run.");
		}

		// SAFETY. A second erasure of the same subject is refused while the first seal's lease is live, and
		// is told which request holds it.
		var second = await f.Seals.SealAsync(f.SecondRequest, FirstOwnerId, f.Subject, f.SecondClaim, CancellationToken.None)
			.ConfigureAwait(false);

		if (second.Outcome != ErasureSealOutcome.HeldByAnother || second.HeldByRequestId != f.FirstRequest)
		{
			throw new TestFixtureAssertionException(
				$"Sealing a subject another erasure holds under a live lease answered {second.Outcome} naming "
				+ $"request '{second.HeldByRequestId}'. It must answer HeldByAnother and name the holding request: "
				+ "two erasures sealed at once each enumerate and certify as if alone.");
		}

		var stranger = await f.Seals.SealAsync(f.SecondRequest, FirstOwnerId, NewSubjectHash(), "not-the-claim", CancellationToken.None)
			.ConfigureAwait(false);

		if (stranger.Outcome != ErasureSealOutcome.ClaimLost)
		{
			throw new TestFixtureAssertionException(
				$"Sealing with an identity the request does not carry answered {stranger.Outcome}. Only the holder "
				+ "of a request's claim may seal on its behalf.");
		}

		if (!await f.Seals.ReleaseAsync(first.Grant, CancellationToken.None).ConfigureAwait(false)
			|| await f.Seals.IsHeldAsync(first.Grant, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"The holder's release did not clear its seal. A seal that cannot be released refuses key "
				+ "provisioning for the subject for ever.");
		}

		if (await f.Seals.ReleaseAsync(first.Grant, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException("Releasing a seal that is no longer held answered true.");
		}

		// LIVENESS, and the epoch. After the release a writer is admitted, and it reads the epoch the seal
		// set: a release never moves it.
		var readAfterRelease = await f.Ledger
			.RecordMintIntentAsync(NewHandle(), FirstOwnerId, f.Subject, CancellationToken.None).ConfigureAwait(false);

		if (readAfterRelease != first.Grant.Epoch)
		{
			throw new TestFixtureAssertionException(
				$"After a seal at epoch {first.Grant.Epoch} was released, a writer read epoch {readAfterRelease}. "
				+ "The epoch moves when a seal is taken and never when one is released.");
		}

		var again = await f.Seals.SealAsync(f.SecondRequest, FirstOwnerId, f.Subject, f.SecondClaim, CancellationToken.None)
			.ConfigureAwait(false);

		if (again.Grant?.Epoch != first.Grant.Epoch + 1)
		{
			throw new TestFixtureAssertionException(
				$"The seal taken after epoch {first.Grant.Epoch} carries epoch {again.Grant?.Epoch}. Every taking "
				+ "of the seal raises the epoch by exactly one; a writer that read the earlier epoch must be "
				+ "able to tell a seal was taken since.");
		}

		// LIVENESS. The holder seals again under the same claim -- as an erasure does when its release did
		// not reach the store -- and is granted at the next epoch. Refusing it would turn an erasure away
		// from its own seal.
		var resealed = await f.Seals.SealAsync(f.SecondRequest, FirstOwnerId, f.Subject, f.SecondClaim, CancellationToken.None)
			.ConfigureAwait(false);

		if (resealed.Grant?.Epoch != again.Grant.Epoch + 1
			|| await f.Seals.IsHeldAsync(again.Grant, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				$"Sealing again under the claim that already holds the seal answered {resealed.Outcome} at epoch "
				+ $"{resealed.Grant?.Epoch}. It must be granted at epoch {again.Grant.Epoch + 1}, and the earlier "
				+ "grant must no longer be held.");
		}

		_ = await f.Seals.ReleaseAsync(resealed.Grant, CancellationToken.None).ConfigureAwait(false);
	}

	/// <summary>
	/// Verifies that a seal whose lease has lapsed is taken over, and that the erasure it was taken from can
	/// then neither enumerate, stage, complete nor release.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the takeover.</returns>
	public virtual async Task SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything()
	{
		var fixture = await SealFixtureAsync(
			nameof(SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything),
			firstClaimDuration: TimeSpan.Zero).ConfigureAwait(false);
		if (fixture is not { } f)
		{
			return;
		}

		var handle = NewHandle();
		var epoch = await f.Ledger.RecordMintIntentAsync(handle, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);
		_ = await f.Ledger.MarkMintedAsync(handle, epoch, CancellationToken.None).ConfigureAwait(false);

		// The first holder's claim was granted with no duration, so its seal is lapsed by the store's own
		// clock as soon as it is taken. That is the only lever a store-agnostic arm has on a lease.
		var stopped = (await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant
			?? throw new TestFixtureAssertionException("The first seal was not granted, so the takeover cannot be arranged.");

		// A LAPSED SEAL IS STILL A SEAL FOR A WRITER. The lapse lets another erasure take it; it does not let
		// a writer through, or a slow holder would certify over a key provisioned behind its back.
		await ExpectSealedRefusalAsync(
			() => f.Ledger.RecordMintIntentAsync(NewHandle(), FirstOwnerId, f.Subject, CancellationToken.None),
			"A writer was admitted to a subject whose seal had lapsed but had not been released.").ConfigureAwait(false);

		// LIVENESS. The holder that stopped is replaced.
		var successor = (await f.Seals.SealAsync(f.SecondRequest, FirstOwnerId, f.Subject, f.SecondClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant;

		if (successor is null || successor.Epoch != stopped.Epoch + 1)
		{
			throw new TestFixtureAssertionException(
				"A seal whose lease had lapsed by the store's clock was not taken over at the next epoch. An "
				+ "erasure that stops while sealed would then refuse key provisioning for its subject for ever.");
		}

		// SAFETY, four ways. The superseded erasure presents a seal it no longer holds.
		if (await f.Seals.IsHeldAsync(stopped, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException("A superseded seal still reads as held.");
		}

		if (await f.Seals.ListHandlesAsync(stopped, CancellationToken.None).ConfigureAwait(false) is not null)
		{
			throw new TestFixtureAssertionException(
				"A superseded erasure was given an enumeration. It would destroy from a set read after its "
				+ "successor took over, including a key written after that successor certified.");
		}

		var staged = await f.Seals
			.StageKeyDestructionAsync(stopped, f.FirstRequest, handle, "generation-1", CancellationToken.None)
			.ConfigureAwait(false);

		if (staged != ErasureJournalWriteOutcome.SealLost)
		{
			throw new TestFixtureAssertionException(
				$"A superseded erasure staging a destruction was answered {staged}. It must be SealLost with "
				+ "nothing staged: the staged row is what precedes the call that destroys the key.");
		}

		var completed = await f.Seals
			.RecordCompletionAsync(stopped, f.FirstRequest, 1, 0, Guid.NewGuid(), CancellationToken.None)
			.ConfigureAwait(false);

		if (completed != ErasureWriteOutcome.SealLost
			|| (await f.Store.GetStatusAsync(f.FirstRequest, CancellationToken.None).ConfigureAwait(false))?.Status
				== ErasureRequestStatus.Completed)
		{
			throw new TestFixtureAssertionException(
				$"A superseded erasure recording its completion was answered {completed}. It must be SealLost and "
				+ "leave the request uncompleted: a completion is a statement about the subject at an instant the "
				+ "superseded erasure no longer speaks for.");
		}

		if (await f.Seals.ReleaseAsync(stopped, CancellationToken.None).ConfigureAwait(false)
			|| !await f.Seals.IsHeldAsync(successor, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A superseded erasure's release cleared its successor's seal. A release clears the holder's own "
				+ "seal and no other, or a writer is admitted while the successor is still destroying keys.");
		}

		// And the successor is unharmed: it enumerates and completes.
		if (await f.Seals.ListHandlesAsync(successor, CancellationToken.None).ConfigureAwait(false) is not { } listed
			|| !listed.Minted.Contains(handle, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException("The erasure holding the seal could not enumerate the subject's handles.");
		}

		var done = await f.Seals
			.RecordCompletionAsync(successor, f.SecondRequest, 1, 0, Guid.NewGuid(), CancellationToken.None)
			.ConfigureAwait(false);

		if (done != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException($"The erasure holding the seal could not complete: {done}.");
		}
	}

	/// <summary>
	/// Verifies that recording a mint intent for a sealed subject is refused by name and creates nothing.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the refusal.</returns>
	public virtual async Task SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing()
	{
		var fixture = await SealFixtureAsync(nameof(SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing))
			.ConfigureAwait(false);
		if (fixture is not { } f)
		{
			return;
		}

		// An intent its writer was refused on, so the row is abandoned before the seal is taken.
		var abandoned = NewHandle();
		var staleEpoch = await f.Ledger.RecordMintIntentAsync(abandoned, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);
		_ = await f.Ledger.MarkMintedAsync(abandoned, staleEpoch + 1, CancellationToken.None).ConfigureAwait(false);

		var seal = (await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant
			?? throw new TestFixtureAssertionException("The seal was not granted, so the refusal cannot be arranged.");

		var refusedHandle = NewHandle();
		var refusal = await ExpectSealedRefusalAsync(
			() => f.Ledger.RecordMintIntentAsync(refusedHandle, FirstOwnerId, f.Subject, CancellationToken.None),
			"A mint intent was recorded for a sealed data subject. The erasure holding the seal has already "
			+ "enumerated, so a key created behind that intent is one its completion does not cover.").ConfigureAwait(false);

		if (refusal.ErasureRequestId != f.FirstRequest)
		{
			throw new TestFixtureAssertionException(
				$"The refusal names erasure request '{refusal.ErasureRequestId}', not the one holding the seal. An "
				+ "operator whose writes stay refused has only that identifier to act on.");
		}

		_ = await ExpectSealedRefusalAsync(
			() => f.Ledger.RecordMintIntentAsync(abandoned, FirstOwnerId, f.Subject, CancellationToken.None),
			"An abandoned intent was accepted for a sealed data subject.").ConfigureAwait(false);

		var snapshot = await f.Ledger.ListHandlesAsync(FirstOwnerId, f.Subject, CancellationToken.None).ConfigureAwait(false);

		if (snapshot.All.Contains(refusedHandle, StringComparer.Ordinal)
			|| snapshot.PendingMint.Contains(abandoned, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A refused intent left a row, or re-armed an abandoned one. A refusal that creates anything "
				+ "leaves a pending intent the sealed erasure never saw, and its completion is then withheld.");
		}

		// LIVENESS. The refusal is retryable: the same write is admitted once the seal is released.
		_ = await f.Seals.ReleaseAsync(seal, CancellationToken.None).ConfigureAwait(false);
		_ = await f.Ledger.RecordMintIntentAsync(refusedHandle, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Verifies that a mint is validated only when the subject's epoch is the one read with the intent and the
	/// subject is unsealed, and that a refused validation abandons the writer's own intent.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the validation.</returns>
	public virtual async Task SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal()
	{
		var fixture = await SealFixtureAsync(nameof(SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal))
			.ConfigureAwait(false);
		if (fixture is not { } f)
		{
			return;
		}

		// A handle that already exists and is confirmed, re-used by the second write below: re-using it
		// changes no row, which is the write a fence built on row changes cannot see.
		var existing = NewHandle();
		var first = await f.Ledger.RecordMintIntentAsync(existing, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);

		if (!await f.Ledger.MarkMintedAsync(existing, first, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A mint for a subject no erasure has ever sealed was not validated. With no erasure running a "
				+ "writer must provision exactly as it did before the seal existed.");
		}

		var fresh = NewHandle();
		var readBeforeSeal = await f.Ledger.RecordMintIntentAsync(existing, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);
		_ = await f.Ledger.RecordMintIntentAsync(fresh, FirstOwnerId, f.Subject, CancellationToken.None).ConfigureAwait(false);

		// A SEAL COMES AND GOES between the intent and the validation. The subject is unsealed again when the
		// writer validates, so only the epoch can tell it that its key may have been destroyed in between.
		var seal = (await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant
			?? throw new TestFixtureAssertionException("The seal was not granted, so the validation cannot be arranged.");
		_ = await f.Seals.ReleaseAsync(seal, CancellationToken.None).ConfigureAwait(false);

		if (await f.Ledger.MarkMintedAsync(existing, readBeforeSeal, CancellationToken.None).ConfigureAwait(false)
			|| await f.Ledger.MarkMintedAsync(fresh, readBeforeSeal, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A mint was validated at an epoch a seal has since moved. Between the intent and the validation "
				+ "an erasure sealed the subject and may have destroyed the key the writer holds; the writer "
				+ "would be told it may use a destroyed key, and what it then writes reads back as erased.");
		}

		var snapshot = await f.Ledger.ListHandlesAsync(FirstOwnerId, f.Subject, CancellationToken.None).ConfigureAwait(false);

		if (!snapshot.Abandoned.Contains(fresh, StringComparer.Ordinal)
			|| snapshot.PendingMint.Contains(fresh, StringComparer.Ordinal)
			|| !snapshot.Minted.Contains(existing, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A refused validation did not abandon the writer's own pending intent, or disturbed a row that "
				+ "was already confirmed. A refusal that leaves the intent pending withholds every later "
				+ "completion for the subject until an erasure adopts it.");
		}

		// LIVENESS. The retry reads the new epoch and is validated, and it confirms the abandoned row.
		var retried = await f.Ledger.RecordMintIntentAsync(fresh, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);

		if (retried != seal.Epoch || !await f.Ledger.MarkMintedAsync(fresh, retried, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A writer that retried after the seal was released was not validated. The refusal is meant to "
				+ "be retried.");
		}

		// AND WHILE SEALED the validation is refused whatever epoch is presented.
		var sealedAgain = (await f.Seals.SealAsync(f.SecondRequest, FirstOwnerId, f.Subject, f.SecondClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant
			?? throw new TestFixtureAssertionException("The second seal was not granted.");

		if (await f.Ledger.MarkMintedAsync(fresh, sealedAgain.Epoch, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException("A mint was validated while its subject was sealed.");
		}

		_ = await f.Seals.ReleaseAsync(sealedAgain, CancellationToken.None).ConfigureAwait(false);
	}

	/// <summary>
	/// Verifies that listing under the seal abandons the intents that never completed, still lists them, and
	/// leaves a confirmed row alone.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the adoption.</returns>
	public virtual async Task SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem()
	{
		var fixture = await SealFixtureAsync(nameof(SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem))
			.ConfigureAwait(false);
		if (fixture is not { } f)
		{
			return;
		}

		// A writer that stopped between its intent and its key, and one that finished.
		var stranded = NewHandle();
		var confirmed = NewHandle();
		var strandedEpoch = await f.Ledger.RecordMintIntentAsync(stranded, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);
		var confirmedEpoch = await f.Ledger.RecordMintIntentAsync(confirmed, FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);
		_ = await f.Ledger.MarkMintedAsync(confirmed, confirmedEpoch, CancellationToken.None).ConfigureAwait(false);

		var seal = (await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant
			?? throw new TestFixtureAssertionException("The seal was not granted, so the adoption cannot be arranged.");

		var listed = await f.Seals.ListHandlesAsync(seal, CancellationToken.None).ConfigureAwait(false)
			?? throw new TestFixtureAssertionException("The holder of the seal was refused its enumeration.");

		if (!listed.Abandoned.Contains(stranded, StringComparer.Ordinal)
			|| listed.PendingMint.Count != 0
			|| !listed.Minted.Contains(confirmed, StringComparer.Ordinal)
			|| !listed.All.Contains(stranded, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"Listing under the seal did not report the unfinished intent as abandoned while still listing "
				+ "it, or disturbed the confirmed row. The handle must still be attempted, because a key may "
				+ "exist behind it.");
		}

		var after = await f.Ledger.ListHandlesAsync(FirstOwnerId, f.Subject, CancellationToken.None).ConfigureAwait(false);

		if (after.PendingMint.Count != 0 || !after.Abandoned.Contains(stranded, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"The intent of a writer that never finished is still pending after the sealed enumeration. "
				+ "Nothing else ever resolves it, so no erasure of this data subject could complete again.");
		}

		// LIVENESS. With the intent abandoned the completion is recorded.
		var done = await f.Seals
			.RecordCompletionAsync(seal, f.FirstRequest, 0, 0, Guid.NewGuid(), CancellationToken.None)
			.ConfigureAwait(false);

		if (done != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"A subject whose only unfinished intent was abandoned could not be completed: {done}.");
		}

		// SAFETY. The writer whose intent was abandoned is refused if it comes back: the epoch has moved.
		if (await f.Ledger.MarkMintedAsync(stranded, strandedEpoch, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A writer whose intent an erasure abandoned was validated afterwards at the epoch it had read "
				+ "before the seal. It would encrypt under a key the erasure may have destroyed.");
		}
	}

	/// <summary>
	/// Verifies that a completion under the seal is withheld while a mint intent is unresolved, and that once
	/// recorded it completes the request and releases the seal in the same step.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the sealed completion.</returns>
	public virtual async Task SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded()
	{
		var fixture = await SealFixtureAsync(
			nameof(SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded))
			.ConfigureAwait(false);
		if (fixture is not { } f)
		{
			return;
		}

		var inFlight = NewHandle();
		_ = await f.Ledger.RecordMintIntentAsync(inFlight, FirstOwnerId, f.Subject, CancellationToken.None).ConfigureAwait(false);

		var seal = (await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
			.ConfigureAwait(false)).Grant
			?? throw new TestFixtureAssertionException("The seal was not granted, so the completion cannot be arranged.");

		// SAFETY. The holder has not listed under the seal, so the intent recorded before the seal is still
		// unresolved. A key may come into existence behind it, and a completion must not be recorded over it.
		var withheld = await f.Seals
			.RecordCompletionAsync(seal, f.FirstRequest, 0, 0, Guid.NewGuid(), CancellationToken.None)
			.ConfigureAwait(false);

		if (withheld != ErasureWriteOutcome.MintInFlight
			|| (await f.Store.GetStatusAsync(f.FirstRequest, CancellationToken.None).ConfigureAwait(false))?.Status
				== ErasureRequestStatus.Completed
			|| !await f.Seals.IsHeldAsync(seal, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				$"A completion over an unresolved mint intent was answered {withheld}. It must be MintInFlight, "
				+ "with the request uncompleted and the seal still held.");
		}

		_ = await f.Seals.ListHandlesAsync(seal, CancellationToken.None).ConfigureAwait(false);

		var certificateId = Guid.NewGuid();
		var done = await f.Seals
			.RecordCompletionAsync(seal, f.FirstRequest, 2, 3, certificateId, CancellationToken.None)
			.ConfigureAwait(false);
		var status = await f.Store.GetStatusAsync(f.FirstRequest, CancellationToken.None).ConfigureAwait(false);

		if (done != ErasureWriteOutcome.Applied
			|| status?.Status != ErasureRequestStatus.Completed
			|| status.CertificateId != certificateId)
		{
			throw new TestFixtureAssertionException(
				$"The holder of the seal, with no intent unresolved, could not record its completion: {done}.");
		}

		// THE SAME STEP RELEASED THE SEAL: it is no longer held, and a writer is admitted at once.
		if (await f.Seals.IsHeldAsync(seal, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"The seal is still held after its holder's completion was recorded. Nothing would ever release "
				+ "it, and key provisioning for the subject would stay refused.");
		}

		var admitted = await f.Ledger.RecordMintIntentAsync(NewHandle(), FirstOwnerId, f.Subject, CancellationToken.None)
			.ConfigureAwait(false);

		if (admitted != seal.Epoch)
		{
			throw new TestFixtureAssertionException(
				$"A writer admitted after the completion read epoch {admitted}, not the seal's {seal.Epoch}.");
		}
	}

	/// <summary>
	/// Verifies that a status write which takes a request out of its run clears the seal that request holds,
	/// in the same step, and no other request's seal.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the clearing for every outcome.</returns>
	public virtual async Task SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal()
	{
		foreach (var outcome in new[]
		{
			ErasureRequestStatus.PartiallyCompleted,
			ErasureRequestStatus.Failed,
			ErasureRequestStatus.CompletedExceptConcurrentWrites,
			ErasureRequestStatus.AwaitingKeyDestruction,
			ErasureRequestStatus.BlockedByLegalHold,
		})
		{
			var fixture = await SealFixtureAsync(nameof(SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal))
				.ConfigureAwait(false);
			if (fixture is not { } f)
			{
				return;
			}

			var ending = (await f.Seals.SealAsync(f.FirstRequest, FirstOwnerId, f.Subject, f.FirstClaim, CancellationToken.None)
				.ConfigureAwait(false)).Grant
				?? throw new TestFixtureAssertionException("The seal was not granted, so the status write cannot be arranged.");
			var bystander = (await f.Seals
				.SealAsync(f.SecondRequest, FirstOwnerId, NewSubjectHash(), f.SecondClaim, CancellationToken.None)
				.ConfigureAwait(false)).Grant
				?? throw new TestFixtureAssertionException("The second seal was not granted.");

			// The erasure records its outcome and then stops: no release is ever sent.
			var written = await f.Store
				.UpdateStatusAsync(f.FirstRequest, outcome, null, "the run ended", f.FirstClaim, CancellationToken.None)
				.ConfigureAwait(false);

			if (written != ErasureWriteOutcome.Applied)
			{
				throw new TestFixtureAssertionException($"The holder's own {outcome} write was answered {written}.");
			}

			if (await f.Seals.IsHeldAsync(ending, CancellationToken.None).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					$"A request written to {outcome} still holds its data subject's seal. Nothing will execute that "
					+ "request again, so nothing will ever release the seal, and key provisioning for the subject "
					+ "stays refused. The write that takes a request out of its run must clear its seal with it.");
			}

			try
			{
				_ = await f.Ledger.RecordMintIntentAsync(NewHandle(), FirstOwnerId, f.Subject, CancellationToken.None)
					.ConfigureAwait(false);
			}
			catch (SubjectSealedForErasureException)
			{
				throw new TestFixtureAssertionException(
					$"A writer was refused for a subject whose erasure had been written to {outcome} and stopped.");
			}

			if (!await f.Seals.IsHeldAsync(bystander, CancellationToken.None).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					"A status write for one request cleared a seal held by another. A writer is then admitted to a "
					+ "subject whose erasure is still destroying keys.");
			}

			_ = await f.Seals.ReleaseAsync(bystander, CancellationToken.None).ConfigureAwait(false);
		}
	}

	private async Task<SubjectSealedForErasureException> ExpectSealedRefusalAsync(Func<Task<long>> write, string otherwise)
	{
		try
		{
			_ = await write().ConfigureAwait(false);
		}
		catch (SubjectSealedForErasureException refusal)
		{
			return refusal;
		}

		throw new TestFixtureAssertionException(otherwise);
	}

	/// <summary>
	/// Builds what every seal arm needs: the store's two capabilities, one data subject, and two claimed
	/// erasure requests that can contend for its seal.
	/// </summary>
	/// <returns>The fixture, or <see langword="null"/> when the store presents no seal and declares none.</returns>
	private async Task<SealFixture?> SealFixtureAsync(string arm, TimeSpan? firstClaimDuration = null)
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var seals = store.GetService(typeof(IErasureSubjectSealStore)) as IErasureSubjectSealStore;

		if (!PresentsSubjectSeal)
		{
			if (seals is not null)
			{
				throw new TestFixtureAssertionException(
					$"{store.GetType().Name} presents the erasure subject seal but its suite declares it does not, "
					+ "so the capability would ship unexercised. Override PresentsSubjectSeal.");
			}

			return null;
		}

		if (seals is null)
		{
			throw new TestFixtureAssertionException(
				$"The suite declares that {store.GetType().Name} presents the erasure subject seal, and it does not.");
		}

		var ledger = TryGetMintLedger(store)
			?? throw new TestFixtureAssertionException(
				$"{store.GetType().Name} presents the erasure subject seal without being a mint ledger. The seal, "
				+ "the epoch and the mint rows must be read and written together, which needs one store.");

		RecordArmExecuted(arm);

		var first = CreateErasureRequest();
		var second = CreateErasureRequest();
		await store.SaveRequestAsync(first, DueForExecution, CancellationToken.None).ConfigureAwait(false);
		await store.SaveRequestAsync(second, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var firstClaim = await store.ClaimForExecutionAsync(
			first.RequestId, ErasureRequestStatus.Scheduled, firstClaimDuration ?? TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);
		var secondClaim = await store.ClaimForExecutionAsync(
			second.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (firstClaim.ClaimIdentity is null || secondClaim.ClaimIdentity is null)
		{
			throw new TestFixtureAssertionException("The two requests could not be claimed, so no seal arm can run.");
		}

		return new SealFixture(
			store, seals, ledger, NewSubjectHash(), first.RequestId, firstClaim.ClaimIdentity, second.RequestId,
			secondClaim.ClaimIdentity);
	}

	private readonly record struct SealFixture(
		IErasureStore Store,
		IErasureSubjectSealStore Seals,
		IKeyMintLedger Ledger,
		string Subject,
		Guid FirstRequest,
		string FirstClaim,
		Guid SecondRequest,
		string SecondClaim);
}
