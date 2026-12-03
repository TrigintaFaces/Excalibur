// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// The erasure interleavings both SQL providers must refuse, driven against a REAL erasure store and a REAL
/// legal-hold store, with the key backend scripted so every interleaving is constructed and none is raced for.
/// </summary>
/// <remarks>
/// One body per property, shared by the SQL Server and PostgreSQL classes: the two engines must give the same
/// answers, and a second copy of an arm is where they would quietly stop doing so. Every safety arm has a
/// liveness twin beside it, because each guard here is satisfied by an executor that erases nothing.
/// </remarks>
internal sealed class ErasureConcurrencyControls
{
	private static readonly IDataSubjectHasher Hasher = ConformanceDataSubjectHasher.Instance;

	private readonly Func<IErasureStore> _createStore;
	private readonly ILegalHoldStore _holdStore;
	private readonly Func<Task<int>>? _countBlockedHoldPlacements;
	private readonly Func<IReadOnlyList<string>>? _holdStoreLog;

	internal ErasureConcurrencyControls(
		Func<IErasureStore> createStore,
		ILegalHoldStore holdStore,
		Func<Task<int>>? countBlockedHoldPlacements = null,
		Func<IReadOnlyList<string>>? holdStoreLog = null)
	{
		_createStore = createStore;
		_holdStore = holdStore;
		_countBlockedHoldPlacements = countBlockedHoldPlacements;
		_holdStoreLog = holdStoreLog;
		Store = createStore();
		Holds = new LegalHoldService(holdStore, Hasher, NullLogger<LegalHoldService>.Instance);
	}

	internal ScriptedKeyBackend Keys { get; set; } = new ScriptedKeyStore();

	internal IErasureStore Store { get; }

	internal LegalHoldService Holds { get; }

	internal string SubjectId { get; } = $"concurrency-{Guid.NewGuid():N}";

	internal ErasureService CreateService(TimeSpan? claimDuration = null, ILegalHoldService? holds = null)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new ErasureOptions
		{
			MinimumGracePeriod = TimeSpan.Zero,
			DefaultGracePeriod = TimeSpan.Zero,
			KeyShredOnlyErasure = true,
			Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
			Execution = new ErasureExecutionOptions { ClaimDuration = claimDuration ?? TimeSpan.FromMinutes(5) },
		});

		return new ErasureService(
			Store, Keys, options, NullLogger<ErasureService>.Instance, Hasher, holds ?? Holds, null, null,
			new NoAnnotatedDomain(), A.Fake<IErasureRetentionRegistry>(), (IKeyMintLedger)Store);
	}

	/// <summary>Files a due erasure for this control's subject and returns it with the subject's own key handle.</summary>
	internal async Task<(Guid RequestId, string Handle)> FileAsync(CancellationToken ct)
	{
		var request = new ErasureRequest
		{
			DataSubjectId = SubjectId,
			IdType = DataSubjectIdType.UserId,
			LegalBasis = ErasureLegalBasis.DataSubjectRequest,
			RequestedBy = "concurrency-control",
		};

		(await CreateService().RequestErasureAsync(request, ct)).Status.ShouldBe(ErasureRequestStatus.Scheduled);
		var status = (await Store.GetStatusAsync(request.RequestId, ct)).ShouldNotBeNull();
		var handle = SubjectKeyHandle
			.ForSubjectHash(SubjectKeyHandle.OwningTenant(status.TenantId), status.DataSubjectIdHash, Hasher)
			.Value;

		return (request.RequestId, handle);
	}

	/// <summary>Adds a second enumerated handle for the subject through the mint ledger, live at the backend.</summary>
	internal async Task<string> AddMintedHandleAsync(Guid requestId, CancellationToken ct)
	{
		var status = (await Store.GetStatusAsync(requestId, ct)).ShouldNotBeNull();
		var handle = $"{Guid.NewGuid():N}{Guid.NewGuid():N}".ToUpperInvariant();
		var ledger = (IKeyMintLedger)Store;
		await ledger.RecordMintIntentAsync(
			handle, SubjectKeyHandle.OwningTenant(status.TenantId), status.DataSubjectIdHash, ct);
		_ = await ledger.MarkMintedAsync(handle, 0, ct);
		_ = Keys.Provision(handle);
		return handle;
	}

	internal Task<LegalHold> PlaceHoldAsync(CancellationToken ct) => PlaceHoldThroughAsync(Holds, ct);

	private Task<LegalHold> PlaceHoldThroughAsync(LegalHoldService holds, CancellationToken ct, string? subjectId = null) =>
		holds.CreateHoldAsync(
			new LegalHoldRequest
			{
				DataSubjectId = subjectId ?? SubjectId,
				IdType = DataSubjectIdType.UserId,
				Basis = LegalHoldBasis.LegalObligation,
				CaseReference = $"CASE-{Guid.NewGuid():N}",
				Description = "A hold placed while an erasure of this subject is running.",
				CreatedBy = "concurrency-control",
			},
			ct);

	internal async Task<bool> ConfirmAsync(Guid requestId, CancellationToken ct)
	{
		var verifier = new ErasureVerificationService(
			Store, Keys, A.Fake<IDataInventoryService>(), A.Fake<IAuditStore>(),
			Microsoft.Extensions.Options.Options.Create(new ErasureOptions()),
			NullLogger<ErasureVerificationService>.Instance);

		return await CreateService().ConfirmKeyDestructionAsync(requestId, verifier, ct);
	}

	internal async Task<ErasureStatus> StatusAsync(Guid requestId, CancellationToken ct) =>
		(await _createStore().GetStatusAsync(requestId, ct)).ShouldNotBeNull();

	internal Task<bool> IsOnLedgerAsync(string handle, string generation, CancellationToken ct) =>
		((IKeyDestructionLedger)_createStore()).IsGenerationDestroyedAsync(handle, generation, ct).AsTask();

	// ---------------------------------------------------------------------------------------------------
	// C1 -- a hold that arrives against the LAST key's destruction
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// SAFETY. A hold committed after the last per-key hold check and before that key's destruction is never
	/// read again by the loop, and a single-key subject is always the last key.
	/// </summary>
	internal async Task AHoldCommittedBeforeTheFinalDestructionIsNotCertifiedOver(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		_ = Keys.Provision(handle);
		Keys.OnDelete = async handleBeingDestroyed =>
		{
			var hold = await PlaceHoldAsync(ct);
			hold.IsActive.ShouldBeTrue($"the control could not place a hold before '{handleBeingDestroyed}' was destroyed.");
		};

		var result = await CreateService().ExecuteAsync(requestId, ct);

		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldNotBe(
			ErasureRequestStatus.Completed,
			"a legal hold was committed before the final key was destroyed, and nothing read the hold store "
			+ "again before the completion was recorded. The run certified a clean erasure over a hold it "
			+ "could have seen.");
		result.Success.ShouldBeFalse();
		(status.ErrorMessage ?? string.Empty).ShouldContain("legal hold", Case.Insensitive);
		(status.ErrorMessage ?? string.Empty).ShouldContain(
			handle, Case.Sensitive, "the outcome must state which keys were already destroyed when the hold was seen.");
	}

	/// <summary>LIVENESS twin. With no hold, the same erasure completes and its certificate exists.</summary>
	internal async Task AnErasureWithNoHoldCompletesAndCertifies(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);

		var result = await CreateService().ExecuteAsync(requestId, ct);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldBe(ErasureRequestStatus.Completed);
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeTrue();
		var certificates = (IErasureCertificateStore)Store.GetService(typeof(IErasureCertificateStore))!;
		(await certificates.GetCertificateAsync(requestId, ct)).ShouldNotBeNull();
		status.HandleOutcomes.ShouldHaveSingleItem().ShouldBe(
			new ErasureHandleOutcome(handle, ErasureHandleDisposition.Destroyed, null));
	}

	/// <summary>
	/// SAFETY, same-database ordering. A hold whose placement commits before the key's destruction decision
	/// commits blocks that key: the key is never sent to the backend.
	/// </summary>
	internal async Task AHoldThatCommitsBeforeTheKeyDecisionBlocksThatKey(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		_ = Keys.Provision(handle);

		// The generation read sits between the per-key hold check and the staged decision, so a hold placed
		// here has committed after the last check the loop made and before the decision commits.
		Keys.OnRead = async handleBeingRead =>
		{
			Keys.OnRead = null;
			var hold = await PlaceHoldAsync(ct);
			hold.IsActive.ShouldBeTrue($"the control could not place a hold while '{handleBeingRead}' was being read.");
		};

		var service = CreateService();
		service.OrdersHoldPlacementAgainstKeyDecisions.ShouldBeTrue(
			"the hold store and the erasure store address one database, so the ordering must be available.");

		var result = await service.ExecuteAsync(requestId, ct);

		Keys.Deletes.ShouldBeEmpty(
			"the hold's placement committed before this key's destruction decision did, in the same database, "
			+ "so the decision must have seen it and the key must never have been sent for destruction.");
		Keys.IsLive(handle).ShouldBeTrue();
		result.Success.ShouldBeFalse();
		(await StatusAsync(requestId, ct)).Status.ShouldNotBe(ErasureRequestStatus.Completed);
		(await Store.GetStagedKeyGenerationsAsync(requestId, handle, ct)).ShouldBeEmpty(
			"a decision a hold blocked must leave no staged intent behind.");
	}

	/// <summary>
	/// The absent capability, stated as behaviour. With the holds in a DIFFERENT store nothing orders a
	/// placement against a key's decision, so a hold committed between the per-key read and the decision does
	/// not block that key. The run still refuses to certify over it.
	/// </summary>
	internal async Task WithHoldsInAnotherStoreTheKeyIsNotBlockedAndTheRunStillDoesNotCertify(CancellationToken ct)
	{
		var elsewhere = new LegalHoldService(
			new InMemoryLegalHoldStore(
				UntenantedContext.Instance,
				Microsoft.Extensions.Options.Options.Create(new TenantContextOptions())),
			Hasher,
			NullLogger<LegalHoldService>.Instance);
		var (requestId, handle) = await FileAsync(ct);
		_ = Keys.Provision(handle);
		Keys.OnRead = async _ =>
		{
			Keys.OnRead = null;
			await PlaceHoldThroughAsync(elsewhere, ct);
		};

		var service = CreateService(holds: elsewhere);
		service.OrdersHoldPlacementAgainstKeyDecisions.ShouldBeFalse(
			"the hold store is not the erasure store's database, so no ordering exists and none may be claimed.");

		var result = await service.ExecuteAsync(requestId, ct);

		// Without the ordering this key's decision does not wait for the hold.
		Keys.Deletes.ShouldHaveSingleItem().ShouldBe(handle);
		result.Success.ShouldBeFalse();
		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldNotBe(ErasureRequestStatus.Completed);
		(status.ErrorMessage ?? string.Empty).ShouldContain("legal hold", Case.Insensitive);
		(status.ErrorMessage ?? string.Empty).ShouldContain(handle);
	}

	/// <summary>
	/// SAFETY, the lock itself. A hold placement started while a key's decision is open does not commit until
	/// that decision has: the database is observed holding the placement back, by its own lock view.
	/// </summary>
	/// <remarks>
	/// The arm above cannot see this half. There the hold had already committed, and a decision reading after
	/// it would have seen it with no lock at all. Here the placement starts INSIDE the decision, which is the
	/// only interleaving the lock exists for.
	/// </remarks>
	internal async Task AHoldPlacementWaitsForAKeyDecisionAlreadyInFlight(CancellationToken ct)
	{
		var countBlocked = _countBlockedHoldPlacements.ShouldNotBeNull();
		var (requestId, handle) = await FileAsync(ct);
		var claim = (await Store.ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), ct)).ClaimIdentity.ShouldNotBeNull();
		var ordered = (IHoldOrderedKeyDestructionStore)Store.GetService(typeof(IHoldOrderedKeyDestructionStore))!;
		Task<LegalHold>? placement = null;

		var outcome = await ordered.StageKeyDestructionUnlessHeldAsync(
			requestId,
			handle,
			KeyGeneration.Mint().ToString(),
			claim,
			null,
			async token =>
			{
				// Started on another thread, as a second process would be. It must now wait for this decision.
				placement = Task.Run(() => PlaceHoldAsync(ct), token);

				var deadline = DateTime.UtcNow.AddSeconds(30);
				while (await countBlocked() == 0)
				{
					placement.IsCompleted.ShouldBeFalse(
						"the hold placement committed while a key's destruction decision was still open, so the "
						+ "two are not ordered: the decision read no hold and will destroy the key under one.");
					(DateTime.UtcNow < deadline).ShouldBeTrue(
						"the database never showed the hold placement waiting on the ordering lock.");
					await Task.Delay(25, token);
				}

				return false;
			},
			ct);

		outcome.ShouldBe(HoldOrderedStageOutcome.Staged);

		// LIVENESS. Once the decision has committed the placement goes through, and the next decision sees it.
		var hold = await placement.ShouldNotBeNull();
		hold.IsActive.ShouldBeTrue();
		(await ordered.StageKeyDestructionUnlessHeldAsync(
			requestId,
			handle,
			KeyGeneration.Mint().ToString(),
			claim,
			null,
			async token => (await Holds.CheckHoldsAsync(SubjectId, DataSubjectIdType.UserId, null, DateTimeOffset.UtcNow, token)).HasActiveHolds,
			ct)).ShouldBe(HoldOrderedStageOutcome.Held);
	}

	/// <summary>
	/// SAFETY at the second completion site. A hold placed while a request waits out the provider's
	/// destruction window withholds the completion and the certificate; LIVENESS, releasing it lets the
	/// request complete.
	/// </summary>
	internal async Task AHoldPlacedDuringTheDestructionWindowWithholdsTheCompletionUntilReleased(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		Keys.DestroysImmediately = false;
		_ = await CreateService().ExecuteAsync(requestId, ct);
		Keys.Purge(handle);
		var hold = await PlaceHoldAsync(ct);

		(await ConfirmAsync(requestId, ct)).ShouldBeFalse();

		var withheld = await StatusAsync(requestId, ct);
		withheld.Status.ShouldBe(
			ErasureRequestStatus.AwaitingKeyDestruction,
			"a legal hold was in force when the provider's destruction was confirmed, and the request was "
			+ "completed and certified over it.");
		(withheld.ErrorMessage ?? string.Empty).ShouldContain("legal hold", Case.Insensitive);
		(withheld.ErrorMessage ?? string.Empty).ShouldContain(handle);

		await Holds.ReleaseHoldAsync(hold.HoldId, "the matter closed", "concurrency-control", ct);

		(await ConfirmAsync(requestId, ct)).ShouldBeTrue();
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeTrue();
	}

	// ---------------------------------------------------------------------------------------------------
	// C2 -- an eraser whose claim was taken over
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// SAFETY. An eraser whose claim a successor has taken stages nothing and sends no key for destruction.
	/// </summary>
	internal async Task AnEraserWhoseClaimWasTakenOverDestroysNothing(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		_ = Keys.Provision(handle);
		Keys.OnRead = async _ =>
		{
			Keys.OnRead = null;
			await TakeOverAsync(requestId, ct);
		};

		// A zero-length claim has already lapsed, which is what lets the successor in without a clock.
		var result = await CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);

		Keys.Deletes.ShouldBeEmpty(
			"a successor claimed this request before the eraser staged its first key, so the eraser no longer "
			+ "held the claim and must not have sent any key for destruction.");
		Keys.IsLive(handle).ShouldBeTrue();
		result.Outcome.ShouldBe(
			ErasureExecutionOutcome.Superseded,
			"a lost claim must surface as its own outcome, not as a failure and not as a refusal.");
		(await Store.GetStagedKeyGenerationsAsync(requestId, handle, ct)).ShouldBeEmpty(
			"a superseded eraser must not have staged a decision to destroy.");
	}

	/// <summary>
	/// SAFETY, and the stated residue. A claim lost between a key's staged decision and its destruction still
	/// lets that one backend call through, and nothing after it.
	/// </summary>
	internal async Task AClaimLostAfterAKeyWasStagedLetsOneBackendCallThroughAndNoMore(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		_ = Keys.Provision(handle);
		var second = await AddMintedHandleAsync(requestId, ct);
		var takenOver = false;
		Keys.OnDelete = async _ =>
		{
			if (!takenOver)
			{
				takenOver = true;
				await TakeOverAsync(requestId, ct);
			}
		};

		var result = await CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);

		Keys.Deletes.Count.ShouldBe(
			1,
			"the claim was lost after the first key was staged and before it was destroyed. That one call is "
			+ "the stated residue; a second key sent for destruction after a lost claim is the defect.");
		(Keys.IsLive(handle) || Keys.IsLive(second)).ShouldBeTrue();
		result.Outcome.ShouldBe(ErasureExecutionOutcome.Superseded);
		(result.ErrorMessage ?? string.Empty).ShouldContain(
			Keys.Deletes[0], Case.Sensitive, "the outcome must name the key whose destruction had already been sent.");

		// The key that WAS destroyed is recorded as destroyed by the run that destroyed it, lost claim or not:
		// that run is the only one the key provider answered.
		(await StatusAsync(requestId, ct)).DestroyedKeyHandles.ShouldContain(Keys.Deletes[0]);
		(await Store.GetStagedKeyGenerationsAsync(requestId, Keys.Deletes[0], ct)).ShouldBeEmpty();
	}

	/// <summary>
	/// LIVENESS twin. An eraser nobody superseded still stages, destroys and records every key, even when its
	/// own lease lapsed while it ran: a lapse does not revoke.
	/// </summary>
	internal async Task AnEraserNobodySupersededStillDestroysAndRecordsEveryKey(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var first = Keys.Provision(handle);
		var secondHandle = await AddMintedHandleAsync(requestId, ct);

		var result = await CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		Keys.Deletes.Count.ShouldBe(2);
		(await IsOnLedgerAsync(handle, first, ct)).ShouldBeTrue();
		Keys.IsLive(secondHandle).ShouldBeFalse();
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
	}

	private async Task<string> TakeOverAsync(Guid requestId, CancellationToken ct, TimeSpan? duration = null)
	{
		var successor = await _createStore().ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.InProgress, duration ?? TimeSpan.FromMinutes(5), ct);
		successor.Outcome.ShouldBe(ErasureClaimOutcome.Granted, "the control could not construct the takeover.");
		return successor.ClaimIdentity.ShouldNotBeNull();
	}

	// ---------------------------------------------------------------------------------------------------
	// The destruction record of an eraser that lost its claim after the key provider answered
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// LIVENESS. An eraser that staged a key, was told by the provider that it is destroyed, and then lost
	/// its claim was the only holder of that answer. With a provider that cannot report destruction status
	/// afterwards, a refused record is a destruction nobody can ever put on the ledger.
	/// </summary>
	internal async Task ADestructionAnsweredBeforeTheClaimWasLostIsStillRecorded(CancellationToken ct)
	{
		Keys = new ScriptedKeyBackend();
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		Keys.OnDeleted = async _ =>
		{
			Keys.OnDeleted = null;
			_ = await TakeOverAsync(requestId, ct, TimeSpan.Zero);
		};

		var superseded = await CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);

		superseded.Outcome.ShouldBe(ErasureExecutionOutcome.Superseded, "a superseded eraser must still stop.");
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeTrue(
			"the key provider answered that this generation is destroyed, the eraser lost its claim before it "
			+ "could record that, and this provider cannot be asked again. The record was refused, so the "
			+ "destruction is on no ledger and no later pass can put it there.");

		// The instance that took the request over settles the handle from the ledger row, with no error about it.
		_ = await CreateService().ExecuteAsync(requestId, ct);
		var status = await StatusAsync(requestId, ct);
		status.HandleOutcomes.ShouldHaveSingleItem().ShouldBe(
			new ErasureHandleOutcome(handle, ErasureHandleDisposition.Destroyed, null));
		(status.ErrorMessage ?? string.Empty).ShouldNotContain("could not be confirmed");
	}

	/// <summary>
	/// LIVENESS twin, with a provider that reports destruction status: the same sequence ends Completed.
	/// </summary>
	internal async Task TheRequestCompletesAfterItsFirstEraserLostTheClaimPastTheDestruction(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		Keys.OnDeleted = async _ =>
		{
			Keys.OnDeleted = null;
			_ = await TakeOverAsync(requestId, ct, TimeSpan.Zero);
		};

		(await CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct))
			.Outcome.ShouldBe(ErasureExecutionOutcome.Superseded);
		var successor = await CreateService().ExecuteAsync(requestId, ct);

		successor.Success.ShouldBeTrue(successor.ErrorMessage);
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeTrue();
		Keys.Deletes.Count.ShouldBe(2, "the successor asks once more and is told nothing is there.");
	}

	// ---------------------------------------------------------------------------------------------------
// What a superseded eraser may record
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// SAFETY. An eraser that lost its claim still records what it staged and destroyed, and must record
	/// nothing else. Here another instance stages a NEWER generation at the same handle, under the same
	/// request, between the superseded eraser's destruction and its record: that generation is live.
	/// </summary>
	internal async Task ASupersededEraserRecordsOnlyWhatItStagedBeforeItsDestruction(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var destroyed = Keys.Provision(handle);
		string? live = null;
		Keys.OnDeleted = async _ =>
		{
			Keys.OnDeleted = null;
			live = Keys.Provision(handle);
			var successor = await TakeOverAsync(requestId, ct);
			(await Store.StageKeyDestructionAsync(requestId, handle, live, successor, ct))
				.ShouldBe(ErasureJournalWriteOutcome.Applied, "the control could not stage the newer generation.");
		};

		var superseded = await CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);

		superseded.Outcome.ShouldBe(ErasureExecutionOutcome.Superseded);
		(await IsOnLedgerAsync(handle, destroyed, ct)).ShouldBeTrue("the generation it destroyed is recorded.");
		Keys.IsLive(handle).ShouldBeTrue();
		(await IsOnLedgerAsync(handle, live.ShouldNotBeNull(), ct)).ShouldBeFalse(
			"the superseded eraser recorded a generation another instance staged AFTER its own destruction. That "
			+ "generation is live: a destruction record over it reports readable data as erased.");
		(await Store.GetStagedKeyGenerationsAsync(requestId, handle, ct)).ShouldHaveSingleItem().ShouldBe(live);
	}

	/// <summary>
	/// A handle with a staged generation, which the provider now reports nothing at and cannot answer for,
	/// is given an outcome on the request's record instead of being left with none.
	/// </summary>
	internal async Task AStagedHandleWhoseDestructionCannotBeConfirmedIsGivenAnOutcome(CancellationToken ct)
	{
		Keys = new ScriptedKeyBackend();
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		var claim = (await Store.ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, ct)).ClaimIdentity.ShouldNotBeNull();
		(await Store.StageKeyDestructionAsync(requestId, handle, generation, claim, ct))
			.ShouldBe(ErasureJournalWriteOutcome.Applied);

		// The eraser that staged it destroyed the key and stopped before it could record anything.
		Keys.SoftDelete(handle);
		Keys.Purge(handle);

		_ = await CreateService().ExecuteAsync(requestId, ct);

		var outcome = (await StatusAsync(requestId, ct)).HandleOutcomes.ShouldHaveSingleItem(
			"a handle the erasure looked at and could settle nothing about must still carry an outcome.");
		outcome.KeyHandle.ShouldBe(handle);
		outcome.Disposition.ShouldBe(ErasureHandleDisposition.CannotBeConfirmed);
		outcome.Detail.ShouldNotBeNull().ShouldContain("IKeyDestructionStatusProvider");
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeFalse("not-found is not evidence of destruction.");
	}

	/// <summary>
	/// The service says whether a hold is ordered against key decisions, and when it is not, why.
	/// </summary>
	internal Task TheServiceSaysWhetherHoldOrderingIsInForceAndWhyNot(ILegalHoldStore holdStoreWithoutADatabase, CancellationToken ct)
	{
		_ = ct;
		CreateService().HoldOrdering.InForce.ShouldBeTrue(CreateService().HoldOrdering.Reason);

		var unordered = CreateService(holds: new LegalHoldService(
			holdStoreWithoutADatabase, Hasher, NullLogger<LegalHoldService>.Instance)).HoldOrdering;

		unordered.InForce.ShouldBeFalse();
		unordered.NothingToOrder.ShouldBeFalse();
		unordered.Reason.ShouldContain("does not name its database");
		return Task.CompletedTask;
	}

	// ---------------------------------------------------------------------------------------------------
	// A scheduled destruction cancelled at the provider
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// LIVENESS and SAFETY. A scheduled destruction somebody cancels at the provider leaves the staged
	/// generation live again. The request must neither wait on it for ever nor destroy it again by itself.
	/// </summary>
	internal async Task AScheduledDestructionCancelledAtTheProviderEndsTheRequestNamed(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		Keys.DestroysImmediately = false;
		_ = await CreateService().ExecuteAsync(requestId, ct);
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);

		Keys.CancelDeletion(handle);

		(await ConfirmAsync(requestId, ct)).ShouldBeFalse();

		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldBe(
			ErasureRequestStatus.PartiallyCompleted,
			"the scheduled destruction was cancelled at the provider, so the staged generation is live again and "
			+ "will never be confirmed destroyed. The request waited on it for ever.");
		(status.ErrorMessage ?? string.Empty).ShouldContain(handle);
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeFalse("live material must never be on the ledger.");
		Keys.IsLive(handle).ShouldBeTrue("the framework must not destroy it again by itself.");
		Keys.Deletes.ShouldHaveSingleItem();

		(await ConfirmAsync(requestId, ct)).ShouldBeFalse();
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.PartiallyCompleted);
	}

	// ---------------------------------------------------------------------------------------------------
	// Hold updates and what a placement reports
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// SAFETY. An update that puts a released hold back in force is a hold coming into force, exactly as a
	/// placement is, so it waits for a key decision already in flight in the same way.
	/// </summary>
	internal async Task AHoldUpdateThatReactivatesWaitsForAKeyDecisionAlreadyInFlight(CancellationToken ct)
	{
		var placed = await PlaceHoldAsync(ct);
		await Holds.ReleaseHoldAsync(placed.HoldId, "released before the erasure", "concurrency-control", ct);
		var released = (await _holdStore.GetHoldAsync(placed.HoldId, ct)).ShouldNotBeNull();
		released.IsActive.ShouldBeFalse();

		var (requestId, handle) = await FileAsync(ct);
		var claim = (await Store.ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), ct)).ClaimIdentity.ShouldNotBeNull();
		Task<bool>? reactivation = null;

		var outcome = await StageUnderAnOpenDecisionAsync(
			requestId,
			handle,
			claim,
			() => reactivation = Task.Run(
				() => _holdStore.UpdateHoldAsync(
					released with { IsActive = true, ReleasedAt = null, ReleasedBy = null, ReleaseReason = null }, ct),
				ct),
			ct);

		outcome.ShouldBe(HoldOrderedStageOutcome.Staged);
		(await reactivation.ShouldNotBeNull()).ShouldBeTrue("the reactivation goes through once the decision commits.");
	}

	/// <summary>
	/// A placement that had to wait for an open key decision says so, and one that did not wait says nothing.
	/// </summary>
	internal async Task AHoldPlacementThatWaitedForAKeyDecisionSaysSo(CancellationToken ct)
	{
		var log = _holdStoreLog.ShouldNotBeNull();
		_ = await PlaceHoldThroughAsync(Holds, ct, $"somebody-else-{Guid.NewGuid():N}");
		log().ShouldNotContain(
			message => message.Contains("key destruction decision", StringComparison.OrdinalIgnoreCase),
			"a placement nothing was in the way of must not report that it waited.");

		var (requestId, handle) = await FileAsync(ct);
		var claim = (await Store.ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), ct)).ClaimIdentity.ShouldNotBeNull();
		Task<LegalHold>? placement = null;

		_ = await StageUnderAnOpenDecisionAsync(
			requestId, handle, claim, () => placement = Task.Run(() => PlaceHoldAsync(ct), ct), ct);

		_ = await placement.ShouldNotBeNull();
		log().ShouldContain(
			message => message.Contains("key destruction decision", StringComparison.OrdinalIgnoreCase),
			"a hold placed while a key's destruction decision was open must say that it waited for one: the key "
			+ "that decision covered may already be on its way to destruction.");
	}

	/// <summary>
	/// Opens a key decision, starts <paramref name="start"/> from inside it, and returns only once the database's
	/// own lock view shows something waiting on the ordering lock.
	/// </summary>
	private async Task<HoldOrderedStageOutcome> StageUnderAnOpenDecisionAsync(
		Guid requestId, string handle, string claim, Func<Task> start, CancellationToken ct)
	{
		var countBlocked = _countBlockedHoldPlacements.ShouldNotBeNull();
		var ordered = (IHoldOrderedKeyDestructionStore)Store.GetService(typeof(IHoldOrderedKeyDestructionStore))!;

		return await ordered.StageKeyDestructionUnlessHeldAsync(
			requestId,
			handle,
			KeyGeneration.Mint().ToString(),
			claim,
			null,
			async token =>
			{
				var started = start();
				var deadline = DateTime.UtcNow.AddSeconds(30);

				while (await countBlocked() == 0)
				{
					started.IsCompleted.ShouldBeFalse(
						"a hold came into force while a key's destruction decision was still open, so the two are "
						+ "not ordered: the decision read no hold and will destroy the key under one.");
					(DateTime.UtcNow < deadline).ShouldBeTrue(
						"the database never showed the hold write waiting on the ordering lock.");
					await Task.Delay(25, token);
				}

				return false;
			},
			ct);
	}

	// ---------------------------------------------------------------------------------------------------
	// B1 -- a handle re-provisioned between the delete and the confirmation
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// LIVENESS. Where the provider answers per generation, a handle re-provisioned after its staged
	/// generation was destroyed no longer strands the request: it completes, and only the staged generation
	/// is recorded as destroyed.
	/// </summary>
	internal async Task AReprovisionedHandleCompletesWhenTheProviderAnswersPerGeneration(CancellationToken ct)
	{
		Keys = new GenerationAwareScriptedKeyStore();
		var (requestId, handle) = await FileAsync(ct);
		var staged = Keys.Provision(handle);
		Keys.DestroysImmediately = false;

		_ = await CreateService().ExecuteAsync(requestId, ct);
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);

		// The recovery window ends, so the staged generation is irrecoverable, and then ordinary provisioning
		// puts NEW material at the same name.
		Keys.Purge(handle);
		var reprovisioned = Keys.Provision(handle);

		(await ConfirmAsync(requestId, ct)).ShouldBeTrue(
			"the generation this request staged is gone and the handle now holds different material. The "
			+ "confirmation asked about the handle, was answered about the new material, and can never succeed.");

		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
		(await IsOnLedgerAsync(handle, staged, ct)).ShouldBeTrue();
		(await IsOnLedgerAsync(handle, reprovisioned, ct)).ShouldBeFalse(
			"the material now live at the handle was never staged and must not be recorded as destroyed.");
		Keys.IsLive(handle).ShouldBeTrue();
	}

	/// <summary>
	/// SAFETY twin. A handle re-pointed at new material while the staged generation is STILL RECOVERABLE does
	/// not complete: the per-generation answer is asked about the staged generation, not inferred from the
	/// handle holding something else.
	/// </summary>
	internal async Task AReprovisionedHandleIsNotConfirmedWhileTheStagedGenerationIsRecoverable(CancellationToken ct)
	{
		Keys = new GenerationAwareScriptedKeyStore();
		var (requestId, handle) = await FileAsync(ct);
		var staged = Keys.Provision(handle);
		Keys.DestroysImmediately = false;
		_ = await CreateService().ExecuteAsync(requestId, ct);

		// The name is given new material while the old material is still inside its recovery window.
		_ = Keys.Provision(handle);

		(await ConfirmAsync(requestId, ct)).ShouldBeFalse();
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
		(await IsOnLedgerAsync(handle, staged, ct)).ShouldBeFalse(
			"the staged generation can still be recovered, so recording it as destroyed would report an erasure "
			+ "over recoverable material.");

		Keys.PurgeBehindReusedNames();

		(await ConfirmAsync(requestId, ct)).ShouldBeTrue();
		(await IsOnLedgerAsync(handle, staged, ct)).ShouldBeTrue();
	}

	/// <summary>
	/// LIVENESS, where the provider CANNOT answer per generation. The re-provisioned handle ends in a recorded,
	/// named, terminal state and the request stops waiting, without the staged generation being recorded as
	/// destroyed on the strength of the handle holding something else.
	/// </summary>
	internal async Task AReprovisionedHandleEndsNamedWhenTheProviderCannotAnswerPerGeneration(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var staged = Keys.Provision(handle);
		Keys.DestroysImmediately = false;

		_ = await CreateService().ExecuteAsync(requestId, ct);
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);

		Keys.Purge(handle);
		_ = Keys.Provision(handle);

		(await ConfirmAsync(requestId, ct)).ShouldBeFalse();

		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldBe(
			ErasureRequestStatus.PartiallyCompleted,
			"the generation this request staged is gone and the handle now holds different material. The "
			+ "confirmation asked about the handle, was answered about the new material, and can never succeed.");
		(status.ErrorMessage ?? string.Empty).ShouldContain(handle);
		status.HandleOutcomes.ShouldHaveSingleItem().Disposition.ShouldBe(ErasureHandleDisposition.CannotBeConfirmed);
		(await IsOnLedgerAsync(handle, staged, ct)).ShouldBeFalse(
			"this provider never stated the staged generation irrecoverable, so it must not be on the ledger.");

		// Terminal: a later pass has nothing to revisit.
		(await ConfirmAsync(requestId, ct)).ShouldBeFalse();
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.PartiallyCompleted);
	}

	/// <summary>LIVENESS twin. With no re-provisioning the confirmation completes and certifies.</summary>
	internal async Task AScheduledDestructionCompletesOnceTheBackendConfirmsIt(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		Keys.DestroysImmediately = false;

		_ = await CreateService().ExecuteAsync(requestId, ct);
		(await ConfirmAsync(requestId, ct)).ShouldBeFalse("the material is still recoverable.");
		Keys.Purge(handle);

		(await ConfirmAsync(requestId, ct)).ShouldBeTrue();
		(await StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeTrue();
	}

	// ---------------------------------------------------------------------------------------------------
	// B2 -- a handle already deleted-but-recoverable when the erasure reaches it
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// SAFETY, the scheduled-irreversible trace. A handle already deleted-but-recoverable is read as holding
	/// nothing, staged nowhere, and then scheduled; a second handle's intent carries the request to Completed
	/// with nothing on record for the first.
	/// </summary>
	internal async Task AnUnstagedRecoverableHandleDoesNotReachACleanCompletion(CancellationToken ct)
	{
		var (requestId, stagedHandle) = await FileAsync(ct);
		var stagedGeneration = Keys.Provision(stagedHandle);
		var unstagedHandle = await AddMintedHandleAsync(requestId, ct);
		Keys.SoftDelete(unstagedHandle);
		Keys.DestroysImmediately = false;

		_ = await CreateService().ExecuteAsync(requestId, ct);
		Keys.Purge(stagedHandle);
		Keys.Purge(unstagedHandle);
		_ = await ConfirmAsync(requestId, ct);

		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldNotBe(
			ErasureRequestStatus.Completed,
			"one handle's material was destroyed with no generation ever staged for it, so nothing can be "
			+ "recorded for it and every read of data under it fails. The other handle's intent carried the "
			+ "request to a clean completion anyway.");
		(status.ErrorMessage ?? string.Empty).ShouldContain(unstagedHandle);
		status.HandleOutcomes.Single(outcome => outcome.KeyHandle == unstagedHandle).Disposition
			.ShouldBe(ErasureHandleDisposition.CannotBeConfirmed);
		status.HandleOutcomes.Single(outcome => outcome.KeyHandle == stagedHandle).Disposition
			.ShouldBe(ErasureHandleDisposition.Destroyed);

		// The handle that WAS staged is still recorded: refusing the clean completion must not cost the
		// destruction record of a handle the erasure did everything right for.
		(await IsOnLedgerAsync(stagedHandle, stagedGeneration, ct)).ShouldBeTrue();
	}

	/// <summary>
	/// SAFETY, the not-found trace. The backend answers not-found for a handle whose material is still
	/// recoverable, nothing is staged, nothing is recorded, and the run completes at once.
	/// </summary>
	internal async Task ARecoverableHandleReportedNotFoundDoesNotComplete(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);
		_ = Keys.Provision(handle);
		Keys.SoftDelete(handle);
		Keys.ReportsRecoverableAsNotFoundOnDelete = true;

		var result = await CreateService().ExecuteAsync(requestId, ct);

		result.Success.ShouldBeFalse(
			"the handle's material is deleted but still recoverable. Reading it as absent and its delete as "
			+ "not-found produced no error and no record, and the erasure was certified over recoverable material.");
		(await StatusAsync(requestId, ct)).Status.ShouldNotBe(ErasureRequestStatus.Completed);
	}

	/// <summary>
	/// LIVENESS. A second request for the same subject sees the generation an earlier request staged at a
	/// handle, so it can record that destruction and complete instead of waiting forever on an intent it
	/// cannot read.
	/// </summary>
	internal async Task ALaterRequestSeesTheGenerationAnEarlierRequestStaged(CancellationToken ct)
	{
		var (firstRequest, handle) = await FileAsync(ct);
		var generation = Keys.Provision(handle);
		Keys.DestroysImmediately = false;
		_ = await CreateService().ExecuteAsync(firstRequest, ct);
		(await StatusAsync(firstRequest, ct)).Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);

		var (secondRequest, _) = await FileAsync(ct);
		_ = await CreateService().ExecuteAsync(secondRequest, ct);
		Keys.Purge(handle);
		_ = await ConfirmAsync(secondRequest, ct);

		(await StatusAsync(secondRequest, ct)).Status.ShouldBe(
			ErasureRequestStatus.Completed,
			"the earlier request staged this handle's generation before scheduling its destruction. The later "
			+ "request could not read that intent, so it had nothing to record and could never complete.");
		(await IsOnLedgerAsync(handle, generation, ct)).ShouldBeTrue();
	}

	/// <summary>LIVENESS twin. A handle that never held material does not block a clean completion.</summary>
	internal async Task AHandleThatNeverHeldMaterialDoesNotBlockCompletion(CancellationToken ct)
	{
		var (requestId, handle) = await FileAsync(ct);

		var result = await CreateService().ExecuteAsync(requestId, ct);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		var status = await StatusAsync(requestId, ct);
		status.Status.ShouldBe(ErasureRequestStatus.Completed);
		status.HandleOutcomes.ShouldHaveSingleItem().ShouldBe(
			new ErasureHandleOutcome(handle, ErasureHandleDisposition.Absent, null),
			"a handle with nothing at it is still an enumerated handle and its outcome is still recorded.");
	}

	private sealed class NoAnnotatedDomain : IPersonalDataAnnotationSource
	{
		public PersonalDataAnnotationScan GetAnnotatedCategories() =>
			new(new HashSet<PersonalDataCategory>(), ScanEstablished: true);
	}
}
