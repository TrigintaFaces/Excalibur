// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch.Integration.Tests.Compliance;
using Excalibur.Compliance.SqlServer.Erasure;
using Excalibur.Testing.Conformance;


namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// Runs the shared erasure conformance kit against the REAL SqlServer store.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHY THIS EXISTS.</b> Before this class, no SQL erasure store on either engine derived from
/// <see cref="ErasureStoreConformanceTestKit"/> — all 24 arms ran against the in-memory store alone. The
/// store had unit tests and one tenant-isolation integration test, so the gap was not visible as an
/// absence of files; it was visible only as an absence of <i>derivations</i>, which is why a file count
/// did not surface it. Erasure is the right-to-be-forgotten path: a defect in its status transitions or
/// its certificate retention is the difference between honouring an erasure request and silently
/// dropping it, and nothing held this store to the shared contract.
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
/// arm becomes a visible omission in this file rather than an absence nobody can see. That is the
/// property which makes a published conformance count checkable rather than trusted.
/// </para>
/// <para>
/// <b>No hand-written DDL, deliberately.</b> The store self-initialises its schema
/// (<c>AutoCreateSchema</c>), so this fixture asks the production code to create its tables rather than
/// declaring a copy of them. A fixture that restates the schema can drift from the shipped one in either
/// direction: stale, and the suite fails loudly on a column it no longer has; <i>ahead</i>, and the suite
/// passes green against a schema no consumer will ever provision — concealing the very defect it was
/// written to catch.
/// </para>
/// <para>
/// <b>Per-instance tables, for determinism.</b> xUnit constructs one instance per test, so the suffix
/// below isolates every arm into its own pair of tables on the shared container. The arms key their
/// assertions on their own identifiers rather than on row counts, so they would mostly tolerate shared
/// state — but <c>GetScheduledRequestsAsync</c> reads a bounded page, and residue accumulated by earlier
/// arms could eventually push a due request past that bound. That failure would be order-dependent and
/// intermittent, which is the class of flake that gets a genuine red dismissed as noise.
/// </para>
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class SqlServerErasureStoreConformanceTests : ErasureStoreConformanceTestKit
{

	/// <summary>
	/// Exposes the kit's own wiring check to the runner. The check is an arm like any other, so a
	/// suite that omits THIS member disables it silently -- the one gap it cannot report itself.
	/// </summary>
	/// <returns>A completed task when every arm in the kit is wired.</returns>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() =>
		ConformanceSuite_ShouldWireEveryArm();

	private readonly SqlServerFixture _fixture;

	/// <summary>
	/// Isolates this instance's tables. One xUnit instance per test, so this is per-arm isolation.
	/// </summary>
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public SqlServerErasureStoreConformanceTests(SqlServerFixture fixture) => _fixture = fixture;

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
		var options = new SqlServerErasureStoreOptions
		{
			ConnectionString = _fixture.ConnectionString,
			SchemaName = "compliance",
			RequestsTableName = $"ErasureRequests_{_suffix}",
			CertificatesTableName = $"ErasureCertificates_{_suffix}",

			// SUFFIXED TOO, which the fixture previously did not do. The ledger is keyed on the GENERATION
			// alone and is deliberately not scoped by request, so a fixed generation literal in one arm is
			// visible to every other arm sharing the container -- one arm's record then answers another arm's
			// predicate and the arm cannot fail. Per-arm tables remove the shared surface entirely.
			DestroyedKeysTableName = $"ErasureDestroyedKeys_{_suffix}",
			DestructionIntentsTableName = $"ErasureDestructionIntents_{_suffix}",
			CommandTimeoutSeconds = 30,

			// The store provisions its own tables. See the class remarks: a fixture-declared copy of the
			// schema is the drift hazard this avoids.
			AutoCreateSchema = true
		};

		// Fully qualified: this file's namespace makes a bare `Options` bind to Excalibur.Dispatch.Options.
		return new SqlServerErasureStore(
			Microsoft.Extensions.Options.Options.Create(options),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<SqlServerErasureStore>(),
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
	/// Wraps the kit's tenant-partition round-trip arm. Real SQL Server is the point here: the partition is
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
	/// Wraps the kit's arm rejecting a constant partition, against real SQL Server where the partition is
	/// a persisted column.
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
