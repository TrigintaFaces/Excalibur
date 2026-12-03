// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>
/// Proves that each key-journal arm of the erasure store kit can FAIL: every arm is run against a store that
/// is wrong in exactly the way the arm exists to catch, and against the correct store beside it.
/// </summary>
/// <remarks>
/// An arm nobody has seen fail is indistinguishable from one that cannot. Each wrong store here is the real
/// in-memory store with ONE behaviour replaced, so a failure is attributable to that behaviour alone.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureStoreKeyJournalArmsShould
{
	public static TheoryData<string> WrongStores => [.. Enum.GetNames<Defect>().Where(static name => name != nameof(Defect.None))];

	[Fact]
	public async Task PassEveryArmAgainstTheCorrectStore()
	{
		foreach (var defect in Enum.GetValues<Defect>().Where(static defect => defect != Defect.None))
		{
			await ArmFor(defect)(new Suite(Defect.None, presentsOrdering: UsesOrderedStore(defect)));
		}
	}

	[Theory]
	[MemberData(nameof(WrongStores))]
	public async Task FailTheArmWrittenForEachWrongStore(string wrongStore)
	{
		var defect = Enum.Parse<Defect>(wrongStore);

		_ = await Should.ThrowAsync<TestFixtureAssertionException>(
			() => ArmFor(defect)(new Suite(defect, presentsOrdering: UsesOrderedStore(defect))));
	}

	[Fact]
	public async Task FailTheOrderedArmWhenTheSuiteDeclaresACapabilityTheStoreDoesNotPresent()
	{
		var suite = new Suite(Defect.None, presentsOrdering: true, wrapOrdered: false);

		_ = await Should.ThrowAsync<TestFixtureAssertionException>(
			suite.HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce);
	}

	[Fact]
	public async Task FailTheOrderedArmWhenTheStorePresentsACapabilityTheSuiteDoesNotDeclare()
	{
		var suite = new Suite(Defect.None, presentsOrdering: false, wrapOrdered: true);

		_ = await Should.ThrowAsync<TestFixtureAssertionException>(
			suite.HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce);
	}

	/// <summary>
	/// The in-memory store tests the claim and writes the destruction record in ONE critical section. A
	/// successor that tries to take the request while the record is being written is made to wait, so the
	/// answer the recorder gets and what the successor then finds on the ledger always agree.
	/// </summary>
	[Fact]
	public async Task RecordADestructionAndTestItsClaimInOneCriticalSection()
	{
		var time = new HookedTime();
		var store = NewStore(time);
		var requestId = Guid.NewGuid();
		var warmUpId = Guid.NewGuid();
		const string Handle = "handle";
		const string Generation = "generation";

		foreach (var id in new[] { requestId, warmUpId })
		{
			await store.SaveRequestAsync(NewRequest(id), DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
		}

		// The successor's code path is run once beforehand, so the first thing its thread can block on below
		// is the request's own lock.
		_ = await store.ClaimForExecutionAsync(warmUpId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None);
		_ = await store.ClaimForExecutionAsync(warmUpId, ErasureRequestStatus.InProgress, TimeSpan.Zero, CancellationToken.None);
		_ = await store.IsGenerationDestroyedAsync(Handle, Generation, CancellationToken.None);

		var claim = (await store.ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None)).ClaimIdentity.ShouldNotBeNull();

		Thread? successor = null;
		var takeover = ErasureClaimOutcome.NotDetermined;
		bool? onLedgerWhenTheSuccessorHadTheRequest = null;

		// Runs at the store's first clock read inside the record, which is the ledger write. It returns only
		// once the successor is blocked or has finished, so the outcome does not depend on a race.
		Task? takingOver = null;

		// The in-memory store completes synchronously, so this runs to its end on the thread that starts it,
		// blocking wherever the store blocks.
		async Task TakeOverAsync()
		{
			takeover = (await store.ClaimForExecutionAsync(
				requestId, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(5), CancellationToken.None)).Outcome;
			onLedgerWhenTheSuccessorHadTheRequest =
				await store.IsGenerationDestroyedAsync(Handle, Generation, CancellationToken.None);
		}

		time.OnNextRead = () =>
		{
			successor = new Thread(() => takingOver = TakeOverAsync());
			successor.Start();

			var spin = default(SpinWait);
			while (successor.IsAlive && (successor.ThreadState & ThreadState.WaitSleepJoin) == 0)
			{
				spin.SpinOnce();
			}
		};

		var recorded = await store.RecordKeyDestroyedAsync(requestId, Handle, Generation, claim, CancellationToken.None);

		successor.ShouldNotBeNull("the store never read the clock inside the record, so the takeover was never attempted.").Join();
		await takingOver.ShouldNotBeNull();
		takeover.ShouldBe(ErasureClaimOutcome.Granted);
		onLedgerWhenTheSuccessorHadTheRequest.ShouldBe(
			recorded == ErasureJournalWriteOutcome.Applied,
			$"the recorder was answered {recorded}, and the instance that took the request over while that record "
			+ "was being written found the opposite on the ledger. The claim was tested in one step and the "
			+ "record written in another, with the takeover between them.");
	}

	private static Func<Suite, Task> ArmFor(Defect defect) => defect switch
	{
		Defect.RefusesOnlyADifferentIdentity => static suite => suite.KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused(),
		Defect.ScopesStagedGenerationsBySubjectAlone =>
			static suite => suite.GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant(),
		Defect.AnswersAMissingRequestWithAValue =>
			static suite => suite.KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException(),
		Defect.RefusesASupersededRecordOfItsOwnIntent or Defect.RecordsForASupersededClaimWithoutAnIntent =>
			static suite => suite.RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost(),
		_ => static suite => suite.HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce(),
	};

	private static bool UsesOrderedStore(Defect defect) => defect is Defect.StagesUnderAHold
		or Defect.StagesForALostClaim or Defect.ReadsTheHoldTwice or Defect.NeverReadsTheHold or Defect.AnswersHeldForEverything;

	private static InMemoryErasureStore NewStore(TimeProvider? time = null) => new(
		TestDataSubjectHasher.Instance,
		TenantContextHolder.AmbientContext,
		Options.Create(new TenantContextOptions { RequireTenant = false }),
		time ?? TimeProvider.System);

	private static ErasureRequest NewRequest(Guid id) => new()
	{
		RequestId = id,
		DataSubjectId = $"user-{Guid.NewGuid():N}",
		IdType = DataSubjectIdType.UserId,
		Scope = ErasureScope.User,
		LegalBasis = ErasureLegalBasis.DataSubjectRequest,
		RequestedBy = "test-admin",
		RequestedAt = DateTimeOffset.UtcNow,
	};

	internal enum Defect
	{
		None,
		RefusesOnlyADifferentIdentity,
		ScopesStagedGenerationsBySubjectAlone,
		AnswersAMissingRequestWithAValue,
		RefusesASupersededRecordOfItsOwnIntent,
		RecordsForASupersededClaimWithoutAnIntent,
		StagesUnderAHold,
		StagesForALostClaim,
		ReadsTheHoldTwice,
		NeverReadsTheHold,
		AnswersHeldForEverything,
	}

	private sealed class HookedTime : TimeProvider
	{
		private Action? _onNextRead;

		public Action? OnNextRead
		{
			set => _onNextRead = value;
		}

		public override DateTimeOffset GetUtcNow()
		{
			Interlocked.Exchange(ref _onNextRead, null)?.Invoke();
			return base.GetUtcNow();
		}
	}

	private sealed class Suite(Defect defect, bool presentsOrdering, bool? wrapOrdered = null) : ErasureStoreConformanceTestKit
	{
		protected override bool PresentsHoldOrderedStaging => presentsOrdering;

		protected override IErasureStore CreateStore() =>
			wrapOrdered ?? presentsOrdering ? new OrderedStore(NewStore(), defect) : new WrongStore(NewStore(), defect);

		protected override IDisposable? BeginOwnerScope(string tenantId) => TenantContextHolder.BeginScope(tenantId);
	}

	/// <summary>The in-memory store with one behaviour replaced, selected by <see cref="Defect"/>.</summary>
	private class WrongStore(InMemoryErasureStore inner, Defect defect) : IErasureStore
	{
		private readonly ConcurrentDictionary<Guid, string?> _claims = new();
		private readonly ConcurrentDictionary<Guid, string> _subjects = new();
		private readonly ConcurrentBag<(Guid RequestId, string Handle, string Generation)> _staged = [];

		protected InMemoryErasureStore Inner { get; } = inner;

		protected Defect Defect { get; } = defect;

		public Task SaveRequestAsync(ErasureRequest request, DateTimeOffset scheduledExecutionTime, CancellationToken cancellationToken)
		{
			_subjects[request.RequestId] = request.DataSubjectId;
			return Inner.SaveRequestAsync(request, scheduledExecutionTime, cancellationToken);
		}

		public Task<ErasureStatus?> GetStatusAsync(Guid requestId, CancellationToken cancellationToken) =>
			Inner.GetStatusAsync(requestId, cancellationToken);

		public async Task<ErasureWriteOutcome> UpdateStatusAsync(
			Guid requestId,
			ErasureRequestStatus status,
			ErasureRequestStatus? expectedStatus,
			string? errorMessage,
			string? claimIdentity,
			CancellationToken cancellationToken)
		{
			var outcome = await Inner.UpdateStatusAsync(requestId, status, expectedStatus, errorMessage, claimIdentity, cancellationToken);

			if (outcome == ErasureWriteOutcome.Applied)
			{
				_claims[requestId] = null;
			}

			return outcome;
		}

		public async Task<ErasureClaimResult> ClaimForExecutionAsync(
			Guid requestId, ErasureRequestStatus expectedStatus, TimeSpan claimDuration, CancellationToken cancellationToken)
		{
			var claim = await Inner.ClaimForExecutionAsync(requestId, expectedStatus, claimDuration, cancellationToken);

			if (claim.Outcome == ErasureClaimOutcome.Granted)
			{
				_claims[requestId] = claim.ClaimIdentity;
			}

			return claim;
		}

		public Task<ErasureWriteOutcome> RecordCompletionAsync(
			Guid requestId, int keysDeleted, int recordsAffected, Guid certificateId, string claimIdentity, CancellationToken cancellationToken) =>
			Inner.RecordCompletionAsync(requestId, keysDeleted, recordsAffected, certificateId, claimIdentity, cancellationToken);

		public async Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
			Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken)
		{
			// Refuses only when it finds a DIFFERENT identity: a request carrying none admits the write.
			if (Defect == Defect.RefusesOnlyADifferentIdentity
				&& _claims.TryGetValue(requestId, out var current) && current is null)
			{
				StageRegardless(requestId, keyHandle, keyGeneration);
				return ErasureJournalWriteOutcome.Applied;
			}

			try
			{
				var staged = await Inner.StageKeyDestructionAsync(requestId, keyHandle, keyGeneration, claimIdentity, cancellationToken);

				if (staged == ErasureJournalWriteOutcome.Applied)
				{
					_staged.Add((requestId, keyHandle, keyGeneration));
				}

				return staged;
			}
			catch (KeyNotFoundException) when (Defect == Defect.AnswersAMissingRequestWithAValue)
			{
				return ErasureJournalWriteOutcome.ClaimLost;
			}
		}

		public async Task<IReadOnlyList<string>> GetStagedKeyGenerationsAsync(
			Guid requestId, string keyHandle, CancellationToken cancellationToken)
		{
			if (Defect == Defect.ScopesStagedGenerationsBySubjectAlone && _subjects.TryGetValue(requestId, out var subject))
			{
				// Joined on the subject identifier and nothing else, so another tenant's request for the same
				// identifier is treated as the same person's.
				return [.. _staged
					.Where(entry => entry.Handle == keyHandle && _subjects[entry.RequestId] == subject)
					.Select(static entry => entry.Generation)
					.Distinct(StringComparer.Ordinal)];
			}

			var staged = await Inner.GetStagedKeyGenerationsAsync(requestId, keyHandle, cancellationToken);

			return [.. staged.Union(_regardless.Where(entry => entry.RequestId == requestId && entry.Handle == keyHandle)
				.Select(static entry => entry.Generation))];
		}

		public async Task<ErasureJournalWriteOutcome> RecordKeyDestroyedAsync(
			Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken)
		{
			var superseded = _claims.TryGetValue(requestId, out var current)
				&& !string.Equals(current, claimIdentity, StringComparison.Ordinal);

			if (superseded && Defect == Defect.RefusesASupersededRecordOfItsOwnIntent)
			{
				return ErasureJournalWriteOutcome.ClaimLost;
			}

			if (superseded && Defect == Defect.RecordsForASupersededClaimWithoutAnIntent)
			{
				await Inner.RecordDestroyedGenerationAsync(keyHandle, keyGeneration, cancellationToken);
				return ErasureJournalWriteOutcome.ClaimLost;
			}

			try
			{
				return await Inner.RecordKeyDestroyedAsync(requestId, keyHandle, keyGeneration, claimIdentity, cancellationToken);
			}
			catch (KeyNotFoundException) when (Defect == Defect.AnswersAMissingRequestWithAValue)
			{
				return ErasureJournalWriteOutcome.ClaimLost;
			}
		}

		public async Task<ErasureJournalWriteOutcome> RecordHandleOutcomeAsync(
			Guid requestId, ErasureHandleOutcome outcome, string claimIdentity, CancellationToken cancellationToken)
		{
			try
			{
				return await Inner.RecordHandleOutcomeAsync(requestId, outcome, claimIdentity, cancellationToken);
			}
			catch (KeyNotFoundException) when (Defect == Defect.AnswersAMissingRequestWithAValue)
			{
				return ErasureJournalWriteOutcome.ClaimLost;
			}
		}

		public Task<bool> RecordCancellationAsync(Guid requestId, string reason, string cancelledBy, CancellationToken cancellationToken) =>
			Inner.RecordCancellationAsync(requestId, reason, cancelledBy, cancellationToken);

		public virtual object? GetService(Type serviceType) =>
			Inner.GetService(serviceType) ?? (serviceType.IsInstanceOfType(Inner) ? Inner : null);

		private readonly ConcurrentBag<(Guid RequestId, string Handle, string Generation)> _regardless = [];

		/// <summary>Stages a row the real store refused, which is what a store without that refusal does.</summary>
		protected void StageRegardless(Guid requestId, string keyHandle, string keyGeneration) =>
			_regardless.Add((requestId, keyHandle, keyGeneration));
	}

	/// <summary>
	/// The same store presenting the hold-ordered staging, built over the plain staging. Correct when its
	/// defect is <see cref="Defect.None"/>.
	/// </summary>
	private sealed class OrderedStore(InMemoryErasureStore inner, Defect defect)
		: WrongStore(inner, defect), IHoldOrderedKeyDestructionStore
	{
		public string OrderingDomain => "memory://conformance";

		public async Task<HoldOrderedStageOutcome> StageKeyDestructionUnlessHeldAsync(
			Guid requestId,
			string keyHandle,
			string keyGeneration,
			string claimIdentity,
			ErasureSealGrant? seal,
			Func<CancellationToken, Task<bool>> isHeldAsync,
			CancellationToken cancellationToken)
		{
			var held = Defect != Defect.NeverReadsTheHold && await isHeldAsync(cancellationToken);

			if (Defect == Defect.ReadsTheHoldTwice)
			{
				held = await isHeldAsync(cancellationToken);
			}

			if (Defect == Defect.AnswersHeldForEverything || (held && Defect != Defect.StagesUnderAHold))
			{
				return HoldOrderedStageOutcome.Held;
			}

			var staged = await Inner.StageKeyDestructionAsync(requestId, keyHandle, keyGeneration, claimIdentity, cancellationToken);

			if (staged == ErasureJournalWriteOutcome.ClaimLost)
			{
				if (Defect == Defect.StagesForALostClaim)
				{
					StageRegardless(requestId, keyHandle, keyGeneration);
				}

				return HoldOrderedStageOutcome.ClaimLost;
			}

			return held ? HoldOrderedStageOutcome.Held : HoldOrderedStageOutcome.Staged;
		}

		public override object? GetService(Type serviceType) =>
			serviceType == typeof(IHoldOrderedKeyDestructionStore) ? this : base.GetService(serviceType);
	}
}
