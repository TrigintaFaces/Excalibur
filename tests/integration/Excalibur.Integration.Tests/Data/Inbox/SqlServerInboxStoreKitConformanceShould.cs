// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Inbox.SqlServer;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Binds <see cref="SqlServerInboxStore"/> to the SHIPPED <see cref="InboxStoreConformanceTestKit"/>
/// against a live SQL Server container.
/// </summary>
/// <remarks>
/// This suite derives the kit a consumer can obtain from the published Excalibur.Testing.Conformance
/// package, rather than the private in-repo base. The kit carries tenant-isolation arms that vary the
/// AMBIENT tenant around one store; those arms have never run against this backend.
/// </remarks>
[Collection(SqlServerInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
public sealed class SqlServerInboxStoreKitConformanceShould : InboxStoreConformanceTestKit, IAsyncLifetime
{
	private readonly SqlServerInboxStoreContainerFixture _fixture;
	private IInboxStore? _store;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerInboxStoreKitConformanceShould"/> class.
	/// </summary>
	/// <param name="fixture">The SQL Server container fixture, shared by the collection.</param>
	public SqlServerInboxStoreKitConformanceShould(SqlServerInboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Not implementable synchronously: the store cannot be built before the container and its schema are
	/// awaited. <see cref="CreateStoreAsync"/> is the override this suite uses.
	/// </remarks>
	protected override IInboxStore CreateStore() =>
		throw new NotSupportedException(
			$"{nameof(SqlServerInboxStoreKitConformanceShould)} overrides {nameof(CreateStoreAsync)}; "
			+ "the store requires an awaited container and schema and cannot be built synchronously.");

	/// <inheritdoc/>
	protected override async Task<IInboxStore> CreateStoreAsync()
	{
		if (_store is not null)
		{
			return _store;
		}

		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - real-infra conformance is never skipped. "
			+ _fixture.InitializationError);

		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

		var options = Options.Create(new SqlServerInboxOptions
		{
			ConnectionString = _fixture.ConnectionString,
			SchemaName = _fixture.SchemaName,
			TableName = _fixture.TableName
		});

		// RequireTenant = true is REQUIRED and is read from the options, not inferred from the presence of
		// a context: SqlServerInboxStore.cs:136 computes the mode as
		// `tenantContextOptions?.Value.RequireTenant ?? false`. The fixture's DDL
		// (SqlServerInboxStoreContainerFixture.cs:97-99) declares TenantId NOT NULL inside
		// PRIMARY KEY CLUSTERED (MessageId, HandlerType, TenantId), so a single-tenant store is refused by
		// the schema contract at SqlServerInboxStore.cs:200.
		var tenancy = Options.Create(new TenantContextOptions { RequireTenant = true });

		// The AMBIENT context: the kit's isolation arms use ONE store and vary the ambient tenant around
		// it. A fixed context would address one partition for every arm and pass isolation vacuously.
		_store = new SqlServerInboxStore(
			options,
			NullLogger<SqlServerInboxStore>.Instance,
			new ConformanceAmbientTenantContext(),
			tenancy);

		return _store;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Data-only (TRUNCATE), never disposal. The kit runs this before each arm, so a cleanup that disposed
	/// the store would hand every arm a dead handle.
	/// </remarks>
	protected override Task CleanupAsync() => _fixture.CleanupTableAsync();

	// Pin both the stored JSON and public readback on a real table: keys verbatim, default escaping, an
	// explicit null. Mutant: write with a relaxed encoder, or through a naming policy that touches
	// dictionary keys -> RED.
	[Fact]
	public async Task StoreEntryMetadataAsTheSameJsonItAlwaysWas()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		await CleanupAsync().ConfigureAwait(false);
		var messageId = Guid.NewGuid().ToString();

		_ = await store.CreateEntryAsync(
			messageId, "MetadataHandler", "MetadataMessage", [1],
			new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["Source"] = "a<b", ["attempt"] = 3, ["ratio"] = 1.5d, ["final"] = true, ["none"] = null!,
			},
			TestContext.Current.CancellationToken).ConfigureAwait(false);

		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
		await using var command = connection.CreateCommand();
		command.CommandText = "SELECT Metadata FROM dbo.inbox_messages WHERE MessageId = @MessageId";
		_ = command.Parameters.AddWithValue("@MessageId", messageId);

		var stored = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);

		stored.ShouldBe("{\"Source\":\"a\\u003Cb\",\"attempt\":3,\"ratio\":1.5,\"final\":true,\"none\":null}");

		var read = (await store.GetEntryAsync(messageId, "MetadataHandler", TestContext.Current.CancellationToken)
			.ConfigureAwait(false)).ShouldNotBeNull();
		read.Metadata.Count.ShouldBe(5);
		read.Metadata["Source"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("a<b");
		read.Metadata["attempt"].ShouldBeOfType<JsonElement>().GetInt32().ShouldBe(3);
		read.Metadata["ratio"].ShouldBeOfType<JsonElement>().GetDouble().ShouldBe(1.5d);
		read.Metadata["final"].ShouldBeOfType<JsonElement>().GetBoolean().ShouldBeTrue();
		read.Metadata["none"].ShouldBeNull();
	}

	/// <inheritdoc/>
	public ValueTask InitializeAsync() => ValueTask.CompletedTask;

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_store is IAsyncDisposable asyncDisposable)
		{
			await asyncDisposable.DisposeAsync().ConfigureAwait(false);
		}
		else if (_store is IDisposable disposable)
		{
			disposable.Dispose();
		}

		_store = null;
	}

	#region Create arms

	[Fact]
	public Task CreateEntryAsync_NewEntry_ShouldSucceed_Test() =>
		CreateEntryAsync_NewEntry_ShouldSucceed();

	[Fact]
	public Task CreateEntryAsync_DuplicateEntry_ShouldThrow_Test() =>
		CreateEntryAsync_DuplicateEntry_ShouldThrow();

	[Fact]
	public Task CreateEntryAsync_WithAllMetadata_ShouldPreserve_Test() =>
		CreateEntryAsync_WithAllMetadata_ShouldPreserve();

	#endregion Create arms

	#region Process arms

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

	#endregion Process arms

	#region Fail arms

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
	public Task CoreMarkFailed_ForAnExistingEntry_MustReportApplied_Test() =>
		CoreMarkFailed_ForAnExistingEntry_MustReportApplied();

	[Fact]
	public Task CoreMarkFailed_ForAnAbsentEntry_MustReportEntryNotFoundAndNotThrow_Test() =>
		CoreMarkFailed_ForAnAbsentEntry_MustReportEntryNotFoundAndNotThrow();

	[Fact]
	public Task CoreMarkFailed_ForAProcessedEntry_MustReportAlreadyProcessedAndLeaveItUnchanged_Test() =>
		CoreMarkFailed_ForAProcessedEntry_MustReportAlreadyProcessedAndLeaveItUnchanged();

	[Fact]
	public Task BackoffMarkFailed_ForAnExistingEntry_MustReportApplied_Test() =>
		BackoffMarkFailed_ForAnExistingEntry_MustReportApplied();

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


	#endregion Fail arms

	#region Query arms

	[Fact]
	public Task GetEntryAsync_Existing_ShouldReturnEntry_Test() =>
		GetEntryAsync_Existing_ShouldReturnEntry();

	[Fact]
	public Task GetEntryAsync_NonExistent_ShouldReturnNull_Test() =>
		GetEntryAsync_NonExistent_ShouldReturnNull();

	[Fact]
	public Task GetAllTenantsStatisticsAsync_ShouldReturnCorrectCounts_Test() =>
		GetAllTenantsStatisticsAsync_ShouldReturnCorrectCounts();

	#endregion Query arms

	#region Cleanup arms

	[Fact]
	public Task CleanupAllTenantsProcessedEntriesAsync_OldProcessed_ShouldRemove_Test() =>
		CleanupAllTenantsProcessedEntriesAsync_OldProcessed_ShouldRemove();

	[Fact]
	public Task CleanupAllTenantsProcessedEntriesAsync_ShouldPreserveRecent_Test() =>
		CleanupAllTenantsProcessedEntriesAsync_ShouldPreserveRecent();

	#endregion Cleanup arms

	#region Key-isolation arms

	[Fact]
	public Task Entries_ShouldIsolateByMessageIdAndHandlerType_Test() =>
		Entries_ShouldIsolateByMessageIdAndHandlerType();

	[Fact]
	public Task SameMessageId_DifferentHandlers_ShouldBeIndependent_Test() =>
		SameMessageId_DifferentHandlers_ShouldBeIndependent();

	#endregion Key-isolation arms

	#region Edge cases

	[Fact]
	public Task GetAllTenantsEntriesAsync_ShouldReturnAllEntries_Test() =>
		GetAllTenantsEntriesAsync_ShouldReturnAllEntries();

	#endregion Edge cases

	#region Tenant-isolation arms

	[Fact]
	public Task TryMarkAsProcessed_SameMessageIdInAnotherTenant_MustNotBeSwallowedAsADuplicate_Test() =>
		TryMarkAsProcessed_SameMessageIdInAnotherTenant_MustNotBeSwallowedAsADuplicate();

	[Fact]
	public Task IsProcessed_MustNotReportAnotherTenantsMessageAsProcessed_Test() =>
		IsProcessed_MustNotReportAnotherTenantsMessageAsProcessed();

	[Fact]
	public Task CreateEntry_SameMessageIdInAnotherTenant_MustNotCollide_Test() =>
		CreateEntry_SameMessageIdInAnotherTenant_MustNotCollide();

	#endregion Tenant-isolation arms

	#region Concurrency arm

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

	#endregion Concurrency arm

	#region Suite wiring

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
	public Task FailedEntryHoldingALiveTerm_MustNotBeAdmittedByTheLeasePath_Test() =>
		FailedEntryHoldingALiveTerm_MustNotBeAdmittedByTheLeasePath();

	[Fact]
	public Task LapsedHolderCompletion_MustBeRecorded_AndASuccessorsFailureMustNotClearIt_Test() =>
		LapsedHolderCompletion_MustBeRecorded_AndASuccessorsFailureMustNotClearIt();

	[Fact]
	public Task FailedEntry_MustNotBeReadmittedByTheClaimPath_Test() =>
		FailedEntry_MustNotBeReadmittedByTheClaimPath();

	/// <summary>
	/// Fails if this suite stops exposing an arm the shipped kit declares.
	/// </summary>
	/// <remarks>
	/// An arm nobody wires never executes, and an arm that never executes cannot fail -- in the results it
	/// is indistinguishable from one that passed. Wiring is therefore checked rather than asserted: an arm
	/// added to the shipped kit turns this red here instead of going silently unrun.
	/// </remarks>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() =>
		ConformanceSuite_ShouldWireEveryArm();

	#endregion Suite wiring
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
