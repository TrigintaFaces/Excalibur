// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Inbox.InMemory;
using Excalibur.Testing.Conformance;

using InMemoryInboxOptions = Excalibur.Inbox.InMemory.InMemoryInboxOptions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>
/// Conformance tests for <see cref="InMemoryInboxStore"/> validating IInboxStore contract compliance.
/// </summary>
/// <remarks>
/// InMemoryInboxStore directly implements <see cref="IInboxStore"/> from Excalibur.Dispatch.Inbox,
/// so no adapter is needed. The conformance test kit validates the contract compliance.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Pattern", "STORE")]
public sealed class InMemoryInboxStoreConformanceTests : InboxStoreConformanceTestKit
{
	/// <summary>
	/// The clock the store under test reads, seeded at the real current instant.
	/// </summary>
	/// <remarks>
	/// Seeded from <see cref="DateTimeOffset.UtcNow"/> rather than left at its epoch default because the
	/// cleanup arms pass a REAL cutoff to the store while the store stamps its entries from THIS clock. A
	/// clock parked decades in the past would make every entry look ancient against that cutoff, and the
	/// arm asserting recent entries are preserved would fail on a store that is behaving correctly.
	/// </remarks>
	private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

	/// <inheritdoc />
	protected override IInboxStore CreateStore()
	{
		var options = Options.Create(new InMemoryInboxOptions
		{
			MaxEntries = 10000,
			RetentionPeriod = TimeSpan.FromHours(24)
		});

		var logger = NullLogger<InMemoryInboxStore>.Instance;

		// The ambient context, not a fixed one: the kit's isolation arms use ONE store and vary the
		// ambient tenant around it, which is the topology a host runs. A store bound to a fixed tenant
		// would address one partition for every arm and pass isolation without exercising it.
		return new InMemoryInboxStore(options, logger, new ConformanceAmbientTenantContext(), _clock);
	}

	/// <summary>
	/// Advances the store's own clock past the lease rather than waiting out the lease in real time.
	/// </summary>
	/// <param name="leaseDuration">The lease whose expiry must be passed.</param>
	/// <param name="cancellationToken">Unused: nothing is awaited.</param>
	/// <returns>A completed task.</returns>
	/// <remarks>
	/// This store is the only one that can do this. Its expiry is evaluated against an injected
	/// <see cref="TimeProvider"/>, because a single in-process store IS the single clock its callers share;
	/// every remote provider must instead compare against its own server clock, which no test can move. So
	/// the reclaim here happens at a decided instant rather than a waited one, and the arm cannot be made
	/// to flap by a loaded machine.
	/// </remarks>
	protected override Task ExpireLeaseAsync(TimeSpan leaseDuration, CancellationToken cancellationToken)
	{
		// One millisecond past the lease. The store's predicate is a strict "expiry < now", so landing
		// exactly ON the expiry would leave it unexpired and turn this into the flake it exists to remove.
		_clock.Advance(leaseDuration + TimeSpan.FromMilliseconds(1));

		return Task.CompletedTask;
	}

	#region Create Tests

	[Fact]
	public Task CreateEntryAsync_NewEntry_ShouldSucceed_Test() =>
		CreateEntryAsync_NewEntry_ShouldSucceed();

	[Fact]
	public Task CreateEntryAsync_DuplicateEntry_ShouldThrow_Test() =>
		CreateEntryAsync_DuplicateEntry_ShouldThrow();

	[Fact]
	public Task CreateEntryAsync_WithAllMetadata_ShouldPreserve_Test() =>
		CreateEntryAsync_WithAllMetadata_ShouldPreserve();

	#endregion Create Tests

	#region Process Tests

	[Fact]
	public Task MarkProcessedAsync_ExistingEntry_ShouldSucceed_Test() =>
		MarkProcessedAsync_ExistingEntry_ShouldSucceed();

	[Fact]
	public Task TryMarkAsProcessedAsync_FirstTime_ShouldReturnTrue_Test() =>
		TryMarkAsProcessedAsync_FirstTime_ShouldReturnTrue();

	[Fact]
	public Task TryMarkAsProcessedAsync_AlreadyProcessed_ShouldReturnFalse_Test() =>
		TryMarkAsProcessedAsync_AlreadyProcessed_ShouldReturnFalse();

	[Fact]
	public Task IsProcessedAsync_ProcessedMessage_ShouldReturnTrue_Test() =>
		IsProcessedAsync_ProcessedMessage_ShouldReturnTrue();

	[Fact]
	public Task IsProcessedAsync_UnprocessedMessage_ShouldReturnFalse_Test() =>
		IsProcessedAsync_UnprocessedMessage_ShouldReturnFalse();

	#endregion Process Tests

	#region Fail Tests

	[Fact]
	public Task MarkFailedAsync_ExistingEntry_ShouldSetStatusAndError_Test() =>
		MarkFailedAsync_ExistingEntry_ShouldSetStatusAndError();

	[Fact]
	public Task MarkFailedAsync_ShouldIncrementRetryCount_Test() =>
		MarkFailedAsync_ShouldIncrementRetryCount();

	[Fact]
	public Task GetAllTenantsFailedEntriesAsync_ShouldRespectMaxRetries_Test() =>
		GetAllTenantsFailedEntriesAsync_ShouldRespectMaxRetries();

	[Fact]
	public Task GetAllTenantsFailedEntriesAsync_MustReturnEveryTenantsFailedEntries_Test() =>
		GetAllTenantsFailedEntriesAsync_MustReturnEveryTenantsFailedEntries();

	[Fact]
	public Task AdminMarkFailed_ForAnExistingEntry_MustReportAppliedAndSetTheRetryCount_Test() =>
		AdminMarkFailed_ForAnExistingEntry_MustReportAppliedAndSetTheRetryCount();

	[Fact]
	public Task AdminMarkFailed_MustAddressTheTenantItIsGiven_NotTheAmbientOne_Test() =>
		AdminMarkFailed_MustAddressTheTenantItIsGiven_NotTheAmbientOne();

	[Fact]
	public Task AdminMarkFailed_ForAPartitionTheEntryIsNotIn_MustReportEntryNotFound_AndLeaveItUntouched_Test() =>
		AdminMarkFailed_ForAPartitionTheEntryIsNotIn_MustReportEntryNotFound_AndLeaveItUntouched();

	[Fact]
	public Task AdminMarkFailed_ForAnAbsentEntry_MustReportEntryNotFound_RatherThanThrow_Test() =>
		AdminMarkFailed_ForAnAbsentEntry_MustReportEntryNotFound_RatherThanThrow();

	[Fact]
	public Task AdminMarkFailed_ForAProcessedEntry_MustReportAlreadyProcessed_AndLeaveItUnchanged_Test() =>
		AdminMarkFailed_ForAProcessedEntry_MustReportAlreadyProcessed_AndLeaveItUnchanged();


	#endregion Fail Tests

	#region Query Tests

	[Fact]
	public Task GetEntryAsync_Existing_ShouldReturnEntry_Test() =>
		GetEntryAsync_Existing_ShouldReturnEntry();

	[Fact]
	public Task GetEntryAsync_NonExistent_ShouldReturnNull_Test() =>
		GetEntryAsync_NonExistent_ShouldReturnNull();

	[Fact]
	public Task GetAllTenantsStatisticsAsync_ShouldReturnCorrectCounts_Test() =>
		GetAllTenantsStatisticsAsync_ShouldReturnCorrectCounts();

	#endregion Query Tests

	#region Cleanup Tests

	[Fact]
	public Task CleanupAllTenantsProcessedEntriesAsync_OldProcessed_ShouldRemove_Test() =>
		CleanupAllTenantsProcessedEntriesAsync_OldProcessed_ShouldRemove();

	[Fact]
	public Task CleanupAllTenantsProcessedEntriesAsync_ShouldPreserveRecent_Test() =>
		CleanupAllTenantsProcessedEntriesAsync_ShouldPreserveRecent();

	#endregion Cleanup Tests

	#region Isolation Tests

	[Fact]
	public Task Entries_ShouldIsolateByMessageIdAndHandlerType_Test() =>
		Entries_ShouldIsolateByMessageIdAndHandlerType();

	[Fact]
	public Task SameMessageId_DifferentHandlers_ShouldBeIndependent_Test() =>
		SameMessageId_DifferentHandlers_ShouldBeIndependent();

	#endregion Isolation Tests

	#region Edge Cases

	[Fact]
	public Task GetAllTenantsEntriesAsync_ShouldReturnAllEntries_Test() =>
		GetAllTenantsEntriesAsync_ShouldReturnAllEntries();

	#endregion Edge Cases

	#region Tenant Isolation Tests

	[Fact]
	public Task TryMarkAsProcessed_SameMessageIdInAnotherTenant_MustNotBeSwallowedAsADuplicate_Test() =>
		TryMarkAsProcessed_SameMessageIdInAnotherTenant_MustNotBeSwallowedAsADuplicate();

	[Fact]
	public Task IsProcessed_MustNotReportAnotherTenantsMessageAsProcessed_Test() =>
		IsProcessed_MustNotReportAnotherTenantsMessageAsProcessed();

	[Fact]
	public Task CreateEntry_SameMessageIdInAnotherTenant_MustNotCollide_Test() =>
		CreateEntry_SameMessageIdInAnotherTenant_MustNotCollide();

	#endregion Tenant Isolation Tests



	#region Concurrency Tests

	[Fact]
	public Task ConcurrentClaimAndMark_MustElectExactlyOneWinner_AndKeepTheProcessedMarker_Test() =>
		ConcurrentClaimAndMark_MustElectExactlyOneWinner_AndKeepTheProcessedMarker();

	[Fact]
	public Task ExpiredLease_MustBeReclaimableByAnotherProcessor_Test() =>
		ExpiredLease_MustBeReclaimableByAnotherProcessor();

	[Fact]
	public Task LiveLease_MustNotBeReclaimableByAnotherProcessor_Test() =>
		LiveLease_MustNotBeReclaimableByAnotherProcessor();

	[Fact]
	public Task ExpiredLease_MustBeReadmittedByTheRetryDrainRead_Test() =>
		ExpiredLease_MustBeReadmittedByTheRetryDrainRead();

	[Fact]
	public Task LiveLease_MustNotBeReadmittedByTheRetryDrainRead_Test() =>
		LiveLease_MustNotBeReadmittedByTheRetryDrainRead();

	[Fact]
	public Task LeaselessClaim_MustNotBeReclaimableByTheLeasePath_Test() =>
		LeaselessClaim_MustNotBeReclaimableByTheLeasePath();

	[Fact]
	public Task ReleasedClaim_MustBeReadmittedForRedelivery_Test() =>
		ReleasedClaim_MustBeReadmittedForRedelivery();

	[Fact]
	public Task Release_MustNoOpOnAnUnheldClaim_AndMustNotEraseAFinalizedRecord_Test() =>
		Release_MustNoOpOnAnUnheldClaim_AndMustNotEraseAFinalizedRecord();

	#endregion Concurrency Tests

	#region Suite Wiring

	[Fact]
	public Task ProcessedEntry_MustNotBeReadmittedByTheClaimPath_Test() =>
		ProcessedEntry_MustNotBeReadmittedByTheClaimPath();

	[Fact]
	public Task ProcessedEntry_MustNotBeDemotedByTheProcessingMark_Test() =>
		ProcessedEntry_MustNotBeDemotedByTheProcessingMark();

	[Fact]
	public Task RetryAdmission_MustNotRecreateAnAbsentEntry_Test() => RetryAdmission_MustNotRecreateAnAbsentEntry();

	[Fact]
	public Task RetryAdmission_MustUseCurrentRetryState_Test() => RetryAdmission_MustUseCurrentRetryState();

	[Fact]
	public Task RetryFailure_MustPreserveTheMessageAndRejectObsoleteReceipts_Test() => RetryFailure_MustPreserveTheMessageAndRejectObsoleteReceipts();

	[Fact]
	public Task RetryFailure_MustRespectBackoffCapability_Test() => RetryFailure_MustRespectBackoffCapability();

	[Fact]
	public Task FailedEntry_MustBeReAdmittedByTheLeasePath_Test() =>
		FailedEntry_MustBeReAdmittedByTheLeasePath();

	[Fact]
	public Task LapsedHolderCompletion_MustBeRecorded_AndASuccessorsFailureMustNotClearIt_Test() =>
		LapsedHolderCompletion_MustBeRecorded_AndASuccessorsFailureMustNotClearIt();

	[Fact]
	public Task FailedEntry_MustNotBeReadmittedByTheClaimPath_Test() =>
		FailedEntry_MustNotBeReadmittedByTheClaimPath();

	// Wired, and it reports UNVERIFIED BY CONSTRUCTION here rather than passing. On this store every
	// writer of Failed clears the lease term, so the live-term state the arm needs is not constructible:
	// the TryMarkFailedPreservingTheLeaseAsync hook returns false and the arm declares the absence of a
	// code path instead of asserting over a state it never built. The guarantee doc binds the arm to the
	// four providers where the state IS constructible (SqlServer, Oracle, DynamoDB, Firestore).
	//
	// It is wired anyway, deliberately: the kit's wiring guard counts arms exposed to the runner, and an
	// arm left unwired because "it cannot apply here" is indistinguishable from one forgotten. Declaring
	// it keeps the absence VISIBLE and keeps the count honest.
	[Fact]
	public Task FailedEntryHoldingALiveTerm_MustNotBeAdmittedByTheLeasePath_Test() =>
		FailedEntryHoldingALiveTerm_MustNotBeAdmittedByTheLeasePath();

	// The mark-failed outcome arms. These arrived with the InboxMarkFailedOutcome contract change and were
	// wired into the nine PROVIDER suites, every one of which needs a real container or emulator. This suite
	// is the only one that runs with no infrastructure, so until these wrappers existed the four arms were
	// present, correct, and executed by nothing that runs in CI — which the kit's own wiring check was
	// already saying out loud: it was RED here, naming all four.

	[Fact]
	public Task CoreMarkFailed_ForAnExistingEntry_MustReportApplied_Test() =>
		CoreMarkFailed_ForAnExistingEntry_MustReportApplied();

	[Fact]
	public Task CoreMarkFailed_ForAnAbsentEntry_MustReportEntryNotFoundAndNotThrow_Test() =>
		CoreMarkFailed_ForAnAbsentEntry_MustReportEntryNotFoundAndNotThrow();

	[Fact]
	public Task CoreMarkFailed_ForAProcessedEntry_MustReportAlreadyProcessedAndLeaveItUnchanged_Test() =>
		CoreMarkFailed_ForAProcessedEntry_MustReportAlreadyProcessedAndLeaveItUnchanged();

	/// <summary>
	/// Wired so the kit's wiring check stays honest, but it DECLINES on this store and proves nothing here.
	/// </summary>
	/// <remarks>
	/// <c>InMemoryInboxStore</c> implements <c>IInboxStore</c>, <c>IProcessingTrackingInboxStore</c>,
	/// <c>IClaimableInboxStore</c>, <c>ILeasedInboxStore</c> and <c>IInboxStoreAdmin</c> — and NOT
	/// <c>IBackoffSchedulableInboxStore</c>. The arm reads the capability the same way the processor does and
	/// returns early when it is absent, which is correct: asserting an optional capability against a store
	/// that never claimed it would fail for the wrong reason. Stated explicitly because a green here is a
	/// DECLINE, not a pass, and the three arms above are the ones carrying real coverage in this suite.
	/// Backoff scheduling is proved by the provider suites that declare the capability.
	/// </remarks>
	[Fact]
	public Task BackoffMarkFailed_ForAnExistingEntry_MustReportApplied_Test() =>
		BackoffMarkFailed_ForAnExistingEntry_MustReportApplied();

	/// <summary>
	/// Fails if this suite stops exposing any arm the kit declares.
	/// </summary>
	/// <remarks>
	/// An arm nobody wires never executes, and an arm that never executes cannot fail — in the results it
	/// is indistinguishable from one that passed. That is why the wiring is checked rather than trusted to
	/// survive an edit: a new arm added to the shipped kit turns this red here instead of going silently
	/// unrun.
	/// </remarks>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	#endregion
	[Fact]
	public Task RecoveryInventory_MustIncludeExhaustedEntriesUntilAcknowledged_Test() => RecoveryInventory_MustIncludeExhaustedEntriesUntilAcknowledged();

	[Fact]
	public Task RecoveryDisposition_MustBindAdministrativeTenantAndCount_Test() => RecoveryDisposition_MustBindAdministrativeTenantAndCount();

	[Fact]
	public Task RecoveryAdmission_MustRecheckStateFloorAndExpiredOwnership_Test() => RecoveryAdmission_MustRecheckStateFloorAndExpiredOwnership();

	[Fact]
	public Task RecoveryDisposition_MustFenceReceiptsAndPermitOrdinaryRestart_Test() => RecoveryDisposition_MustFenceReceiptsAndPermitOrdinaryRestart();

	[Fact]
	public Task RecoveryDisposition_MustRejectInvalidRequestsWithoutMutation_Test() => RecoveryDisposition_MustRejectInvalidRequestsWithoutMutation();

}
