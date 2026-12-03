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
/// Proves that each subject-seal arm of the erasure store kit can fail: every arm is run against a store that
/// gets one statement of the seal wrong, and must reject it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureStoreSubjectSealArmsShould
{
	public static TheoryData<string> WrongStores => [.. Enum.GetNames<Defect>().Where(static name => name != nameof(Defect.None))];

	[Fact]
	public async Task PassEveryArmAgainstTheCorrectStore()
	{
		foreach (var defect in Enum.GetValues<Defect>().Where(static defect => defect != Defect.None))
		{
			await ArmFor(defect)(new Suite(Defect.None));
		}
	}

	[Theory]
	[MemberData(nameof(WrongStores))]
	public async Task FailTheArmWrittenForEachWrongStore(string wrongStore)
	{
		var defect = Enum.Parse<Defect>(wrongStore);

		_ = await Should.ThrowAsync<TestFixtureAssertionException>(() => ArmFor(defect)(new Suite(defect)));
	}

	[Fact]
	public async Task FailWhenTheSuiteDeclaresASealTheStoreDoesNotPresent()
	{
		var suite = new Suite(Defect.None, declares: true, presents: false);

		_ = await Should.ThrowAsync<TestFixtureAssertionException>(
			suite.SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken);
	}

	[Fact]
	public async Task FailWhenTheStorePresentsASealTheSuiteDoesNotDeclare()
	{
		var suite = new Suite(Defect.None, declares: false, presents: true);

		_ = await Should.ThrowAsync<TestFixtureAssertionException>(
			suite.SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken);
	}

	private static Func<Suite, Task> ArmFor(Defect defect) => defect switch
	{
		Defect.SealsOverALiveSeal =>
			static suite => suite.SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken(),
		Defect.ListsWithoutTheSeal or Defect.StagesWithoutTheSeal or Defect.CompletesWithoutTheSeal
			or Defect.ReleasesAnySeal or Defect.AdmitsAWriterToALapsedSeal =>
			static suite => suite.SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything(),
		Defect.RecordsAnIntentForASealedSubject =>
			static suite => suite.SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing(),
		Defect.ConfirmsEveryMint or Defect.ValidatesTheSealAndNotTheEpoch =>
			static suite => suite.SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal(),
		Defect.KeepsTheSealWhenTheRunEnds =>
			static suite => suite.SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal(),
		Defect.NeverAbandonsAnIntent =>
			static suite => suite.SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem(),
		_ => static suite => suite.SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded(),
	};

	private static InMemoryErasureStore NewStore() => new(
		TestDataSubjectHasher.Instance,
		TenantContextHolder.AmbientContext,
		Options.Create(new TenantContextOptions { RequireTenant = false }),
		TimeProvider.System);

	/// <summary>One wrong statement each. The name says what the store does that it must not.</summary>
	internal enum Defect
	{
		None,
		SealsOverALiveSeal,
		ListsWithoutTheSeal,
		StagesWithoutTheSeal,
		CompletesWithoutTheSeal,
		ReleasesAnySeal,
		AdmitsAWriterToALapsedSeal,
		RecordsAnIntentForASealedSubject,
		ConfirmsEveryMint,
		ValidatesTheSealAndNotTheEpoch,
		NeverAbandonsAnIntent,
		CompletesOverAnUnresolvedIntent,
		KeepsTheSealWhenTheRunEnds,
	}

	private sealed class Suite(Defect defect, bool declares = true, bool presents = true) : ErasureStoreConformanceTestKit
	{
		protected override bool PresentsSubjectSeal => declares;

		protected override IErasureStore CreateStore() => new WrongStore(NewStore(), defect, presents);

		protected override IDisposable? BeginOwnerScope(string tenantId) => TenantContextHolder.BeginScope(tenantId);
	}

	/// <summary>
	/// The in-memory store with one statement of the seal replaced by a wrong one.
	/// </summary>
	private sealed class WrongStore(InMemoryErasureStore inner, Defect defect, bool presents)
		: IErasureStore, IKeyMintLedger, IErasureSubjectSealStore
	{
		// What this wrapper has seen granted, so a wrong statement can act on a seal its caller does not hold.
		private readonly ConcurrentDictionary<(string Owner, string Subject), ErasureSealGrant> _current = new();
		private readonly ConcurrentDictionary<string, (string Owner, string Subject)> _subjectOf = new(StringComparer.Ordinal);

		public bool IsDurable => inner.IsDurable;

		public object? GetService(Type serviceType) =>
			serviceType == typeof(IErasureSubjectSealStore) ? (presents ? this : null)
			: serviceType == typeof(IKeyMintLedger) ? this
			: inner.GetService(serviceType);

		public async Task<ErasureSealResult> SealAsync(
			Guid requestId, TenantId owner, string dataSubjectIdHash, string claimIdentity, CancellationToken cancellationToken)
		{
			var result = await inner.SealAsync(requestId, owner, dataSubjectIdHash, claimIdentity, cancellationToken);

			if (result.Outcome == ErasureSealOutcome.HeldByAnother
				&& defect == Defect.SealsOverALiveSeal
				&& _current.TryGetValue((owner.Value, dataSubjectIdHash), out var holder))
			{
				_ = await inner.ReleaseAsync(holder, cancellationToken);
				result = await inner.SealAsync(requestId, owner, dataSubjectIdHash, claimIdentity, cancellationToken);
			}

			if (result.Grant is { } grant)
			{
				_current[(owner.Value, dataSubjectIdHash)] = grant;
				_sealedFor[(owner.Value, dataSubjectIdHash)] = requestId;
			}

			return result;
		}

		public async Task<MintLedgerSnapshot?> ListHandlesAsync(ErasureSealGrant seal, CancellationToken cancellationToken)
		{
			if (defect == Defect.NeverAbandonsAnIntent && await inner.IsHeldAsync(seal, cancellationToken))
			{
				return await inner.ListHandlesAsync(seal.Owner, seal.DataSubjectIdHash, cancellationToken);
			}

			return await inner.ListHandlesAsync(seal, cancellationToken)
				?? (defect == Defect.ListsWithoutTheSeal
					? await inner.ListHandlesAsync(seal.Owner, seal.DataSubjectIdHash, cancellationToken)
					: null);
		}

		public async Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
			ErasureSealGrant seal, Guid requestId, string keyHandle, string keyGeneration, CancellationToken cancellationToken)
		{
			var staged = await inner.StageKeyDestructionAsync(seal, requestId, keyHandle, keyGeneration, cancellationToken);

			return staged == ErasureJournalWriteOutcome.SealLost && defect == Defect.StagesWithoutTheSeal
				? await inner.StageKeyDestructionAsync(requestId, keyHandle, keyGeneration, seal.ClaimIdentity, cancellationToken)
				: staged;
		}

		public async Task<ErasureWriteOutcome> RecordCompletionAsync(
			ErasureSealGrant seal, Guid requestId, int keysDeleted, int recordsAffected, Guid certificateId, CancellationToken cancellationToken)
		{
			var outcome = await inner.RecordCompletionAsync(seal, requestId, keysDeleted, recordsAffected, certificateId, cancellationToken);

			if (outcome == ErasureWriteOutcome.SealLost && defect == Defect.CompletesWithoutTheSeal)
			{
				return await inner.RecordCompletionAsync(
					requestId, keysDeleted, recordsAffected, certificateId, seal.ClaimIdentity, cancellationToken);
			}

			if (outcome == ErasureWriteOutcome.MintInFlight && defect == Defect.CompletesOverAnUnresolvedIntent)
			{
				_ = await inner.ListHandlesAsync(seal, cancellationToken);
				return await inner.RecordCompletionAsync(seal, requestId, keysDeleted, recordsAffected, certificateId, cancellationToken);
			}

			return outcome;
		}

		public async Task<bool> IsHeldAsync(ErasureSealGrant seal, CancellationToken cancellationToken) =>
			_kept.ContainsKey((seal.Owner.Value, seal.DataSubjectIdHash)) || await inner.IsHeldAsync(seal, cancellationToken);

		// The wrong rule: a status write ends the run and leaves the request's seal where it was.
		private readonly ConcurrentDictionary<(string Owner, string Subject), Guid> _kept = new();
		private readonly ConcurrentDictionary<(string Owner, string Subject), Guid> _sealedFor = new();

		public async Task<bool> ReleaseAsync(ErasureSealGrant seal, CancellationToken cancellationToken)
		{
			if (await inner.ReleaseAsync(seal, cancellationToken))
			{
				return true;
			}

			return defect == Defect.ReleasesAnySeal
				&& _current.TryGetValue((seal.Owner.Value, seal.DataSubjectIdHash), out var holder)
				&& await inner.ReleaseAsync(holder, cancellationToken);
		}

		public async Task<long> RecordMintIntentAsync(
			string keyHandle, TenantId tenantId, string dataSubjectIdHash, CancellationToken cancellationToken)
		{
			_subjectOf[keyHandle] = (tenantId.Value, dataSubjectIdHash);

			if (_kept.TryGetValue((tenantId.Value, dataSubjectIdHash), out var keptFor))
			{
				throw SubjectSealedForErasureException.Sealed(keptFor);
			}

			try
			{
				return await inner.RecordMintIntentAsync(keyHandle, tenantId, dataSubjectIdHash, cancellationToken);
			}
			catch (SubjectSealedForErasureException) when (defect == Defect.RecordsAnIntentForASealedSubject)
			{
				return 0;
			}
			catch (SubjectSealedForErasureException) when (
				defect == Defect.AdmitsAWriterToALapsedSeal
				&& _current.TryGetValue((tenantId.Value, dataSubjectIdHash), out var holder))
			{
				// The wrong rule: a seal whose lease has lapsed is treated as no seal at all.
				_ = await inner.ReleaseAsync(holder, cancellationToken);
				return await inner.RecordMintIntentAsync(keyHandle, tenantId, dataSubjectIdHash, cancellationToken);
			}
		}

		public async Task<bool> MarkMintedAsync(string keyHandle, long sealEpoch, CancellationToken cancellationToken)
		{
			if (defect == Defect.ValidatesTheSealAndNotTheEpoch
				&& _subjectOf.TryGetValue(keyHandle, out var subject)
				&& _current.TryGetValue(subject, out var latest))
			{
				// Presents whatever the epoch is now, so only "unsealed" is ever tested.
				sealEpoch = latest.Epoch;
			}

			var valid = await inner.MarkMintedAsync(keyHandle, sealEpoch, cancellationToken);

			return valid || defect == Defect.ConfirmsEveryMint;
		}

		public Task<MintLedgerSnapshot> ListHandlesAsync(TenantId tenantId, string dataSubjectIdHash, CancellationToken cancellationToken) =>
			inner.ListHandlesAsync(tenantId, dataSubjectIdHash, cancellationToken);

		public Task SaveRequestAsync(ErasureRequest request, DateTimeOffset scheduledExecutionTime, CancellationToken cancellationToken) =>
			inner.SaveRequestAsync(request, scheduledExecutionTime, cancellationToken);

		public Task<ErasureStatus?> GetStatusAsync(Guid requestId, CancellationToken cancellationToken) =>
			inner.GetStatusAsync(requestId, cancellationToken);

		public async Task<ErasureWriteOutcome> UpdateStatusAsync(
			Guid requestId, ErasureRequestStatus status, ErasureRequestStatus? expectedStatus, string? errorMessage,
			string? claimIdentity, CancellationToken cancellationToken)
		{
			var outcome = await inner.UpdateStatusAsync(requestId, status, expectedStatus, errorMessage, claimIdentity, cancellationToken);

			if (defect == Defect.KeepsTheSealWhenTheRunEnds && outcome == ErasureWriteOutcome.Applied)
			{
				foreach (var (subject, heldFor) in _sealedFor)
				{
					if (heldFor == requestId)
					{
						_kept[subject] = requestId;
					}
				}
			}

			return outcome;
		}

		public Task<ErasureClaimResult> ClaimForExecutionAsync(
			Guid requestId, ErasureRequestStatus expectedStatus, TimeSpan claimDuration, CancellationToken cancellationToken) =>
			inner.ClaimForExecutionAsync(requestId, expectedStatus, claimDuration, cancellationToken);

		public Task<ErasureWriteOutcome> RecordCompletionAsync(
			Guid requestId, int keysDeleted, int recordsAffected, Guid certificateId, string claimIdentity, CancellationToken cancellationToken) =>
			inner.RecordCompletionAsync(requestId, keysDeleted, recordsAffected, certificateId, claimIdentity, cancellationToken);

		public Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
			Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken) =>
			inner.StageKeyDestructionAsync(requestId, keyHandle, keyGeneration, claimIdentity, cancellationToken);

		public Task<IReadOnlyList<string>> GetStagedKeyGenerationsAsync(
			Guid requestId, string keyHandle, CancellationToken cancellationToken) =>
			inner.GetStagedKeyGenerationsAsync(requestId, keyHandle, cancellationToken);

		public Task<ErasureJournalWriteOutcome> RecordKeyDestroyedAsync(
			Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken) =>
			inner.RecordKeyDestroyedAsync(requestId, keyHandle, keyGeneration, claimIdentity, cancellationToken);

		public Task<ErasureJournalWriteOutcome> RecordHandleOutcomeAsync(
			Guid requestId, ErasureHandleOutcome outcome, string claimIdentity, CancellationToken cancellationToken) =>
			inner.RecordHandleOutcomeAsync(requestId, outcome, claimIdentity, cancellationToken);

		public Task<bool> RecordCancellationAsync(Guid requestId, string reason, string cancelledBy, CancellationToken cancellationToken) =>
			inner.RecordCancellationAsync(requestId, reason, cancelledBy, cancellationToken);
	}
}
