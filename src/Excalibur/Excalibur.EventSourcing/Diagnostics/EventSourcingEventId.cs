// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Diagnostics;

/// <summary>
/// Event IDs for event sourcing infrastructure (110000-114999).
/// </summary>
/// <remarks>
/// <para>Subcategory ranges:</para>
/// <list type="bullet">
/// <item>110000-110999: Event Store Core</item>
/// <item>111000-111999: Aggregate Repository</item>
/// <item>112000-112999: Snapshots</item>
/// <item>113000-113999: Projections</item>
/// <item>114000-114599: Upcasting/Migration</item>
/// <item>114600-114699: Subscriptions</item>
/// </list>
/// </remarks>
internal static class EventSourcingEventId
{
	// ========================================
	// 110000-110099: Event Store Core
	// ========================================

	/// <summary>Event store created.</summary>
	public const int EventStoreCreated = 110000;

	/// <summary>Events appended.</summary>
	public const int EventsAppended = 110001;

	/// <summary>Events loaded.</summary>
	public const int EventsLoaded = 110002;

	/// <summary>Stream created.</summary>
	public const int StreamCreated = 110003;

	/// <summary>Stream read.</summary>
	public const int StreamRead = 110004;

	/// <summary>Stream deleted.</summary>
	public const int StreamDeleted = 110005;

	/// <summary>Global position retrieved.</summary>
	public const int GlobalPositionRetrieved = 110006;

	// ========================================
	// 110100-110199: Event Store Providers
	// ========================================

	/// <summary>SQL Server event store created.</summary>
	public const int SqlServerEventStoreCreated = 110100;

	/// <summary>Cosmos DB event store created.</summary>
	public const int CosmosDbEventStoreCreated = 110101;

	/// <summary>DynamoDB event store created.</summary>
	public const int DynamoDbEventStoreCreated = 110102;

	/// <summary>Firestore event store created.</summary>
	public const int FirestoreEventStoreCreated = 110103;

	/// <summary>In-memory event store created.</summary>
	public const int InMemoryEventStoreCreated = 110104;

	// ========================================
	// 110200-110299: Event Serialization
	// ========================================

	/// <summary>Event serialized.</summary>
	public const int EventSerialized = 110200;

	/// <summary>Event deserialized.</summary>
	public const int EventDeserialized = 110201;

	/// <summary>Event serialization failed.</summary>
	public const int EventSerializationFailed = 110202;

	/// <summary>Event type resolved.</summary>
	public const int EventTypeResolved = 110203;

	// ========================================
	// 111000-111099: Aggregate Repository Core
	// ========================================

	/// <summary>Aggregate repository created.</summary>
	public const int AggregateRepositoryCreated = 111000;

	/// <summary>Aggregate loaded.</summary>
	public const int AggregateLoaded = 111001;

	/// <summary>Aggregate saved.</summary>
	public const int AggregateSaved = 111002;

	/// <summary>Aggregate not found.</summary>
	public const int AggregateNotFound = 111003;

	/// <summary>Aggregate created.</summary>
	public const int AggregateCreated = 111004;

	/// <summary>Aggregate version checked.</summary>
	public const int AggregateVersionChecked = 111005;

	// ========================================
	// 111100-111199: Aggregate Operations
	// ========================================

	/// <summary>Domain event applied.</summary>
	public const int DomainEventApplied = 111100;

	/// <summary>Domain events cleared.</summary>
	public const int DomainEventsCleared = 111101;

	/// <summary>Aggregate hydrated.</summary>
	public const int AggregateHydrated = 111102;

	/// <summary>Aggregate state reconstructed.</summary>
	public const int AggregateStateReconstructed = 111103;

	/// <summary>Concurrency conflict detected.</summary>
	public const int ConcurrencyConflict = 111104;

	// ========================================
	// 112000-112099: Snapshot Core
	// ========================================

	/// <summary>Snapshot store created.</summary>
	public const int SnapshotStoreCreated = 112000;

	/// <summary>Snapshot saved.</summary>
	public const int SnapshotSaved = 112001;

	/// <summary>Snapshot loaded.</summary>
	public const int SnapshotLoaded = 112002;

	/// <summary>Snapshot not found.</summary>
	public const int SnapshotNotFound = 112003;

	/// <summary>Snapshot deleted.</summary>
	public const int SnapshotDeleted = 112004;

	// ========================================
	// 112100-112199: Snapshot Strategy
	// ========================================

	/// <summary>Snapshot strategy evaluated.</summary>
	public const int SnapshotStrategyEvaluated = 112100;

	/// <summary>Snapshot threshold reached.</summary>
	public const int SnapshotThresholdReached = 112101;

	/// <summary>Snapshot creation triggered.</summary>
	public const int SnapshotCreationTriggered = 112102;

	/// <summary>Snapshot skipped.</summary>
	public const int SnapshotSkipped = 112103;

	// ========================================
	// 113000-113099: Projection Core
	// ========================================

	/// <summary>Projection manager created.</summary>
	public const int ProjectionManagerCreated = 113000;

	/// <summary>Projection started.</summary>
	public const int ProjectionStarted = 113001;

	/// <summary>Projection stopped.</summary>
	public const int ProjectionStopped = 113002;

	/// <summary>Projection event processed.</summary>
	public const int ProjectionEventProcessed = 113003;

	/// <summary>Projection checkpoint saved.</summary>
	public const int ProjectionCheckpointSaved = 113004;

	/// <summary>Projection checkpoint advance refused: another reader owns this subscription.</summary>
	public const int ProjectionCheckpointSuperseded = 113005;

	// ========================================
	// 113100-113199: Projection Operations
	// ========================================

	/// <summary>Projection rebuilt.</summary>
	public const int ProjectionRebuilt = 113100;

	/// <summary>Projection caught up.</summary>
	public const int ProjectionCaughtUp = 113101;

	/// <summary>Projection behind.</summary>
	public const int ProjectionBehind = 113102;

	/// <summary>Projection error occurred.</summary>
	public const int ProjectionError = 113103;

	/// <summary>Projection batch processed.</summary>
	public const int ProjectionBatchProcessed = 113104;

	/// <summary>Error processing individual event during projection rebuild.</summary>
	public const int ProjectionRebuildEventError = 113105;

	/// <summary>Projection rebuild state persisted to store.</summary>
	public const int ProjectionRebuildPersisted = 113106;

	/// <summary>Projection rebuild completed but no IProjectionStore registered for persistence.</summary>
	public const int ProjectionRebuildNoStore = 113107;

	/// <summary>A rebuild for the projection was rejected because one is already in progress.</summary>
	public const int ProjectionRebuildAlreadyInProgress = 113108;

	/// <summary>
	/// A rebuild released the projection's subscription member, so it will re-bind and fold from zero.
	/// </summary>
	public const int ProjectionRebuildReleasedMember = 113109;

	/// <summary>A projection host held its checkpoint below a missing global-stream position.</summary>
	public const int ProjectionCheckpointHeldAtGap = 113110;

	/// <summary>An in-place rebuild cleared its destination and recorded a new rebuild identifier.</summary>
	public const int ProjectionRebuildCleared = 113111;

	/// <summary>An in-place rebuild resumed from its durable progress checkpoint.</summary>
	public const int ProjectionRebuildResumed = 113112;

	// ========================================
	// 113200-113299: Async Projection Processing Host
	// ========================================

	/// <summary>Async projection processing host started.</summary>
	public const int AsyncProjectionHostStarted = 113200;

	/// <summary>Async projection processing host stopped.</summary>
	public const int AsyncProjectionHostStopped = 113201;

	/// <summary>Async projection processing batch completed.</summary>
	public const int AsyncProjectionBatchProcessed = 113202;

	/// <summary>
	/// The subscription's roster holds projections this process does not host, so no save it serves can
	/// report its read models fresh.
	/// </summary>
	public const int UnattestableRosterMembers = 113213;

	/// <summary>Async projection processing checkpoint saved.</summary>
	public const int AsyncProjectionCheckpointSaved = 113203;

	/// <summary>Error processing event in async projection host.</summary>
	public const int AsyncProjectionEventError = 113204;

	/// <summary>Async projection processing host error.</summary>
	public const int AsyncProjectionHostError = 113205;

	/// <summary>No IGlobalStreamQuery registered; async projection processing cannot start.</summary>
	public const int AsyncProjectionNoGlobalStreamQuery = 113206;

	/// <summary>Error dispatching events to async projection.</summary>
	public const int AsyncProjectionDispatchError = 113207;

	/// <summary>The async projection host is running but another instance holds leadership.</summary>
	public const int AsyncProjectionStandby = 113208;

	/// <summary>
	/// Two writers are advancing one projection; the losing fold is discarded and recomputed on
	/// redelivery.
	/// </summary>
	/// <remarks>
	/// This id was reserved and left unused, and its summary read "the contested span may be applied
	/// twice". That was true of an unpositioned write and is false of a positioned one: the store's
	/// compare-and-set admits exactly one fold per position, so the contested span is applied once and
	/// the loser is refused outright. The corrected sense is what the event now reports.
	/// </remarks>
	public const int AsyncProjectionContested = 113209;

	// 113210 is RETIRED and deliberately not reused. It reported that the global stream head could not
	// be read at startup, which mattered only while delivery was classified against that head. A
	// re-application is now decided by the subscription's own checkpoint, which the loop already holds,
	// so there is no head read to fail and nothing to warn about.

	/// <summary>Applying one batch to one projection exceeded its configured warning threshold.</summary>
	public const int AsyncProjectionApplySlow = 113211;

	/// <summary>
	/// The durable checkpoint write failed, so the host rewound to the last recorded mark rather than
	/// continuing to apply events whose progress nothing durable knows about.
	/// </summary>
	public const int AsyncProjectionCheckpointWriteFailed = 113212;

	// ========================================
	// 113300-113399: Materialized View Processor
	// ========================================

	/// <summary>Materialized view processor processed a single event.</summary>
	public const int ViewProcessorEventProcessed = 113300;

	/// <summary>Materialized view processor completed a batch of events.</summary>
	public const int ViewProcessorBatchProcessed = 113301;

	/// <summary>Materialized view rebuild starting.</summary>
	public const int ViewProcessorRebuildStarting = 113302;

	/// <summary>Materialized view rebuild completed.</summary>
	public const int ViewProcessorRebuildCompleted = 113303;

	/// <summary>Materialized view catch-up starting for a specific view.</summary>
	public const int ViewProcessorCatchUpStarting = 113304;

	/// <summary>Materialized view catch-up completed for a specific view.</summary>
	public const int ViewProcessorCatchUpCompleted = 113305;

	/// <summary>Error processing event in materialized view processor.</summary>
	public const int ViewProcessorEventError = 113306;

	/// <summary>Catch-up requested for unknown view name.</summary>
	public const int ViewProcessorViewNotFound = 113307;

	/// <summary>Materialized view builder registered with processor.</summary>
	public const int ViewProcessorBuilderRegistered = 113308;

	/// <summary>Materialized view routing maps built from registrations.</summary>
	public const int ViewProcessorRoutingMapsBuilt = 113309;

	/// <summary>The view replay stopped below the stream head because the next position was absent.</summary>
	public const int ViewProcessorStoppedShortOfHead = 113310;

	// ========================================
	// 114000-114099: Upcasting Core
	// ========================================

	/// <summary>Upcaster registry created.</summary>
	public const int UpcasterRegistryCreated = 114000;

	/// <summary>Event upcasted.</summary>
	public const int EventUpcasted = 114001;

	/// <summary>Upcaster chain executed.</summary>
	public const int UpcasterChainExecuted = 114002;

	/// <summary>Upcaster registered.</summary>
	public const int UpcasterRegistered = 114003;

	/// <summary>Upcasting skipped.</summary>
	public const int UpcastingSkipped = 114004;

	// ========================================
	// 114100-114199: Event Migration
	// ========================================

	/// <summary>Event migration started.</summary>
	public const int EventMigrationStarted = 114100;

	/// <summary>Event migration completed.</summary>
	public const int EventMigrationCompleted = 114101;

	/// <summary>Event migrated.</summary>
	public const int EventMigrated = 114102;

	/// <summary>Event migration failed.</summary>
	public const int EventMigrationFailed = 114103;

	/// <summary>Schema version updated.</summary>
	public const int SchemaVersionUpdated = 114104;

	// ========================================
	// 114200-114299: Event Version Manager
	// ========================================

	/// <summary>Event upgrader registered.</summary>
	public const int EventUpgraderRegistered = 114200;

	/// <summary>Event upgrading in progress.</summary>
	public const int EventUpgrading = 114201;

	// ========================================
	// 114250-114299: Snapshot Version Manager
	// ========================================

	/// <summary>Snapshot upgrader registered.</summary>
	public const int SnapshotUpgraderRegistered = 114250;

	/// <summary>Snapshot upgrading in progress.</summary>
	public const int SnapshotUpgrading = 114251;

	// ========================================
	// 114300-114399: Cloud Event Stores
	// ========================================

	/// <summary>Appending events to cloud event store.</summary>
	public const int CloudStoreAppendingEvents = 114300;

	/// <summary>Events appended to cloud event store.</summary>
	public const int CloudStoreEventsAppended = 114301;

	/// <summary>Concurrency conflict in cloud event store.</summary>
	public const int CloudStoreConcurrencyConflict = 114302;

	/// <summary>Loading events from cloud event store.</summary>
	public const int CloudStoreLoadingEvents = 114303;

	/// <summary>Cloud event store initializing.</summary>
	public const int CloudStoreInitializing = 114304;

	/// <summary>Cloud event store loaded events.</summary>
	public const int CloudStoreLoadedEvents = 114305;

	/// <summary>
	/// A cloud event store change-feed subscription stopped because another writer advanced its checkpoint.
	/// </summary>
	public const int CloudStoreChangeFeedCheckpointSuperseded = 114306;

	// ========================================
	// 114400-114499: Schema Migration
	// ========================================

	/// <summary>Schema migrator created.</summary>
	public const int MigratorCreated = 114400;

	/// <summary>Schema migration started.</summary>
	public const int MigrationStarted = 114401;

	/// <summary>Schema migration completed.</summary>
	public const int MigrationCompleted = 114402;

	/// <summary>Schema migration failed.</summary>
	public const int MigrationFailed = 114403;

	/// <summary>Individual migration applied.</summary>
	public const int MigrationApplied = 114404;

	/// <summary>Schema rollback started.</summary>
	public const int RollbackStarted = 114405;

	/// <summary>Schema rollback completed.</summary>
	public const int RollbackCompleted = 114406;

	/// <summary>Schema rollback failed.</summary>
	public const int RollbackFailed = 114407;

	/// <summary>Advisory lock acquired for migration.</summary>
	public const int MigrationLockAcquired = 114410;

	/// <summary>Advisory lock released after migration.</summary>
	public const int MigrationLockReleased = 114411;

	/// <summary>Failed to acquire migration lock.</summary>
	public const int MigrationLockFailed = 114412;

	/// <summary>Migration history table created.</summary>
	public const int MigrationHistoryCreated = 114413;

	/// <summary>Pending migrations found.</summary>
	public const int PendingMigrationsFound = 114414;

	/// <summary>No pending migrations.</summary>
	public const int NoPendingMigrations = 114415;

	/// <summary>An applied migration's script no longer matches the checksum recorded for it.</summary>
	public const int MigrationChecksumDrift = 114416;

	/// <summary>An applied migration carries no recorded checksum, so its script cannot be verified.</summary>
	public const int MigrationChecksumNotRecorded = 114417;

	/// <summary>An applied migration has no script in the migration assembly, so it cannot be verified.</summary>
	public const int MigrationScriptNotFound = 114418;

	// ========================================
	// 114500-114599: GDPR Erasure
	// ========================================

	/// <summary>Event store erasure contributor starting.</summary>
	public const int ErasureContributorStarting = 114500;

	/// <summary>No aggregates found for data subject during erasure.</summary>
	public const int ErasureNoAggregatesFound = 114501;

	/// <summary>Aggregates resolved for erasure.</summary>
	public const int ErasureAggregatesResolved = 114502;

	/// <summary>Aggregate already erased, skipping.</summary>
	public const int ErasureAggregateAlreadyErased = 114503;

	/// <summary>Aggregate events erased successfully.</summary>
	public const int ErasureAggregateCompleted = 114504;

	/// <summary>Snapshots deleted for erased aggregate.</summary>
	public const int ErasureSnapshotsDeleted = 114505;

	/// <summary>Aggregate erasure failed.</summary>
	public const int ErasureAggregateFailed = 114506;

	/// <summary>Event store erasure contributor completed.</summary>
	public const int ErasureContributorCompleted = 114507;

	/// <summary>A stream reader skipped an erased (tombstoned) event and advanced past it.</summary>
	public const int ErasedEventSkipped = 114508;

	/// <summary>An aggregate was left intact because its type is under a declared erasure retention.</summary>
	public const int ErasureAggregateRetained = 114509;

	// ========================================
	// 114600-114699: Subscriptions
	// ========================================

	/// <summary>Live subscription started for a stream.</summary>
	public const int SubscriptionStarted = 114600;

	/// <summary>Live subscription stopped for a stream.</summary>
	public const int SubscriptionStopped = 114601;

	/// <summary>Events delivered to subscription handler.</summary>
	public const int SubscriptionEventsDelivered = 114602;

	/// <summary>Error polling for events during live subscription.</summary>
	public const int SubscriptionPollingError = 114603;

	/// <summary>Failed to deserialize event during live subscription.</summary>
	public const int SubscriptionDeserializationFailed = 114604;

	/// <summary>An owed integration message was staged by the outbox reconciler.</summary>
	public const int OutboxReconcilerStaged = 114700;

	/// <summary>The outbox reconciler was refused at a position and left its checkpoint below it.</summary>
	public const int OutboxReconcilerRefused = 114701;

	/// <summary>The outbox reconciler's checkpoint advance was declined by the store.</summary>
	public const int OutboxReconcilerAdvanceDeclined = 114702;

	/// <summary>An outbox reconciliation pass failed and will be retried from the same prefix.</summary>
	public const int OutboxReconcilerPassFailed = 114703;
}
