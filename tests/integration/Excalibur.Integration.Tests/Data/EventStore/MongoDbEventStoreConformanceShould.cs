// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization.Metadata;

using Excalibur.EventSourcing.MongoDB;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Runs the <strong>complete</strong> <see cref="EventStoreConformanceTestKit"/> - every arm - against a
/// real MongoDB, through the MongoDB provider's OWN registration extension.
/// </summary>
/// <remarks>
/// <para>
/// This suite previously derived a conformance base that lives under <c>tests/</c>. That base is not
/// shipped, so the contract it enforced was one no consumer could obtain: a third party writing their own
/// event store had no way to run the same arms, and the two contracts were free to drift with nothing
/// detecting it. Deriving the published kit makes the contract this provider is held to identical to the
/// one a consumer is handed, and adds four tenancy arms this provider had no coverage for at all.
/// </para>
/// <para>
/// The kit resolves <c>IEventStore</c> from a container built by <c>UseMongoDB</c>, so what every arm
/// asserts against is the object the shipped registration actually produces - including whichever BSON
/// serializer that path configures, which a hand-constructed store can silently differ on.
/// </para>
/// <para>
/// Cleanup deletes documents only and never disposes the client, because the kit clears data BEFORE each
/// arm runs.
/// </para>
/// </remarks>
[Collection(MongoDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "MongoDb")]
public sealed class MongoDbEventStoreConformanceShould : EventStoreConformanceTestKit,
	IClassFixture<MongoDbEventStoreContainerFixture>, IAsyncLifetime
{
	private readonly MongoDbEventStoreContainerFixture _fixture;

	/// <summary>
	/// Initializes a new instance of the <see cref="MongoDbEventStoreConformanceShould"/> class.
	/// </summary>
	/// <param name="fixture">The MongoDB container fixture.</param>
	public MongoDbEventStoreConformanceShould(MongoDbEventStoreContainerFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	public ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"MongoDB must be available - real-infra conformance is never skipped.");

		return ValueTask.CompletedTask;
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	/// <inheritdoc />
	protected override void ConfigureProvider(IServiceCollection services)
	{
		_ = services.AddExcalibur(x => x.AddEventSourcing(es => es.UseMongoDB(mongo =>
			_ = mongo
				.ConnectionString(_fixture.ConnectionString)
				.DatabaseName(_fixture.DatabaseName))));

	}

	/// <summary>SAFETY: an append above this provider's atomic limit is refused whole rather than committed in pieces.</summary>
	[Fact]
	public Task AppendAsync_AboveTheAtomicLimit_ShouldRefuseWholeOrAppendAtomically_Test() =>
		AppendAsync_AboveTheAtomicLimit_ShouldRefuseWholeOrAppendAtomically();


	/// <inheritdoc />
	protected override async Task CleanupAsync() =>
		await _fixture.CleanupAsync().ConfigureAwait(false);

	#region Append arms

	/// <summary>Duplicate identities reject the whole batch; ordinally distinct events still append and round-trip.</summary>
	[Fact]
	[Trait("Pattern", "STORE")]
	public Task AppendAsync_DuplicateEventIdentities_ShouldRejectWholeBatch_Test() =>
		AppendAsync_DuplicateEventIdentities_ShouldRejectWholeBatch();

	/// <summary>Appending to a stream that does not yet exist succeeds and reports the new version.</summary>
	[Fact]
	public Task AppendAsync_ToNewStream_ShouldSucceed_Test() =>
		AppendAsync_ToNewStream_ShouldSucceed();

	/// <summary>
	/// An append larger than one statement stays one contiguous, correctly ordered run, or is refused
	/// whole. No other arm reaches the per-chunk position arithmetic.
	/// </summary>
	[Fact]
	public Task AppendAsync_LargerThanOneStatement_ShouldRemainContiguousAndOrdered_Test() =>
		AppendAsync_LargerThanOneStatement_ShouldRemainContiguousAndOrdered();

	/// <summary>A committed atomic append persists its events and stages the outbox exactly once.</summary>
	[Fact]
	public Task AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds_Test() =>
		AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds();

	/// <summary>
	/// SAFETY: a staging failure leaves no event behind, so the append and the staging cannot be observed
	/// apart. RED on a store that appends and commits before staging.
	/// </summary>
	[Fact]
	public Task AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails_Test() =>
		AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails();

	/// <summary>An append the version check refuses stages nothing.</summary>
	[Fact]
	public Task AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails_Test() =>
		AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails();

	/// <summary>An append at the stream's current version succeeds and advances it.</summary>
	[Fact]
	public Task AppendAsync_WithCorrectExpectedVersion_ShouldSucceed_Test() =>
		AppendAsync_WithCorrectExpectedVersion_ShouldSucceed();

	/// <summary>SAFETY: an append at a stale version is rejected as a conflict, not silently applied.</summary>
	[Fact]
	public Task AppendAsync_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict_Test() =>
		AppendAsync_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict();

	/// <summary>SAFETY: a conflict reports a version the store measured, never the caller's own.</summary>
	[Fact]
	public Task AppendAsync_WithConflict_ShouldReportTheMeasuredVersion_Test() =>
		AppendAsync_WithConflict_ShouldReportTheMeasuredVersion();

	/// <summary>An append of no events is a no-op that leaves the version untouched.</summary>
	[Fact]
	public Task AppendAsync_EmptyEvents_ShouldNotChangeVersion_Test() =>
		AppendAsync_EmptyEvents_ShouldNotChangeVersion();

	/// <summary>SAFETY: under a race at one expected version, exactly one writer wins and the rest conflict.</summary>
	[Fact]
	public Task ConcurrentAppend_SameExpectedVersion_OnlyOneShouldSucceed_Test() =>
		ConcurrentAppend_SameExpectedVersion_OnlyOneShouldSucceed();

	/// <summary>LIVENESS: independent aggregates do not falsely conflict with one another.</summary>
	[Fact]
	public Task ConcurrentAppend_DifferentAggregates_AllShouldSucceed_Test() =>
		ConcurrentAppend_DifferentAggregates_AllShouldSucceed();

	/// <summary>SAFETY: re-presenting the same events at the same expected version is success, not a conflict, and does not duplicate them.</summary>
	[Fact]
	public Task ReAppendingTheSameEventsReportsSuccessAndDoesNotDuplicate_Test() =>
		ReAppendingTheSameEventsReportsSuccessAndDoesNotDuplicate();

	/// <summary>SAFETY: the lost-acknowledgement answer holds mid-stream, not only when the stream is created.</summary>
	[Fact]
	public Task ReAppendingMidStreamReportsSuccessAndDoesNotDuplicate_Test() =>
		ReAppendingMidStreamReportsSuccessAndDoesNotDuplicate();

	/// <summary>SAFETY: the lost-acknowledgement answer holds for a multi-event batch, and never over a torn prefix.</summary>
	[Fact]
	public Task ReAppendingAMultiEventBatchReportsSuccessAndDoesNotDuplicate_Test() =>
		ReAppendingAMultiEventBatchReportsSuccessAndDoesNotDuplicate();

	/// <summary>SAFETY: a null, empty or whitespace aggregate identifier is rejected rather than written to a stream no reader can name.</summary>
	[Fact]
	public Task AppendAsync_UnaddressableAggregateId_ShouldThrow_Test() =>
		AppendAsync_UnaddressableAggregateId_ShouldThrow();

	/// <summary>SAFETY: an append past the stream tail is refused as a conflict rather than leaving a gap in the version sequence.</summary>
	[Fact]
	public Task AppendAsync_WithExpectedVersionBeyondTail_ShouldReturnConcurrencyConflict_Test() =>
		AppendAsync_WithExpectedVersionBeyondTail_ShouldReturnConcurrencyConflict();

	/// <summary>SAFETY: an append to a stream that does not exist is refused unless it claims the empty stream.</summary>
	[Fact]
	public Task AppendAsync_NonExistentStream_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict_Test() =>
		AppendAsync_NonExistentStream_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict();

	#endregion

	#region Load arms

	/// <summary>A stream that was never written reads back empty rather than faulting.</summary>
	[Fact]
	public Task LoadAsync_EmptyStream_ShouldReturnEmpty_Test() =>
		LoadAsync_EmptyStream_ShouldReturnEmpty();

	/// <summary>LIVENESS: a written stream reads back its complete history.</summary>
	[Fact]
	public Task LoadAsync_ExistingStream_ShouldReturnAllEvents_Test() =>
		LoadAsync_ExistingStream_ShouldReturnAllEvents();

	/// <summary>One event, one story: a load reports exactly the global position the append reported for each event, or none on both.</summary>
	[Fact]
	public Task LoadAsync_ShouldReportThePositionTheAppendReported_Test() =>
		LoadAsync_ShouldReportThePositionTheAppendReported();

	/// <summary>Events read back in strictly ascending version order - replay depends on it.</summary>
	[Fact]
	public Task LoadAsync_ShouldReturnEventsInVersionOrder_Test() =>
		LoadAsync_ShouldReturnEventsInVersionOrder();

	/// <summary>A from-version read returns exactly the events after that version.</summary>
	[Fact]
	public Task LoadAsync_FromVersion_ShouldReturnEventsAfterVersion_Test() =>
		LoadAsync_FromVersion_ShouldReturnEventsAfterVersion();

	/// <summary>A from-version read past the end of the stream is empty, not an error.</summary>
	[Fact]
	public Task LoadAsync_FromVersionBeyondStream_ShouldReturnEmpty_Test() =>
		LoadAsync_FromVersionBeyondStream_ShouldReturnEmpty();

	/// <summary>The from-version bound is exclusive: loading from version zero returns every event after the first, and not the first.</summary>
	[Fact]
	public Task LoadAsync_FromVersionZero_ShouldReturnAllExceptTheFirst_Test() =>
		LoadAsync_FromVersionZero_ShouldReturnAllExceptTheFirst();

	/// <summary>LIVENESS: many callers arriving at once on a cold store all succeed rather than racing its initialisation.</summary>
	[Fact]
	public Task ConcurrentFirstUse_ShouldNotFault_Test() =>
		ConcurrentFirstUse_ShouldNotFault();

	#endregion

	#region Isolation arms

	/// <summary>SAFETY: one aggregate identifier under two types addresses two separate streams.</summary>
	[Fact]
	public Task LoadAsync_ShouldIsolateByAggregateType_Test() =>
		LoadAsync_ShouldIsolateByAggregateType();

	/// <summary>SAFETY: two aggregates of one type do not bleed into each other's history.</summary>
	[Fact]
	public Task LoadAsync_ShouldIsolateByAggregateId_Test() =>
		LoadAsync_ShouldIsolateByAggregateId();

	#endregion

	#region Round-trip arms

	/// <summary>An event's identity and version survive the write/read round trip intact.</summary>
	[Fact]
	public Task AppendAndLoad_ShouldPreserveEventData_Test() =>
		AppendAndLoad_ShouldPreserveEventData();

	/// <summary>Event metadata survives the write/read round trip - it is not silently dropped.</summary>
	[Fact]
	public Task AppendAndLoad_ShouldPreserveMetadata_Test() =>
		AppendAndLoad_ShouldPreserveMetadata();

	#endregion

	#region Tenancy arms

	/// <summary>SAFETY: one tenant's events must not be readable by another.</summary>
	[Fact]
	public Task TenantScopedLoad_MustNotSeeAnotherTenantsEvents_Test() =>
		TenantScopedLoad_MustNotSeeAnotherTenantsEvents();

	/// <summary>LIVENESS: a tenant must read back its own complete history.</summary>
	[Fact]
	public Task TenantScopedLoad_MustSeeItsOwnEvents_Test() =>
		TenantScopedLoad_MustSeeItsOwnEvents();

	/// <summary>Two tenants sharing an aggregate identifier must version it independently.</summary>
	[Fact]
	public Task TenantPartitions_MustVersionTheSameAggregateIndependently_Test() =>
		TenantPartitions_MustVersionTheSameAggregateIndependently();

	/// <summary>LIVENESS: a host that established no tenant still round-trips its own events.</summary>
	[Fact]
	public Task UntenantedPartition_MustRoundTripItsOwnEvents_Test() =>
		UntenantedPartition_MustRoundTripItsOwnEvents();

	#endregion

	/// <summary>
	/// The harness guard: fails if this suite has left any kit arm unwired, so an arm added to the kit
	/// later cannot silently never run here.
	/// </summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();
}
