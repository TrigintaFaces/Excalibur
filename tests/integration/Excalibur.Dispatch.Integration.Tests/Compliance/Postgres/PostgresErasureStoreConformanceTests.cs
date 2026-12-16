// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Compliance;
using Excalibur.Compliance.Postgres.Erasure;
using Excalibur.Dispatch.Integration.Tests.Compliance;
using Excalibur.Testing.Conformance;


namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>
/// Runs the shared erasure conformance kit against the REAL Postgres store.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHY THIS EXISTS.</b> Before this class, <c>PostgresErasureStore</c> was referenced by exactly one
/// test file in the repository — a disposal test shared with several other stores — and derived from
/// <see cref="ErasureStoreConformanceTestKit"/> nowhere. All 24 arms ran against the in-memory store
/// alone. Of the two SQL engines this was the thinner side: SqlServer at least had unit tests and a
/// tenant-isolation integration test, and Postgres had neither.
/// </para>
/// <para>
/// <b>Why an engine-specific class rather than a shared generic one.</b> The two engines diverge in the
/// things most likely to break: identifier casing (Postgres folds unquoted identifiers to lower case, so
/// the table names below are lower-case where the SqlServer fixture is Pascal), parameter binding, and
/// timestamp handling. A shared harness parameterised over a connection string would hide exactly the
/// divergence class this pair exists to detect.
/// </para>
/// <para>
/// <b>What a green run here does and does not prove.</b> It proves this store satisfies the arms the kit
/// declares, against a real database engine. It does <b>not</b> prove the arms are sufficient — the kit
/// is the contract, and a contract can be incomplete. One arm below names a tenant filter; whether it
/// detects a cross-tenant disclosure rather than merely exercising the parameter is a property of the
/// kit, not of this class, and is not asserted here.
/// </para>
/// <para>
/// <b>Every arm is surfaced deliberately.</b> The arms are inherited wholesale and each is wrapped as a
/// <c>[Fact]</c> below, so adding an arm to the kit does not silently skip this provider — an un-wrapped
/// arm becomes a visible omission in this file rather than an absence nobody can see.
/// </para>
/// <para>
/// <b>No hand-written DDL, and per-instance tables.</b> The store provisions its own schema
/// (<c>AutoCreateSchema</c>), which keeps a fixture-declared copy from drifting ahead of or behind the
/// shipped one. The suffix isolates each arm into its own pair of tables on the shared container, so a
/// bounded read such as <c>GetScheduledRequestsAsync</c> cannot be pushed past its page bound by residue
/// from an earlier arm.
/// </para>
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class PostgresErasureStoreConformanceTests : ErasureStoreConformanceTestKit
{

	/// <summary>
	/// Exposes the kit's own wiring check to the runner. The check is an arm like any other, so a
	/// suite that omits THIS member disables it silently -- the one gap it cannot report itself.
	/// </summary>
	/// <returns>A completed task when every arm in the kit is wired.</returns>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() =>
		ConformanceSuite_ShouldWireEveryArm();

	private readonly PostgresFixture _fixture;

	/// <summary>
	/// Isolates this instance's tables. One xUnit instance per test, so this is per-arm isolation.
	/// </summary>
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public PostgresErasureStoreConformanceTests(PostgresFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	protected override IErasureStore CreateStore() => CreateStore(requireTenant: false);

	/// <inheritdoc />
	/// <remarks>
	/// The same store, with tenancy REQUIRED. One arm needs it: an ambient-tenant term copied from a
	/// neighbouring statement is guarded by that flag, so under optional tenancy the term compiles to
	/// nothing and an arm cannot tell the defect from the fix.
	/// </remarks>
	protected override IErasureStore? CreateTenantRequiringStore() => CreateStore(requireTenant: true);

	private IErasureStore CreateStore(bool requireTenant)
	{
		var options = new PostgresErasureStoreOptions
		{
			ConnectionString = _fixture.ConnectionString,
			SchemaName = "compliance",

			// Lower-case deliberately: Postgres folds unquoted identifiers, and matching that convention
			// here is part of what distinguishes this fixture from its SqlServer sibling.
			RequestsTableName = $"erasure_requests_{_suffix}",
			CertificatesTableName = $"erasure_certificates_{_suffix}",

			// SUFFIXED TOO, which the fixture previously did not do. The ledger is keyed on the GENERATION
			// alone and is deliberately not scoped by request, so a fixed generation literal in one arm is
			// visible to every other arm sharing the container -- one arm's record then answers another arm's
			// predicate and the arm cannot fail. Per-arm tables remove the shared surface entirely.
			DestroyedKeysTableName = $"erasure_destroyed_keys_{_suffix}",
			DestructionIntentsTableName = $"erasure_destruction_intents_{_suffix}",
			CommandTimeoutSeconds = 30,

			// The store provisions its own tables. See the class remarks.
			AutoCreateSchema = true
		};

		// Fully qualified: this file's namespace makes a bare `Options` bind to Excalibur.Dispatch.Options.
		return new PostgresErasureStore(
			Microsoft.Extensions.Options.Options.Create(options),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<PostgresErasureStore>(),
			TenantContextHolder.AmbientContext,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(
				new Excalibur.Dispatch.TenantContextOptions { RequireTenant = requireTenant }));
	}

	#region Save

	[Fact]
	public Task SaveRequestAsync_ShouldPersistRequest_Test() => SaveRequestAsync_ShouldPersistRequest();

	[Fact]
	public Task SaveRequestAsync_DuplicateId_ShouldThrowDuplicateErasureRequestException_Test() =>
		SaveRequestAsync_DuplicateId_ShouldThrowDuplicateErasureRequestException();

	[Fact]
	public Task SaveRequestAsync_NonDuplicateFailure_ShouldNotTranslateToDuplicate_Test() =>
		SaveRequestAsync_NonDuplicateFailure_ShouldNotTranslateToDuplicate();

	[Fact]
	public Task SaveRequestAsync_ShouldHashDataSubjectId_Test() => SaveRequestAsync_ShouldHashDataSubjectId();

	#endregion Save

	#region Status

	[Fact]
	public Task GetStatusAsync_NonExistent_ShouldReturnNull_Test() => GetStatusAsync_NonExistent_ShouldReturnNull();

	/// <summary>
	/// Wraps the kit's tenant-partition round-trip arm. Real Postgres is the point here: the partition is
	/// a column round-trip, so an in-memory pass says nothing about whether the provider persists it.
	/// </summary>
	[Fact]
	public Task SaveRequestAsync_ShouldRoundTripTheTenantPartitionUnchanged_Test() =>
		SaveRequestAsync_ShouldRoundTripTheTenantPartitionUnchanged();

	/// <summary>
	/// Wraps the kit's arm binding that a store refuses a request naming an unresolved tenant.
	/// </summary>
	[Fact]
	public Task SaveRequestAsync_ShouldRefuseARequestNamingATenantTheDeploymentDidNotResolve_Test() =>
		SaveRequestAsync_ShouldRefuseARequestNamingATenantTheDeploymentDidNotResolve();

	/// <summary>
	/// Wraps the kit's arm rejecting a constant partition, against real Postgres where the partition is a
	/// persisted column.
	/// </summary>
	[Fact]
	public Task SaveRequestAsync_UnderRequiredTenancy_ShouldVaryTheTenantPartitionByOwner_Test() =>
		SaveRequestAsync_UnderRequiredTenancy_ShouldVaryTheTenantPartitionByOwner();

	[Fact]
	public Task UpdateStatusAsync_ShouldUpdateStatus_Test() => UpdateStatusAsync_ShouldUpdateStatus();

	[Fact]
	public Task ClaimForExecutionAsync_ShouldSetExecutedAt_Test() =>
		ClaimForExecutionAsync_ShouldSetExecutedAt();

	[Fact]
	public Task UpdateStatusAsync_NonExistent_ShouldReportNotFound_Test() =>
		UpdateStatusAsync_NonExistent_ShouldReportNotFound();

	[Fact]
	public Task RecordCompletionAsync_PresentingASupersededClaim_ShouldBeRefused_Test() =>
		RecordCompletionAsync_PresentingASupersededClaim_ShouldBeRefused();

	[Fact]
	public Task RecordCompletionAsync_FromALapsedButUnsupersededHolder_ShouldSucceed_Test() =>
		RecordCompletionAsync_FromALapsedButUnsupersededHolder_ShouldSucceed();

	[Fact]
	public Task UpdateStatusAsync_ALegalHoldUnderALiveClaim_ShouldBeAdmitted_Test() =>
		UpdateStatusAsync_ALegalHoldUnderALiveClaim_ShouldBeAdmitted();

	[Fact]
	public Task ClaimForExecutionAsync_SecondClaimOfTheSameRequest_ShouldBeRefused_Test() =>
		ClaimForExecutionAsync_SecondClaimOfTheSameRequest_ShouldBeRefused();

	[Fact]
	public Task ClaimForExecutionAsync_InsideTheGracePeriod_ShouldBeRefusedAsNotDue_Test() =>
		ClaimForExecutionAsync_InsideTheGracePeriod_ShouldBeRefusedAsNotDue();

	[Fact]
	public Task UpdateStatusAsync_TerminalTransitionAfterClaim_ShouldSucceed_Test() =>
		UpdateStatusAsync_TerminalTransitionAfterClaim_ShouldSucceed();

	[Fact]
	public Task UpdateStatusAsync_ResetToScheduledOfAClaimedRequest_ShouldBeRefused_Test() =>
		UpdateStatusAsync_ResetToScheduledOfAClaimedRequest_ShouldBeRefused();

	[Fact]
	public Task UpdateStatusAsync_ResetToScheduledOfAFailedRequest_ShouldSucceed_Test() =>
		UpdateStatusAsync_ResetToScheduledOfAFailedRequest_ShouldSucceed();

	[Fact]
	public Task UpdateStatusAsync_LegalHoldOverATerminalRequest_ShouldBeRefused_Test() =>
		UpdateStatusAsync_LegalHoldOverATerminalRequest_ShouldBeRefused();

	[Fact]
	public Task UpdateStatusAsync_LegalHoldOverAClaimedRequest_ShouldLand_Test() =>
		UpdateStatusAsync_LegalHoldOverAClaimedRequest_ShouldLand();

	[Fact]
	public Task UpdateStatusAsync_ReOfferingACertifiedRequest_ShouldBeRefused_Test() =>
		UpdateStatusAsync_ReOfferingACertifiedRequest_ShouldBeRefused();

	[Fact]
	public Task UpdateStatusAsync_ReOfferingARequestFinishedExceptConcurrentWrites_ShouldBeRefused_Test() =>
		UpdateStatusAsync_ReOfferingARequestFinishedExceptConcurrentWrites_ShouldBeRefused();

	[Fact]
	public Task UpdateStatusAsync_EveryReachableTransition_ShouldAgreeWithTheAuthority_Test() =>
		UpdateStatusAsync_EveryReachableTransition_ShouldAgreeWithTheAuthority();

	[Fact]
	public Task UpdateStatusAsync_ReOfferingAPartiallyCompletedRequest_ShouldSucceed_Test() =>
		UpdateStatusAsync_ReOfferingAPartiallyCompletedRequest_ShouldSucceed();

	[Fact]
	public Task UpdateStatusAsync_ResetToAwaitingKeyDestructionOfACancelledRequest_ShouldBeRefused_Test() =>
		UpdateStatusAsync_ResetToAwaitingKeyDestructionOfACancelledRequest_ShouldBeRefused();

	[Fact]
	public Task UpdateStatusAsync_AwaitingKeyDestructionFromTheClaimedWindow_ShouldSucceed_Test() =>
		UpdateStatusAsync_AwaitingKeyDestructionFromTheClaimedWindow_ShouldSucceed();

	[Fact]
	public Task AwaitingKeyDestruction_ShouldBeListable_NotRescheduled_AndNotCancellable_Test() =>
		AwaitingKeyDestruction_ShouldBeListable_NotRescheduled_AndNotCancellable();

	[Fact]
	public Task BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped_Test() =>
		BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped();

	#endregion Status

	#region Completion

	[Fact]
	public Task RecordCompletionAsync_ShouldMarkCompleted_Test() => RecordCompletionAsync_ShouldMarkCompleted();

	[Fact]
	public Task RecordCompletionAsync_NonExistent_ShouldThrowKeyNotFoundException_Test() =>
		RecordCompletionAsync_NonExistent_ShouldThrowKeyNotFoundException();

	[Fact]
	public Task RecordKeyDestroyedAsync_ShouldAppendIdempotentlyAndSurvive_Test() =>
		RecordKeyDestroyedAsync_ShouldAppendIdempotentlyAndSurvive();

	[Fact]
	public Task RecordKeyDestroyedAsync_NonExistentRequest_ShouldThrowKeyNotFoundException_Test() =>
		RecordKeyDestroyedAsync_NonExistentRequest_ShouldThrowKeyNotFoundException();

	[Fact]
	public Task RecordKeyDestroyedAsync_ShouldTreatHandlesDifferingOnlyInCaseAsDistinct_Test() =>
		RecordKeyDestroyedAsync_ShouldTreatHandlesDifferingOnlyInCaseAsDistinct();

	[Fact]
	public Task RecordKeyDestroyedAsync_TwoGenerationsAtOneHandle_ShouldRecordBoth_Test() =>
		RecordKeyDestroyedAsync_TwoGenerationsAtOneHandle_ShouldRecordBoth();
	[Fact]
	public Task IsGenerationDestroyedAsync_ShouldNotReportOneHandlesDestructionForAnother_Test() =>
		IsGenerationDestroyedAsync_ShouldNotReportOneHandlesDestructionForAnother();


	[Fact]
	public Task StageKeyDestructionAsync_ShouldNotReportTheGenerationAsDestroyed_Test() =>
		StageKeyDestructionAsync_ShouldNotReportTheGenerationAsDestroyed();

	[Fact]
	public Task RecordKeyDestroyedAsync_ShouldClearOnlyTheRecordedIntent_Test() =>
		RecordKeyDestroyedAsync_ShouldClearOnlyTheRecordedIntent();

	[Fact]
	public Task KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused_Test() =>
		KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused();

	[Fact]
	public Task GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant_Test() =>
		GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant();

	[Fact]
	public Task KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException_Test() =>
		KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException();

	[Fact]
	public Task HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce_Test() =>
		HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce();

	protected override bool PresentsHoldOrderedStaging => true;

	[Fact]
	public Task StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing_Test() =>
		StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing();

	[Fact]
	public Task RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost_Test() =>
		RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost();

	[Fact]
	public Task RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim_Test() =>
		RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim();

	[Fact]
	public Task GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject_Test() =>
		GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject();

	#endregion Completion

	#region Cancellation

	[Fact]
	public Task RecordCancellationAsync_Scheduled_ShouldCancel_Test() =>
		RecordCancellationAsync_Scheduled_ShouldCancel();

	[Fact]
	public Task RecordCancellationAsync_Pending_ShouldCancel_Test() =>
		RecordCancellationAsync_Pending_ShouldCancel();

	[Fact]
	public Task RecordCancellationAsync_InProgress_ShouldReturnFalse_Test() =>
		RecordCancellationAsync_InProgress_ShouldReturnFalse();

	[Fact]
	public Task RecordCancellationAsync_NonExistent_ShouldReturnFalse_Test() =>
		RecordCancellationAsync_NonExistent_ShouldReturnFalse();

	#endregion Cancellation

	#region Scheduling — the predicates a background eraser depends on

	[Fact]
	public Task GetScheduledRequestsAsync_ShouldReturnDueRequests_Test() =>
		GetScheduledRequestsAsync_ShouldReturnDueRequests();

	[Fact]
	public Task GetScheduledRequestsAsync_ShouldOrderByScheduledTime_Test() =>
		GetScheduledRequestsAsync_ShouldOrderByScheduledTime();

	#endregion Scheduling

	#region Query

	[Fact]
	public Task ListRequestsAsync_WithStatusFilter_ShouldFilterByStatus_Test() =>
		ListRequestsAsync_WithStatusFilter_ShouldFilterByStatus();

	/// <inheritdoc />
	/// <remarks>
	/// The store under test resolves its owner from the ambient tenant context this suite supplies, so a
	/// scope over that context is all the cross-owner arms need -- no second store and no second host.
	/// Outside any scope the ambient context resolves the untenanted partition, which is the term every
	/// other arm here already ran under, so supplying this changes nothing for them.
	/// </remarks>
	protected override IDisposable? BeginOwnerScope(string tenantId) =>
		TenantContextHolder.BeginScope(tenantId);

	[Fact]
	public Task ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest_Test() =>
		ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest();

	[Fact]
	public Task ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding_Test() =>
		ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding();

	[Fact]
	public Task ListRequestsAsync_WithTenantFilter_ShouldFilterByTenant_Test() =>
		ListRequestsAsync_WithTenantFilter_ShouldFilterByTenant();

	[Fact]
	public Task ListRequestsAsync_WithDateRange_ShouldFilterByDates_Test() =>
		ListRequestsAsync_WithDateRange_ShouldFilterByDates();

	[Fact]
	public Task ListRequestsAsync_WhenTheFilteredSetExceedsOnePage_ShouldPageOverTheFilteredSet_Test() =>
		ListRequestsAsync_WhenTheFilteredSetExceedsOnePage_ShouldPageOverTheFilteredSet();

	[Fact]
	public Task RecordCompletionAsync_AfterAMidRunLegalHold_ShouldReportTheRequestLeftTheRun_Test() =>
		RecordCompletionAsync_AfterAMidRunLegalHold_ShouldReportTheRequestLeftTheRun();

	#endregion Query

	#region Certificates — the erasure evidence a consumer shows an auditor

	[Fact]
	public Task SaveCertificateAsync_ShouldPersistCertificate_Test() =>
		SaveCertificateAsync_ShouldPersistCertificate();

	[Fact]
	public Task GetCertificateAsync_WhenRequestHasTwoCertificates_ShouldReturnTheNewest_Test() =>
		GetCertificateAsync_WhenRequestHasTwoCertificates_ShouldReturnTheNewest();

	[Fact]
	public Task SaveCertificateAsync_ShouldRoundTripACertificateThatStillVerifies_Test() =>
		SaveCertificateAsync_ShouldRoundTripACertificateThatStillVerifies();

	[Fact]
	public Task SaveCertificateAsync_ShouldNotVerifyACertificateWhoseClaimsWereAltered_Test() =>
		SaveCertificateAsync_ShouldNotVerifyACertificateWhoseClaimsWereAltered();

	[Fact]
	public Task SaveCertificateAsync_DuplicateId_ShouldThrowDuplicateErasureCertificateException_Test() =>
		SaveCertificateAsync_DuplicateId_ShouldThrowDuplicateErasureCertificateException();

	[Fact]
	public Task GetCertificateAsync_ByRequestId_ShouldReturnCertificate_Test() =>
		GetCertificateAsync_ByRequestId_ShouldReturnCertificate();

	[Fact]
	public Task GetCertificateByIdAsync_ShouldReturnCertificate_Test() =>
		GetCertificateByIdAsync_ShouldReturnCertificate();

	[Fact]
	public Task CleanupExpiredCertificatesAsync_ShouldRemoveExpired_Test() =>
		CleanupExpiredCertificatesAsync_ShouldRemoveExpired();

	[Fact]
	public Task CleanupExpiredCertificatesAsync_ShouldKeepValid_Test() =>
		CleanupExpiredCertificatesAsync_ShouldKeepValid();

	#endregion Certificates

	#region Mint Ledger Tests

	[Fact]
	public Task MintLedger_ShouldEnumerateEveryHandleRecordedForTheSubject_Test() =>
		MintLedger_ShouldEnumerateEveryHandleRecordedForTheSubject();

	[Fact]
	public Task MintLedger_ShouldNotEnumerateAnotherOwnersHandle_Test() =>
		MintLedger_ShouldNotEnumerateAnotherOwnersHandle();

	[Fact]
	public Task MintLedger_ShouldMatchTheOwnerOrdinally_Test() =>
		MintLedger_ShouldMatchTheOwnerOrdinally();

	[Fact]
	public Task MintLedger_RecordingTheSameHandleTwice_ShouldBeANoOp_Test() =>
		MintLedger_RecordingTheSameHandleTwice_ShouldBeANoOp();

	[Fact]
	public Task MintLedger_RerecordingAHandleUnderAnotherOwner_ShouldBeRefused_Test() =>
		MintLedger_RerecordingAHandleUnderAnotherOwner_ShouldBeRefused();

	[Fact]
	public Task MintLedger_UnknownSubject_ShouldEnumerateEmpty_Test() =>
		MintLedger_UnknownSubject_ShouldEnumerateEmpty();

	[Fact]
	public Task MintLedger_AnUnconfirmedHandle_ShouldBeReportedAsPending_Test() =>
		MintLedger_AnUnconfirmedHandle_ShouldBeReportedAsPending();

	[Fact]
	public Task MintLedger_ConfirmingAMint_ShouldBeIdempotentAndRefuseAnAbsentRow_Test() =>
		MintLedger_ConfirmingAMint_ShouldBeIdempotentAndRefuseAnAbsentRow();

	/// <inheritdoc />
	protected override bool PresentsSubjectSeal => true;

	[Fact]
	public Task SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken_Test() =>
		SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken();

	[Fact]
	public Task SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything_Test() =>
		SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything();

	[Fact]
	public Task SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing_Test() =>
		SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing();

	[Fact]
	public Task SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal_Test() =>
		SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal();

	[Fact]
	public Task SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem_Test() =>
		SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem();

	[Fact]
	public Task SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded_Test() =>
		SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded();

	[Fact]
	public Task SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal_Test() =>
		SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal();

	#endregion Mint Ledger Tests
}
