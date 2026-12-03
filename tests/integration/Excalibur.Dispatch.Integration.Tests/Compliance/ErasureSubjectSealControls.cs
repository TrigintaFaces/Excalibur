// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// The interleavings of a writer and an erasure of one data subject, forced against a real database.
/// </summary>
/// <remarks>
/// <para>
/// Every control forces its interleaving from a hook, never from a sleep: the key backend calls back at each
/// of its operations and the legal-hold service at each of its reads, and those are the points at which the
/// erasure is between two of its own statements.
/// </para>
/// <para>
/// The writer is the shipped key manager over the store under test, or its two statements driven directly
/// when a control needs to stop between them.
/// </para>
/// </remarks>
internal sealed class ErasureSubjectSealControls(ErasureConcurrencyControls c)
{
	private static readonly IDataSubjectHasher Hasher = ConformanceDataSubjectHasher.Instance;

	private IKeyMintLedger Ledger => (IKeyMintLedger)c.Store;

	private SubjectKeyManager Writer => new(c.Keys, Hasher, Ledger);

	// ---------------------------------------------------------------------------------------------------
	// The writer's validation
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// A writer holds a key the key store has just returned; an erasure of the subject then runs to its
	/// completion; the writer must not be handed that key. With <paramref name="existingHandle"/> the handle
	/// already held a confirmed key, so the writer's own statements change no mint row at all.
	/// </summary>
	internal async Task AWriterOvertakenByAnErasureIsHandedNoKey(bool existingHandle, CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);

		if (existingHandle)
		{
			var earlier = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
			earlier.KeyId.ShouldBe(handle, "the control's handle must be the one the write path derives.");
		}

		ErasureExecutionResult? erasure = null;
		c.Keys.OnCreated = async key =>
		{
			// The key store has answered; the writer has not validated yet. The whole erasure runs here.
			c.Keys.OnCreated = null;
			erasure = await c.CreateService().ExecuteAsync(requestId, ct);
		};

		var refusal = await Should.ThrowAsync<SubjectSealedForErasureException>(
			async () => await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct),
			"an erasure sealed the subject, destroyed the key the key store had just returned, and completed, all "
			+ "between the writer's intent and its validation. The writer was told it may use that key, so what it "
			+ "encrypts next reads back as erased.");
		refusal.ShouldNotBeNull();

		erasure.ShouldNotBeNull().Success.ShouldBeTrue(erasure.ErrorMessage);
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
		c.Keys.IsLive(handle).ShouldBeFalse("the completion was recorded while the subject's key still held material.");

		// The refused writer left nothing for an erasure to wait on.
		(await Ledger.ListHandlesAsync(owner, await SubjectHashAsync(requestId, ct), ct)).PendingMint.ShouldBeEmpty();
	}

	/// <summary>
	/// The first key-destruction pass, before the contributors, destroys the generation a writer is holding;
	/// the writer validates while that pass is still running and must be refused.
	/// </summary>
	internal async Task AWriterValidatingDuringTheFirstDestructionPassIsRefused(CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var subject = await SubjectHashAsync(requestId, ct);

		// Writer: intent recorded, and the key store returns the existing generation.
		_ = c.Keys.Provision(handle);
		var epoch = await Ledger.RecordMintIntentAsync(handle, owner, subject, ct);

		bool? validated = null;
		c.Keys.OnDeleted = async key =>
		{
			// The first pass has just destroyed that generation and has not finished.
			c.Keys.OnDeleted = null;
			validated = await Ledger.MarkMintedAsync(handle, epoch, ct);
		};

		_ = await c.CreateService().ExecuteAsync(requestId, ct);

		validated.ShouldNotBeNull("the control never reached the destruction it exists to interleave with.").ShouldBeFalse(
			"the first destruction pass destroyed the generation the writer holds and the writer was then told it "
			+ "may use it. A pass that destroys keys without sealing the subject leaves the epoch where the "
			+ "writer read it.");
	}

	/// <summary>
	/// A writer provisions while the subject is unsealed between the two passes. It is validated, and the
	/// final sealed pass destroys its key before the completion is recorded.
	/// </summary>
	internal async Task AKeyProvisionedBetweenThePassesIsDestroyedBeforeTheCompletion(CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var first = c.Keys.Provision(handle);

		SubjectKey? provisioned = null;
		var holds = HoldsThatCallBack(async checksAfterTheFirstDestruction =>
		{
			// The first hold read after a key was destroyed is the one after the first pass released its seal.
			if (checksAfterTheFirstDestruction == 1)
			{
				provisioned = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
			}
		});

		var result = await c.CreateService(holds: holds).ExecuteAsync(requestId, ct);

		var written = provisioned.ShouldNotBeNull(
			"a writer was refused while no pass was destroying keys: the subject must be unsealed between the passes.");
		var second = written.Generation.ShouldNotBeNull().ToString();
		second.ShouldNotBe(first);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(
			ErasureRequestStatus.Completed,
			"the key provisioned between the passes was validated, so it is live material the completion must "
			+ "cover: the final sealed pass destroys it and then completes.");
		c.Keys.IsLive(handle).ShouldBeFalse("a completion was recorded over a live key.");
		(await c.IsOnLedgerAsync(handle, first, ct)).ShouldBeTrue();
		(await c.IsOnLedgerAsync(handle, second, ct)).ShouldBeTrue(
			"the generation destroyed by the final pass has no destruction record, so its data would read as "
			+ "undecryptable instead of erased.");
	}

	/// <summary>
	/// A writer that arrives during the final sealed phase is refused by name and creates nothing; the same
	/// write succeeds once the erasure has completed, and provisions new material at the same handle.
	/// </summary>
	internal async Task AWriterRefusedDuringTheFinalPhaseSucceedsOnRetry(CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var erased = c.Keys.Provision(handle);

		SubjectSealedForErasureException? refusal = null;
		var holds = HoldsThatCallBack(async checksAfterTheFirstDestruction =>
		{
			// The second hold read after the destruction is the one taken under the final seal, immediately
			// before the outcome is decided.
			if (checksAfterTheFirstDestruction == 2)
			{
				try
				{
					_ = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
				}
				catch (SubjectSealedForErasureException sealedOut)
				{
					refusal = sealedOut;
				}
			}
		});

		var result = await c.CreateService(holds: holds).ExecuteAsync(requestId, ct);

		refusal.ShouldNotBeNull(
			"a key was provisioned while the erasure was between its final enumeration and its completion, so "
			+ "the completion does not cover it.").ErasureRequestId.ShouldBe(requestId);
		c.Keys.IsLive(handle).ShouldBeFalse("the refused writer must have created nothing.");
		result.Success.ShouldBeTrue(result.ErrorMessage);
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);

		// LIVENESS, and what a write to an erased subject is: new material at the same handle, under a
		// generation the erasure never destroyed. What was erased stays erased.
		var retried = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
		var fresh = retried.Generation.ShouldNotBeNull().ToString();

		retried.KeyId.ShouldBe(handle);
		fresh.ShouldNotBe(erased);
		c.Keys.IsLive(handle).ShouldBeTrue();
		(await c.IsOnLedgerAsync(handle, erased, ct)).ShouldBeTrue("the erased generation must still read as erased.");
		(await c.IsOnLedgerAsync(handle, fresh, ct)).ShouldBeFalse(
			"data written after the erasure would read back as erased.");
	}

	/// <summary>With no erasure anywhere, a writer provisions exactly as it did before the seal existed.</summary>
	internal async Task AWriterWithNoErasureRunningProvisionsAndReusesItsKey(CancellationToken ct)
	{
		var owner = new TenantId("seal-liveness");
		var subjectId = $"never-erased-{Guid.NewGuid():N}";

		var first = await Writer.GetOrCreateKeyAsync(owner, subjectId, RetentionScope.NotInAnAggregate, ct);
		var second = await Writer.GetOrCreateKeyAsync(owner, subjectId, RetentionScope.NotInAnAggregate, ct);

		second.ShouldBe(first, "a second write for the same subject must be handed the same key.");
		c.Keys.IsLive(first.KeyId).ShouldBeTrue();

		var ledger = await Ledger.ListHandlesAsync(owner, Hasher.HashDataSubjectId(subjectId), ct);
		ledger.Minted.ShouldBe([first.KeyId]);
		ledger.PendingMint.ShouldBeEmpty();
		ledger.Abandoned.ShouldBeEmpty();
	}

	// ---------------------------------------------------------------------------------------------------
	// A writer that never finished
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// A writer recorded its intent and stopped. The erasure abandons the intent and completes; the writer,
	/// should it come back, is refused.
	/// </summary>
	internal async Task ASubjectWhoseWriterStoppedMidProvisionStillCompletes(CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var subject = await SubjectHashAsync(requestId, ct);

		var epoch = await Ledger.RecordMintIntentAsync(handle, owner, subject, ct);

		var result = await c.CreateService().ExecuteAsync(requestId, ct);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(
			ErasureRequestStatus.Completed,
			"a mint intent whose writer never finished kept its data subject from ever completing an erasure.");

		var ledger = await Ledger.ListHandlesAsync(owner, subject, ct);
		ledger.Abandoned.ShouldContain(handle);
		ledger.PendingMint.ShouldBeEmpty();

		(await Ledger.MarkMintedAsync(handle, epoch, ct)).ShouldBeFalse(
			"the writer whose intent the erasure abandoned was validated when it came back.");
	}

	// ---------------------------------------------------------------------------------------------------
	// A seal holder that stops
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// An erasure stops while it holds the seal. Its request is offered again once its claim has lapsed, the
	/// execution that takes it completes, a writer then provisions, and the first erasure, resuming, destroys
	/// nothing and certifies nothing.
	/// </summary>
	internal async Task AStoppedSealHolderIsReplacedAndCanDoNothingWhenItResumes(CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var subject = await SubjectHashAsync(requestId, ct);
		_ = c.Keys.Provision(handle);

		var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		c.Keys.OnRead = async key =>
		{
			// Sealed, enumerated, and about to stage its first key. This is where the holder stops.
			c.Keys.OnRead = null;
			stopped.SetResult();
			await resume.Task;
		};

		// A claim of no duration has lapsed by the store's clock as soon as it is granted, and the seal's
		// lease is the claim's.
		var first = c.CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);
		await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);

		// While the holder is stopped a writer is refused, and told which request holds the seal.
		var refusal = await Should.ThrowAsync<SubjectSealedForErasureException>(
			() => Ledger.RecordMintIntentAsync(NewHandle(), owner, subject, ct),
			"a lapsed seal let a writer in. The holder may only be slow, and would then certify over the key.");
		refusal.ErasureRequestId.ShouldBe(requestId);

		// The request is offered again: this is the query the erasure scheduler polls.
		var offered = await ((IErasureQueryStore)c.Store.GetService(typeof(IErasureQueryStore))!)
			.GetScheduledRequestsAsync(1000, ct);
		offered.Select(static status => status.RequestId).ShouldContain(
			requestId,
			"a request whose seal holder stopped is never offered again, so its subject stays refused for ever.");

		var successor = await c.CreateService().ExecuteAsync(requestId, ct);

		successor.Success.ShouldBeTrue(successor.ErrorMessage);
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);
		c.Keys.IsLive(handle).ShouldBeFalse();

		// The seal is clear: a writer provisions, at a new generation.
		var written = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
		var deletesBeforeTheResume = c.Keys.Deletes.Count;

		resume.SetResult();
		var resumed = await first;

		resumed.Outcome.ShouldBe(
			ErasureExecutionOutcome.Superseded,
			"the erasure whose seal was taken over must stand down, not fail and not complete.");
		c.Keys.Deletes.Count.ShouldBe(
			deletesBeforeTheResume,
			"the superseded erasure destroyed a key after its successor had completed. That key was provisioned "
			+ "and validated after the completion, so its data is destroyed with no erasure covering it.");
		c.Keys.IsLive(written.KeyId).ShouldBeTrue();
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(ErasureRequestStatus.Completed);

		// And it released nothing that was not its own: the subject is still open to the next writer.
		_ = await Ledger.RecordMintIntentAsync(NewHandle(), owner, subject, ct);
	}

	/// <summary>
	/// A superseded erasure that had already enumerated must not destroy the key at a handle it enumerated: its
	/// successor may have released the seal without destroying anything, and a writer may since hold that key.
	/// </summary>
	/// <remarks>
	/// With <paramref name="keyExistsWhenRead"/> the superseded erasure read a generation, so the staged row,
	/// which presents the seal, is what refuses it. Without it the handle held nothing when it was read, nothing
	/// is staged, and the only thing between the erasure and the key store is the seal read again immediately
	/// before the destruction.
	/// </remarks>
	internal async Task ASupersededEraserDoesNotDestroyTheKeyItEnumerated(bool keyExistsWhenRead, CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var subject = await SubjectHashAsync(requestId, ct);

		if (keyExistsWhenRead)
		{
			// Writer 1 creates the generation.
			_ = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
		}

		var seals = (IErasureSubjectSealStore)c.Store.GetService(typeof(IErasureSubjectSealStore))!;

		SubjectKey? handedToTheWriter = null;
		c.Keys.OnReadAnswered = async key =>
		{
			// Eraser 1 has sealed, enumerated and read this handle, and is past its lease. Eraser 2 takes the
			// request and the seal over, and its pass stops early: it releases without destroying anything.
			c.Keys.OnReadAnswered = null;
			var takeover = await c.Store.ClaimForExecutionAsync(
				requestId, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(5), ct);
			var second = (await seals.SealAsync(requestId, owner, subject, takeover.ClaimIdentity!, ct)).Grant
				.ShouldNotBeNull("the lapsed seal was not taken over.");
			(await seals.ReleaseAsync(second, ct)).ShouldBeTrue();

			// Writer 2 finds the subject unsealed and is handed the key at this handle, validated.
			handedToTheWriter = await Writer.GetOrCreateKeyAsync(owner, c.SubjectId, RetentionScope.NotInAnAggregate, ct);
		};

		var result = await c.CreateService(claimDuration: TimeSpan.Zero).ExecuteAsync(requestId, ct);

		var written = handedToTheWriter.ShouldNotBeNull("the control never reached the takeover.");
		c.Keys.Deletes.ShouldBeEmpty(
			"a writer was told it may use the key at this handle, and the superseded eraser then destroyed it. "
			+ "The eraser must present its seal when it stages and read it again immediately before each "
			+ "destruction, and stop when it is gone.");
		c.Keys.IsLive(handle).ShouldBeTrue();
		(await c.IsOnLedgerAsync(handle, written.Generation.ShouldNotBeNull().ToString(), ct)).ShouldBeFalse();
		result.Outcome.ShouldBe(ErasureExecutionOutcome.Superseded);
	}

	// ---------------------------------------------------------------------------------------------------
	// The confirmation pass
	// ---------------------------------------------------------------------------------------------------

	/// <summary>
	/// A request waits for its provider's destruction window; a key is written for the subject while it
	/// waits; the confirmation pass must not record a plain completion over it. With a provider that can say
	/// whether a key is destroyed the live handle is named. With one that cannot, the pass says it cannot
	/// establish the state of the subject's handles, and does not complete either.
	/// </summary>
	internal async Task AConfirmationDoesNotCompleteOverAKeyWrittenWhileItWaited(bool providerCanSay, CancellationToken ct)
	{
		if (!providerCanSay)
		{
			// Answers for a staged generation, so the scheduled key can be confirmed, and cannot answer for a handle.
			c.Keys = new GenerationOnlyScriptedKeyStore();
		}

		var (requestId, handle) = await c.FileAsync(ct);
		_ = c.Keys.Provision(handle);
		c.Keys.DestroysImmediately = false;

		_ = await c.CreateService().ExecuteAsync(requestId, ct);
		(await c.StatusAsync(requestId, ct)).Status.ShouldBe(
			ErasureRequestStatus.AwaitingKeyDestruction, "the premise: the provider scheduled the destruction.");

		// Admitted, which also shows the hand-off left the subject unsealed for the days it may wait.
		var written = await c.AddMintedHandleAsync(requestId, ct);
		c.Keys.Purge(handle);

		(await c.ConfirmAsync(requestId, ct)).ShouldBeFalse();

		var status = await c.StatusAsync(requestId, ct);
		c.Keys.IsLive(written).ShouldBeTrue();

		if (providerCanSay)
		{
			status.Status.ShouldBe(
				ErasureRequestStatus.CompletedExceptConcurrentWrites,
				"a key written while the request waited is live, and the confirmation pass completed over it.");
			(status.ErrorMessage ?? string.Empty).ShouldContain(written);
		}
		else
		{
			status.Status.ShouldBe(
				ErasureRequestStatus.PartiallyCompleted,
				"the key provider cannot say whether a key is destroyed, so the pass cannot say this data subject "
				+ "has no live key. \"Cannot say\" was read as \"none live\" and a plain completion recorded.");
			(status.ErrorMessage ?? string.Empty).ShouldContain("cannot report whether a key is destroyed");
		}
	}

	// ---------------------------------------------------------------------------------------------------
	// Every way out of a pass leaves the subject unsealed
	// ---------------------------------------------------------------------------------------------------

	/// <summary>The ways an erasure leaves a pass without recording a completion.</summary>
	internal enum Exit
	{
		AHoldArrivesDuringTheDestruction,
		AKeyCannotBeDestroyed,
		TheProviderOnlySchedulesTheDestruction,
		TheHostCancelsBetweenKeys,
		AnotherInstanceTakesTheRequestOver,
	}

	/// <summary>
	/// Whatever ends a pass, the seal is released: a writer for the subject is admitted afterwards.
	/// </summary>
	internal async Task TheSubjectIsUnsealedAfter(Exit exit, CancellationToken ct)
	{
		var (requestId, handle) = await c.FileAsync(ct);
		var owner = await OwnerAsync(requestId, ct);
		var subject = await SubjectHashAsync(requestId, ct);
		_ = c.Keys.Provision(handle);
		_ = await c.AddMintedHandleAsync(requestId, ct);

		using var hostStopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
		var claimDuration = TimeSpan.FromMinutes(5);

		switch (exit)
		{
			case Exit.AHoldArrivesDuringTheDestruction:
				c.Keys.OnDelete = async key =>
				{
					c.Keys.OnDelete = null;
					_ = await c.PlaceHoldAsync(ct);
				};
				break;
			case Exit.AKeyCannotBeDestroyed:
				c.Keys.OnDelete = _ => Task.FromException(new IOException("the key store is unreachable."));
				break;
			case Exit.TheProviderOnlySchedulesTheDestruction:
				c.Keys.DestroysImmediately = false;
				break;
			case Exit.TheHostCancelsBetweenKeys:
				c.Keys.OnDeleted = _ =>
				{
					hostStopping.Cancel();
					return Task.CompletedTask;
				};
				break;
			default:
				claimDuration = TimeSpan.Zero;
				c.Keys.OnRead = async key =>
				{
					c.Keys.OnRead = null;
					_ = await c.Store.ClaimForExecutionAsync(
						requestId, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(5), ct);
				};
				break;
		}

		var result = await c.CreateService(claimDuration: claimDuration).ExecuteAsync(requestId, hostStopping.Token);

		(await c.StatusAsync(requestId, ct)).Status.ShouldNotBe(
			ErasureRequestStatus.Completed,
			$"the control did not leave the pass early ({result.Outcome}), so it shows nothing about the seal.");

		// The subject is open: an intent is recorded, with no refusal.
		_ = await Ledger.RecordMintIntentAsync(NewHandle(), owner, subject, ct);
	}

	// ---------------------------------------------------------------------------------------------------

	private async Task<TenantId> OwnerAsync(Guid requestId, CancellationToken ct) =>
		SubjectKeyHandle.OwningTenant((await c.StatusAsync(requestId, ct)).TenantId);

	private async Task<string> SubjectHashAsync(Guid requestId, CancellationToken ct) =>
		(await c.StatusAsync(requestId, ct)).DataSubjectIdHash;

	private static string NewHandle() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}".ToUpperInvariant();

	/// <summary>
	/// The real legal-hold service, calling back at each read made after the first key was destroyed, with the
	/// number of such reads so far.
	/// </summary>
	private ILegalHoldService HoldsThatCallBack(Func<int, Task> afterTheFirstDestruction)
	{
		var checks = 0;
		var holds = A.Fake<ILegalHoldService>(options => options.Wrapping(c.Holds));

		A.CallTo(() => holds.CheckHoldsByHashAsync(A<string>._, A<string?>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.ReturnsLazily(async (string hash, string? tenant, DateTimeOffset at, CancellationToken token) =>
			{
				if (c.Keys.Deletes.Count > 0)
				{
					await afterTheFirstDestruction(Interlocked.Increment(ref checks));
				}

				return await c.Holds.CheckHoldsByHashAsync(hash, tenant, at, token);
			});

		return holds;
	}
}
