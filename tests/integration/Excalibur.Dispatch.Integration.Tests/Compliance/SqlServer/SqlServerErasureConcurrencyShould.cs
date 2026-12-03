// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Compliance.SqlServer.Erasure;
using Excalibur.Dispatch.Integration.Tests.Compliance;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// Runs the erasure interleaving controls against the REAL SQL Server erasure store and legal-hold store.
/// </summary>
/// <remarks>
/// Both stores address one database, which is the configuration in which a hold placement and a key's
/// destruction decision can be ordered against each other. Tables are suffixed per test instance, so a hold
/// left by one arm cannot block another arm's erasure.
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Category", TestCategories.Integration)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
public sealed class SqlServerErasureConcurrencyShould : IntegrationTestBase
{
	private readonly SqlServerFixture _fixture;
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public SqlServerErasureConcurrencyShould(SqlServerFixture fixture) => _fixture = fixture;

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task NotCompleteAConfirmationOverAKeyWrittenWhileItWaited(bool providerCanSay) =>
		SealControls().AConfirmationDoesNotCompleteOverAKeyWrittenWhileItWaited(providerCanSay, TestCancellationToken);

	[Fact]
	public Task NotHandAWriterTheKeyAnErasureDestroyedBeforeItValidated() =>
		SealControls().AWriterOvertakenByAnErasureIsHandedNoKey(existingHandle: false, TestCancellationToken);

	[Fact]
	public Task NotHandAWriterAnExistingKeyAnErasureDestroyedBeforeItValidated() =>
		SealControls().AWriterOvertakenByAnErasureIsHandedNoKey(existingHandle: true, TestCancellationToken);

	[Fact]
	public Task RefuseAWriterThatValidatesDuringTheFirstDestructionPass() =>
		SealControls().AWriterValidatingDuringTheFirstDestructionPassIsRefused(TestCancellationToken);

	[Fact]
	public Task DestroyAKeyProvisionedBetweenThePassesBeforeItCompletes() =>
		SealControls().AKeyProvisionedBetweenThePassesIsDestroyedBeforeTheCompletion(TestCancellationToken);

	[Fact]
	public Task RefuseAWriterDuringTheFinalPhaseAndAdmitItsRetry() =>
		SealControls().AWriterRefusedDuringTheFinalPhaseSucceedsOnRetry(TestCancellationToken);

	[Fact]
	public Task LeaveAWriterAloneWhenNoErasureIsRunning() =>
		SealControls().AWriterWithNoErasureRunningProvisionsAndReusesItsKey(TestCancellationToken);

	[Fact]
	public Task CompleteASubjectWhoseWriterStoppedMidProvision() =>
		SealControls().ASubjectWhoseWriterStoppedMidProvisionStillCompletes(TestCancellationToken);

	[Fact]
	public Task ReplaceAStoppedSealHolderWhichThenCanDoNothing() =>
		SealControls().AStoppedSealHolderIsReplacedAndCanDoNothingWhenItResumes(TestCancellationToken);

	[Fact]
	public Task NotLetASupersededEraserDestroyAKeyItEnumerated() =>
		SealControls().ASupersededEraserDoesNotDestroyTheKeyItEnumerated(keyExistsWhenRead: true, TestCancellationToken);

	[Fact]
	public Task NotLetASupersededEraserDestroyAKeyCreatedAfterItLooked() =>
		SealControls().ASupersededEraserDoesNotDestroyTheKeyItEnumerated(keyExistsWhenRead: false, TestCancellationToken);

	[Theory]
	[InlineData(nameof(ErasureSubjectSealControls.Exit.AHoldArrivesDuringTheDestruction))]
	[InlineData(nameof(ErasureSubjectSealControls.Exit.AKeyCannotBeDestroyed))]
	[InlineData(nameof(ErasureSubjectSealControls.Exit.TheProviderOnlySchedulesTheDestruction))]
	[InlineData(nameof(ErasureSubjectSealControls.Exit.TheHostCancelsBetweenKeys))]
	[InlineData(nameof(ErasureSubjectSealControls.Exit.AnotherInstanceTakesTheRequestOver))]
	public Task LeaveTheSubjectUnsealedWhenAPassEndsEarly(string exit) =>
		SealControls().TheSubjectIsUnsealedAfter(Enum.Parse<ErasureSubjectSealControls.Exit>(exit), TestCancellationToken);

	private ErasureSubjectSealControls SealControls() => new(Controls());

	[Fact]
	public Task NotCertifyOverAHoldCommittedBeforeTheFinalDestruction() =>
		Controls().AHoldCommittedBeforeTheFinalDestructionIsNotCertifiedOver(TestCancellationToken);

	[Fact]
	public Task CompleteAndCertifyAnErasureWithNoHold() =>
		Controls().AnErasureWithNoHoldCompletesAndCertifies(TestCancellationToken);

	[Fact]
	public Task BlockAKeyWhoseHoldCommittedBeforeItsDecision() =>
		Controls().AHoldThatCommitsBeforeTheKeyDecisionBlocksThatKey(TestCancellationToken);

	[Fact]
	public Task DestroyNothingOnceItsClaimWasTakenOver() =>
		Controls().AnEraserWhoseClaimWasTakenOverDestroysNothing(TestCancellationToken);

	[Fact]
	public Task LetOneBackendCallThroughAfterALostClaimAndNoMore() =>
		Controls().AClaimLostAfterAKeyWasStagedLetsOneBackendCallThroughAndNoMore(TestCancellationToken);

	[Fact]
	public Task StillDestroyAndRecordEveryKeyWhenNobodySupersededIt() =>
		Controls().AnEraserNobodySupersededStillDestroysAndRecordsEveryKey(TestCancellationToken);

	[Fact]
	public Task CompleteAReprovisionedHandleWhenTheProviderAnswersPerGeneration() =>
		Controls().AReprovisionedHandleCompletesWhenTheProviderAnswersPerGeneration(TestCancellationToken);

	[Fact]
	public Task NotConfirmAReprovisionedHandleWhileItsStagedGenerationIsRecoverable() =>
		Controls().AReprovisionedHandleIsNotConfirmedWhileTheStagedGenerationIsRecoverable(TestCancellationToken);

	[Fact]
	public Task EndAReprovisionedHandleNamedWhenTheProviderCannotAnswerPerGeneration() =>
		Controls().AReprovisionedHandleEndsNamedWhenTheProviderCannotAnswerPerGeneration(TestCancellationToken);

	[Fact]
	public Task NotBlockTheKeyButStillNotCertifyWhenHoldsLiveInAnotherStore() =>
		Controls().WithHoldsInAnotherStoreTheKeyIsNotBlockedAndTheRunStillDoesNotCertify(TestCancellationToken);

	[Fact]
	public Task MakeAHoldPlacementWaitForAKeyDecisionAlreadyInFlight() =>
		Controls().AHoldPlacementWaitsForAKeyDecisionAlreadyInFlight(TestCancellationToken);

	[Fact]
	public Task WithholdTheCompletionForAHoldPlacedDuringTheDestructionWindow() =>
		Controls().AHoldPlacedDuringTheDestructionWindowWithholdsTheCompletionUntilReleased(TestCancellationToken);

	[Fact]
	public Task StillRecordADestructionAnsweredBeforeTheClaimWasLost() =>
		Controls().ADestructionAnsweredBeforeTheClaimWasLostIsStillRecorded(TestCancellationToken);

	[Fact]
	public Task RecordOnlyWhatASupersededEraserStagedBeforeItsDestruction() =>
		Controls().ASupersededEraserRecordsOnlyWhatItStagedBeforeItsDestruction(TestCancellationToken);

	[Fact]
	public Task GiveAStagedHandleAnOutcomeWhenItsDestructionCannotBeConfirmed() =>
		Controls().AStagedHandleWhoseDestructionCannotBeConfirmedIsGivenAnOutcome(TestCancellationToken);

	[Fact]
	public Task SayWhyHoldOrderingIsNotInForce() =>
		Controls().TheServiceSaysWhetherHoldOrderingIsInForceAndWhyNot(
			CreateHoldStoreOn(UnnamedDatabase), TestCancellationToken);

	[Fact]
	public Task CompleteAfterItsFirstEraserLostTheClaimPastTheDestruction() =>
		Controls().TheRequestCompletesAfterItsFirstEraserLostTheClaimPastTheDestruction(TestCancellationToken);

	[Fact]
	public Task EndARequestNamedWhenItsScheduledDestructionWasCancelledAtTheProvider() =>
		Controls().AScheduledDestructionCancelledAtTheProviderEndsTheRequestNamed(TestCancellationToken);

	[Fact]
	public Task MakeAHoldReactivationWaitForAKeyDecisionAlreadyInFlight() =>
		Controls().AHoldUpdateThatReactivatesWaitsForAKeyDecisionAlreadyInFlight(TestCancellationToken);

	[Fact]
	public Task SayWhenAHoldPlacementWaitedForAKeyDecision() =>
		Controls().AHoldPlacementThatWaitedForAKeyDecisionSaysSo(TestCancellationToken);

	/// <summary>
	/// SAFETY. A connection that names no database lands wherever the login's default is, so two stores given
	/// that same string need not be in one database. Neither may claim to order holds against key decisions.
	/// LIVENESS: with the database named, both do, and they name the same one.
	/// </summary>
	[Fact]
	public void PresentNoHoldOrderingUnlessTheConnectionNamesItsDatabase()
	{
		var unnamed = UnnamedDatabase;

		CreateStoreOn(unnamed).GetService(typeof(IHoldOrderedKeyDestructionStore)).ShouldBeNull(
			"an erasure store whose connection names no database cannot know which database it orders in.");
		CreateHoldStoreOn(unnamed).GetService(typeof(IErasureHoldOrdering)).ShouldBeNull(
			"a hold store whose connection names no database cannot know which database it orders in.");

		var erasure = (IErasureHoldOrdering)CreateStore().GetService(typeof(IHoldOrderedKeyDestructionStore)).ShouldNotBeNull();
		var holds = (IErasureHoldOrdering)CreateHoldStore().GetService(typeof(IErasureHoldOrdering)).ShouldNotBeNull();
		erasure.OrderingDomain.ShouldBe(holds.OrderingDomain);
	}

	[Fact]
	public Task CompleteAScheduledDestructionOnceTheBackendConfirmsIt() =>
		Controls().AScheduledDestructionCompletesOnceTheBackendConfirmsIt(TestCancellationToken);

	[Fact]
	public Task NotReachACleanCompletionOverAnUnstagedRecoverableHandle() =>
		Controls().AnUnstagedRecoverableHandleDoesNotReachACleanCompletion(TestCancellationToken);

	[Fact]
	public Task NotCompleteOverARecoverableHandleReportedNotFound() =>
		Controls().ARecoverableHandleReportedNotFoundDoesNotComplete(TestCancellationToken);

	[Fact]
	public Task LetALaterRequestSeeTheGenerationAnEarlierRequestStaged() =>
		Controls().ALaterRequestSeesTheGenerationAnEarlierRequestStaged(TestCancellationToken);

	[Fact]
	public Task NotBlockCompletionOnAHandleThatNeverHeldMaterial() =>
		Controls().AHandleThatNeverHeldMaterialDoesNotBlockCompletion(TestCancellationToken);

	private string UnnamedDatabase =>
		new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = string.Empty }.ConnectionString;

	private ErasureConcurrencyControls Controls()
	{
		var holdLog = new global::Tests.Shared.Helpers.CapturingLogger<SqlServerLegalHoldStore>();
		return new(
			CreateStore,
			CreateHoldStoreOn(_fixture.ConnectionString, holdLog),
			CountBlockedHoldPlacementsAsync,
			() => [.. holdLog.Entries.Select(static entry => entry.Message)]);
	}

	/// <summary>Asks the database's own lock view how many sessions are waiting on the ordering lock.</summary>
	private async Task<int> CountBlockedHoldPlacementsAsync()
	{
		await using var connection = new Microsoft.Data.SqlClient.SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);
		await using var command = connection.CreateCommand();
		command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()";
		return Convert.ToInt32(await command.ExecuteScalarAsync(TestCancellationToken), System.Globalization.CultureInfo.InvariantCulture);
	}

	private IErasureStore CreateStore() => CreateStoreOn(_fixture.ConnectionString);

	private IErasureStore CreateStoreOn(string connectionString) =>
		new SqlServerErasureStore(
			Microsoft.Extensions.Options.Options.Create(new SqlServerErasureStoreOptions
			{
				ConnectionString = connectionString,
				SchemaName = "compliance",
				RequestsTableName = $"ErasureRequests_{_suffix}",
				CertificatesTableName = $"ErasureCertificates_{_suffix}",
				DestroyedKeysTableName = $"ErasureDestroyedKeys_{_suffix}",
				DestructionIntentsTableName = $"ErasureDestructionIntents_{_suffix}",
				CommandTimeoutSeconds = 30,
				AutoCreateSchema = true,
			}),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<SqlServerErasureStore>(),
			UntenantedContext.Instance,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

	private ILegalHoldStore CreateHoldStore() => CreateHoldStoreOn(_fixture.ConnectionString);

	private ILegalHoldStore CreateHoldStoreOn(
		string connectionString, Microsoft.Extensions.Logging.ILogger<SqlServerLegalHoldStore>? logger = null) =>
		new SqlServerLegalHoldStore(
			Microsoft.Extensions.Options.Options.Create(new SqlServerLegalHoldStoreOptions
			{
				ConnectionString = connectionString,
				SchemaName = "compliance",
				TableName = $"LegalHolds_{_suffix}",
				CommandTimeoutSeconds = 30,
				AutoCreateSchema = true,
			}),
			logger ?? EnabledTestLogger.Create<SqlServerLegalHoldStore>(),
			UntenantedContext.Instance,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));
}
