// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Versioning;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Snapshots;
using Excalibur.EventSourcing.Subscriptions;

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Erasure;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// THE NAMESPACE IS THE FIX, and it is not cosmetic. EnableProjectionProcessing became MANDATORY when
// inline projections were removed: a projection registered .Async() is applied by nothing unless the
// host is enabled. This class was the ONE builder-extension class outside
// Microsoft.Extensions.DependencyInjection -- its seven siblings (AddProjection, the caching, sharding,
// auto-snapshot and immutable-projection extensions) are all there -- so a consumer who had the one
// `using` every DI file already carries could see AddProjection and NOT the call that makes it run.
// The failure was silent: the projection registers, the application starts, and nothing ever applies an
// event. Matching the siblings is also this repo's stated DI convention.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for <see cref="IEventSourcingBuilder"/>.
/// </summary>
public static class EventSourcingBuilderExtensions
{
	/// <summary>
	/// Configures a custom snapshot strategy.
	/// </summary>
	/// <typeparam name="TStrategy"> The snapshot strategy implementation type. </typeparam>
	/// <param name="builder"> The builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder AddSnapshotStrategy<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TStrategy>(this IEventSourcingBuilder builder)
		where TStrategy : class, ISnapshotStrategy
	{
		ArgumentNullException.ThrowIfNull(builder);
		ReplaceSnapshotStrategy(builder.Services, ServiceDescriptor.Singleton<ISnapshotStrategy, TStrategy>());
		return builder;
	}

	/// <summary>
	/// Configures an interval-based snapshot strategy.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <param name="eventInterval"> The number of events between snapshots. Default: 100. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseIntervalSnapshots(this IEventSourcingBuilder builder, int eventInterval = 100)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ReplaceSnapshotStrategy(builder.Services, ServiceDescriptor.Singleton<ISnapshotStrategy>(new IntervalSnapshotStrategy(eventInterval)));
		return builder;
	}

	/// <summary>
	/// Configures a time-based snapshot strategy.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <param name="timeInterval"> The time interval between snapshots. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseTimeBasedSnapshots(this IEventSourcingBuilder builder, TimeSpan timeInterval)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ReplaceSnapshotStrategy(builder.Services, ServiceDescriptor.Singleton<ISnapshotStrategy>(new TimeBasedSnapshotStrategy(timeInterval)));
		return builder;
	}

	/// <summary>
	/// Configures a size-based snapshot strategy.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <param name="maxSizeInBytes"> The maximum size in bytes before creating a snapshot. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseSizeBasedSnapshots(this IEventSourcingBuilder builder, long maxSizeInBytes)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ReplaceSnapshotStrategy(builder.Services, ServiceDescriptor.Singleton<ISnapshotStrategy>(new SizeBasedSnapshotStrategy(maxSizeInBytes)));
		return builder;
	}

	/// <summary>
	/// Configures a composite snapshot strategy combining multiple strategies.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <param name="configure"> Action to configure the composite strategy. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseCompositeSnapshotStrategy(this IEventSourcingBuilder builder, Action<CompositeSnapshotStrategyBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var strategyBuilder = new CompositeSnapshotStrategyBuilder();
		configure(strategyBuilder);
		ReplaceSnapshotStrategy(builder.Services, ServiceDescriptor.Singleton<ISnapshotStrategy>(strategyBuilder.Build()));
		return builder;
	}

	/// <summary>
	/// Configures a no-op snapshot strategy that never creates snapshots.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseNoSnapshots(this IEventSourcingBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ReplaceSnapshotStrategy(builder.Services, ServiceDescriptor.Singleton<ISnapshotStrategy>(NoSnapshotStrategy.Instance));
		return builder;
	}

	/// <summary>
	/// Configures a custom snapshot manager, replacing the built-in one and any registered earlier.
	/// </summary>
	/// <typeparam name="TManager"> The snapshot manager implementation type. </typeparam>
	/// <param name="builder"> The builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseSnapshotManager<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TManager>(this IEventSourcingBuilder builder)
		where TManager : class, ISnapshotManager
	{
		ArgumentNullException.ThrowIfNull(builder);
		// Replace, not TryAdd: a snapshot strategy configured earlier has already registered the
		// built-in manager, and the consumer's own must win whichever order the two calls come in.
		_ = builder.Services.RemoveAll<ISnapshotManager>();
		_ = builder.Services.AddSingleton<ISnapshotManager, TManager>();
		return builder;
	}

	/// <summary>
	/// Configures a custom event serializer implementation.
	/// </summary>
	/// <typeparam name="TSerializer"> The serializer implementation type. </typeparam>
	/// <param name="builder"> The builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder UseEventSerializer<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TSerializer>(this IEventSourcingBuilder builder)
		where TSerializer : class, IEventSerializer
	{
		ArgumentNullException.ThrowIfNull(builder);
		builder.Services.TryAddSingleton<IEventSerializer, TSerializer>();
		return builder;
	}

	/// <summary>
	/// Configures a custom transactional outbox writer for event sourcing.
	/// </summary>
	/// <typeparam name="TOutboxWriter"> The transactional outbox writer implementation type. </typeparam>
	/// <param name="builder"> The builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	/// <remarks>
	/// Most consumers should register the unified outbox via <c>AddExcaliburOutbox(o => o.UseSqlServer(...))</c>
	/// which automatically registers <see cref="ITransactionalOutboxWriter"/>. Use this method only for
	/// custom implementations.
	/// </remarks>
	public static IEventSourcingBuilder UseTransactionalOutboxWriter<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TOutboxWriter>(this IEventSourcingBuilder builder)
		where TOutboxWriter : class, ITransactionalOutboxWriter
	{
		ArgumentNullException.ThrowIfNull(builder);
		builder.Services.TryAddSingleton<ITransactionalOutboxWriter, TOutboxWriter>();
		return builder;
	}

	/// <summary>
	/// Configures the upcasting pipeline for event versioning.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <param name="configure"> Action to configure the upcasting builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder AddUpcastingPipeline(this IEventSourcingBuilder builder, Action<UpcastingBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		_ = builder.Services.AddMessageUpcasting(configure);
		return builder;
	}

	/// <summary>
	/// Configures snapshot upgrading for automatic snapshot version migration.
	/// </summary>
	/// <param name="builder"> The builder. </param>
	/// <param name="configure"> Action to configure the snapshot upgrading builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IEventSourcingBuilder AddSnapshotUpgrading(this IEventSourcingBuilder builder, Action<SnapshotUpgradingBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new SnapshotUpgradingOptions();
		var upgradingBuilder = new SnapshotUpgradingBuilder(options);
		configure(upgradingBuilder);

		_ = builder.Services.AddOptions<SnapshotUpgradingOptions>()
			.Configure(opt =>
			{
				opt.EnableAutoUpgradeOnLoad = options.EnableAutoUpgradeOnLoad;
				opt.CurrentSnapshotVersion = options.CurrentSnapshotVersion;
			})
			.ValidateOnStart();
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SnapshotUpgradingOptions>, SnapshotUpgradingOptionsValidator>());

		foreach (var upgrader in upgradingBuilder.Upgraders)
		{
			_ = builder.Services.AddSingleton(upgrader);
		}

		builder.Services.TryAddSingleton<SnapshotVersionManager>();

		return builder;
	}

	/// <summary>
	/// Registers event store erasure support for GDPR compliance.
	/// </summary>
	/// <typeparam name="TMapping">
	/// The <see cref="IAggregateDataSubjectMapping"/> implementation that maps
	/// data subjects to their aggregates.
	/// </typeparam>
	/// <param name="builder"> The builder. </param>
	/// <returns>The builder for fluent configuration.</returns>
	public static IEventSourcingBuilder UseEventStoreErasure<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TMapping>(this IEventSourcingBuilder builder)
		where TMapping : class, IAggregateDataSubjectMapping
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.TryAddSingleton<IAggregateDataSubjectMapping, TMapping>();

		// Declare that event-store erasure honors the ambient tenant: the erasure contributor scopes the
		// tombstone to the data subject's tenant (BeginScope) and the erase/is-erased requests fail closed
		// on a null discriminator. Paired with the IAggregateDataSubjectMapping opt-in the gate keys on, so
		// a multi-tenant host that opts into erasure passes the tenant-scoping requirement instead of
		// failing closed at startup.
		//
		// Emitted here through the canonical internal seam (EventSourcing is an InternalsVisibleTo friend of
		// Excalibur.Dispatch.Abstractions), co-located with the erasure wiring it attests, so the sole
		// ITenantScopingCapability implementation is the one internal marker — no provider clone.
		Microsoft.Extensions.DependencyInjection.TenantScopedStoreServiceCollectionExtensions
			.AddTenantScopingCapability<IEventStoreErasure>(builder.Services);

		// TryAddEnumerable, not AddSingleton: this is a multi-implementation service, so a plain Add
		// registers a SECOND copy when a composed host calls this method twice -- the same aggregate is
		// then tombstoned twice and the certificate counts it twice. The sibling registrations in this
		// method are already idempotent; this makes the contributors match them. The generic
		// implementation-type argument is what lets TryAddEnumerable de-duplicate a factory registration.
		builder.Services.TryAddEnumerable(ServiceDescriptor
			.Singleton<global::Excalibur.Compliance.IErasureContributor, EventStoreErasureContributor>(sp =>
		{
			var eventStore = sp.GetRequiredKeyedService<IEventStore>("default");
			// Ask the store, do not test its type: the resolved store is the decorated one, and a decorator
			// answers for the capabilities of the store it wraps.
			var erasure = eventStore.GetService(typeof(IEventStoreErasure)) as IEventStoreErasure
						  ?? throw new InvalidOperationException(
							  $"The registered IEventStore ({eventStore.GetType().Name}) does not implement IEventStoreErasure. " +
							  $"GDPR event store erasure requires an event store that supports the IEventStoreErasure interface.");

			return new EventStoreErasureContributor(
				erasure,
				sp.GetRequiredService<IAggregateDataSubjectMapping>(),
				sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<EventStoreErasureContributor>>(),
				ResolveSnapshotStore(sp),
				// Lets the contributor reach the read models: it enumerates the projection registry and
				// invokes each registration's pre-bound clear delegate after the tombstone. Passed as the
				// provider rather than as the registry so a host with no projections registers nothing extra
				// and the delegate can resolve the projection store and recovery service it closes over.
				sp,
				// The aggregate types this deployment is legally obliged to keep through an erasure. Absent
				// when nothing is declared, which is the behaviour every host had before retentions existed:
				// every mapped aggregate is tombstoned.
				sp.GetService<global::Excalibur.Compliance.IErasureRetentionRegistry>());
		}));

		// Fail-closed for the surface the framework CANNOT erase. Erasure tombstones event rows in place
		// and notifies nothing, so a projection that already folded the subject's events keeps them --
		// and the coverage gate could not see that, because coverage is judged over locations the
		// consumer's own inventory discovered and nothing declares a projection store as one. The
		// certificate therefore read Completed with every read model untouched. This contributor reports
		// the gap on every erasure so the outcome is PARTIAL by construction rather than by the
		// consumer's diligence; it stands down when no projections are registered, and when a consumer
		// registers their own contributor covering projections.
		builder.Services.TryAddEnumerable(ServiceDescriptor
			.Singleton<global::Excalibur.Compliance.IErasureContributor, ProjectionErasureGapContributor>(
				sp => new ProjectionErasureGapContributor(sp)));

		// THE SAME QUESTION, ASKABLE BEFORE THE IRREVERSIBLE STEP. The contributor above reports the
		// residue AFTER the tombstones are written and the key is destroyed, which is too late to act on:
		// nothing about an erasure can be undone. The set of projections an erasure cannot clear does not
		// depend on the subject being erased -- it is a property of what the host registered -- so a
		// controller can obtain it while the decision is still open. Registered HERE so it is available
		// exactly when projections are, and backed by the same computation as the contributor so the two
		// can never disagree.
		builder.Services.TryAddSingleton<IErasureCoveragePreflight>(
			sp => new ErasureCoveragePreflight(sp));

		// Fail-closed startup gate: GDPR event-store erasure composed with tenant-sharding is not yet
		// supported — the tenant-routing store does not route erasure to per-tenant shards, so an erase would
		// not reach the subject's shard. Rather than let the erasure contributor resolve into an unroutable
		// state, fail fast at startup when both are composed. The sharding marker is registered by the routing
		// wiring (both EnableTenantSharding and AddMultiTenancy's sharding strategy), so this covers every
		// sharding entry point regardless of registration order; a non-sharding host has no marker and passes.
		builder.Services.AddOptions<ShardingErasureGuardOptions>().ValidateOnStart();
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ShardingErasureGuardOptions>, ShardingErasureGuard>());

		// Fail-closed startup gate: the throw in the contributor factory above runs on resolution, which for
		// a scoped erasure service is the first right-to-erasure request — the consumer would learn their
		// composition cannot erase with a statutory clock already running. This applies the same probe at
		// boot. The factory throw stays as the floor for a host-less composition (serverless wiring), where
		// ValidateOnStart never runs; two layers, not a replacement. Registered here so a host that never
		// opts into erasure is untouched.
		builder.Services.AddOptions<TieredErasureGuardOptions>().ValidateOnStart();
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<TieredErasureGuardOptions>, TieredErasureGuard>());

		return builder;
	}

	/// <summary>
	/// Enables background processing for <see cref="ProjectionMode.Async"/> projections.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configure">
	/// Configures subscription identity, polling and page size. SubscriptionScope must be supplied here
	/// or through options configuration. SubscriptionRevision defaults to "1". The built-in processor
	/// checkpoints every page; CheckpointInterval applies only to custom global-stream hosts.
	/// </param>
	/// <returns>The builder for fluent configuration.</returns>
	/// <remarks>
	/// <para>
	/// <b>THIS CALL IS REQUIRED, and omitting it fails silently.</b> A projection registered with
	/// <c>.Async()</c> is applied by nothing unless a projection processor runs, so without this (or a
	/// manual <see cref="IProjectionProcessor"/> drive, which this also registers) the
	/// projection exists, the application starts clean, and no event is ever folded into it. There is no
	/// error to notice. Nothing else in the registration hints that it is outstanding — which is why this
	/// extension lives in the same namespace as <c>AddProjection</c> rather than one a consumer has to
	/// discover.
	/// </para>
	/// <para>
	/// This is the projection-side equivalent of CDC's <c>EnableBackgroundProcessing()</c>.
	/// It registers a hosted service that polls the global event stream via
	/// <see cref="IGlobalStreamQuery"/> and dispatches events to all projections
	/// registered with <c>.Async()</c> mode.
	/// </para>
	/// <para>
	/// Requires an <see cref="IGlobalStreamQuery"/> implementation to be registered
	/// by the event store provider (e.g., <c>UseSqlServer()</c>), a positioned projection store, and an
	/// explicit checkpoint durability choice. Background startup refuses invalid composition or a different
	/// definition already bound to the subscription. Ambient leader election does not gate this worker.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(es =>
	/// {
	///     es.UseSqlServer(sql => sql.ConnectionString(connStr));
	///
	///     es.AddProjection&lt;OrderSummary&gt;(p => p
	///         .Async()
	///         .When&lt;OrderCreated&gt;((proj, e) => { proj.Total++; }));
	///
	///     // Start the background host that processes async projections
	///     es.EnableProjectionProcessing(opts =>
	///     {
	///         opts.SubscriptionScope = "orders/sql-events/order-summaries";
	///         opts.SubscriptionRevision = "1";
	///         opts.IdlePollingInterval = TimeSpan.FromSeconds(2);
	///         opts.BatchSize = 200;
	///     });
	/// }));
	/// </code>
	/// </example>
	
	public static IEventSourcingBuilder EnableProjectionProcessing(
		this IEventSourcingBuilder builder,
		Action<GlobalStreamProjectionOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.AddProjectionProcessor(configure);

		// THE ONLY THING THIS ADDS over AddProjectionProcessor: the background worker that drives the
		// processor on a timer. Registered by interface against the same singleton the processor
		// resolves, so a consumer who calls both still gets ONE cursor over the subscription.
		// By implementation type, which TryAddEnumerable requires -- it de-duplicates on that type, and
		// refuses a bare factory as indistinguishable from any other IHostedService. Safe here: walking
		// this descriptor resolves AsyncProjectionProcessingHost, which IS a factory, so the walk stops
		// there and never reaches the registry dependency.
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, AsyncProjectionProcessingHostedService>());

		// THE BACKGROUND-CURSOR MARKER, emitted by the same call that registers the worker and by no
		// other. It is what tells an inline cursor in this host to run rather than stand down, and the
		// pairing is the point: a host cannot advertise that it polls without actually registering a
		// poller, because one statement does both.
		builder.Services.TryAddSingleton<BackgroundProjectionCursorRegistered>();

		return builder;
	}

	/// <summary>
	/// Registers projection processing WITHOUT a background service, for a host that drives it itself.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configure">
	/// Configures the stable subscription identity and page size. SubscriptionScope is required;
	/// SubscriptionRevision defaults to "1". IdlePollingInterval is used only by a background worker.
	/// </param>
	/// <returns>The builder for fluent configuration.</returns>
	/// <remarks>
	/// <para>
	/// Resolve <see cref="IProjectionProcessor"/> and call
	/// <see cref="IProjectionProcessor.ProcessPendingAsync"/> when you want projections advanced. It
	/// processes through the stream head captured at invocation entry and returns. A halt or cancellation
	/// returns its own outcome; callers must inspect it before claiming a read model is current.
	/// </para>
	/// <para>
	/// <b>Two cases need this rather than <see cref="EnableProjectionProcessing"/>.</b> A host that
	/// cannot run a background service at all — a Function, a Lambda — drives it from its trigger. And
	/// a host that wants its read models current by the time a request returns drives it immediately
	/// after saving, which costs one read of the stream and makes the projection visible to the next
	/// read with no session token and no waiting.
	/// </para>
	/// <para>
	/// Manual processing and background polling may run together. They share a FIFO gate for one finite
	/// page, released before idle polling. Across processes, positioned projection writes and a checkpoint
	/// compare-and-set reconcile competing readers. All participants sharing a subscription name must use
	/// identical projection types, SubscriptionScope and SubscriptionRevision. A different definition is
	/// refused before effects; external effects remain at-least-once and must be idempotent.
	/// </para>
	/// <para>
	/// This mirrors how the outbox is composed: its registration supplies the manually-driven processor,
	/// and the background drain is a separate explicit opt-in.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(es =>
	/// {
	///     es.UseSqlServer(sql => sql.ConnectionString(connStr));
	///     es.AddProjection&lt;OrderSummary&gt;(p => p
	///         .Async()
	///         .When&lt;OrderCreated&gt;((proj, e) => { proj.Total++; }));
	///
	///     es.AddProjectionProcessor(opts => opts.SubscriptionScope = "orders/sql-events/order-summaries");
	/// }));
	///
	/// // then, where the work happens:
	/// await repository.SaveAsync(order, ct);
	/// var result = await processor.ProcessPendingAsync(ct); // inspect Outcome before claiming freshness
	/// </code>
	/// </example>
	public static IEventSourcingBuilder AddProjectionProcessor(
		this IEventSourcingBuilder builder,
		Action<GlobalStreamProjectionOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		// Configure options (consumer overrides or defaults)
		var optionsBuilder = builder.Services.AddOptions<GlobalStreamProjectionOptions>();
        ProjectionCapacity.Register(builder.Services);
		if (configure is not null)
		{
			_ = optionsBuilder.Configure(configure);
		}

		_ = optionsBuilder.ValidateOnStart();

		// THE PULL MARKER, emitted by the same call that registers the pull processor. On its own it
		// means only "this host can drive projections itself"; combined with the ABSENCE of the
		// background marker it means "and it intends to", which is what stands an inline cursor down.
		// EnableProjectionProcessing routes through here too and then adds the background marker, so
		// calling it leaves the cursor running -- see ProjectionCursorBearer.
		builder.Services.TryAddSingleton<PullProjectionProcessorRegistered>();

		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<GlobalStreamProjectionOptions>, GlobalStreamProjectionOptionsValidator>());

		// Register in-memory checkpoint store as fallback (providers like SqlServer
		// can register a durable implementation that takes precedence via TryAdd).
		builder.Services.TryAddSingleton<ISubscriptionCheckpointStore, InMemorySubscriptionCheckpointStore>();

		// Projection-lag read model: pairs each subscription checkpoint with the global-stream head.
		// Requires an IGlobalStreamQuery (registered by a provider such as SqlServer); consumers that
		// resolve it without a provider configured should probe via GetService and fail open.
		builder.Services.TryAddSingleton<IProjectionLagReadModel>(static sp =>
			new ProjectionLagReadModel(
				sp.GetRequiredService<ISubscriptionCheckpointStore>(),
				sp.GetService<IGlobalStreamQuery>(),
				// The subscription this host checkpoints under. Without it the read model can only
				// enumerate subscriptions that have already recorded progress, so a configured
				// projection that has never run is invisible rather than behind.
				sp.GetRequiredService<IOptions<GlobalStreamProjectionOptions>>().Value.ProjectionName,
                sp.GetService<ProjectionCapacity>()));

		// ONE INSTANCE, TWO ENTRY POINTS. The concrete host is registered as a singleton and BOTH the
		// hosted service and the pull API resolve that same object, so a consumer registering both cannot
		// end up with two independent cursors over one subscription. Registering the hosted service
		// directly by type would construct a SECOND instance, which is the defect this shape prevents.
		// Registered by FACTORY, not by implementation type, and that is load-bearing rather than
		// stylistic -- the same reason the outbox registers its processor this way. The host needs an
		// IProjectionRegistry, which arrives with UseEventNotification() and therefore only when at
		// least one projection is registered. An implementation-type descriptor is walked by
		// BuildServiceProvider(validateOnBuild: true), so a host that enabled processing and registered
		// no projection failed THERE, with a raw "Unable to resolve service for type
		// 'IProjectionRegistry'" that names the type but not the call that supplies it -- and it failed
		// before ProjectionProcessingPrerequisiteValidator, which exists to own exactly that message,
		// could speak. A factory descriptor is opaque to that walk, so the fail-fast keeps the
		// explanation. Resolution order is unchanged.
		builder.Services.TryAddSingleton(static sp =>
		{
			// A separate projection process may never resolve a repository or the notification broker.
			// Populate its registry before publishing the processor, rather than relying on a save in
			// this process to initialize the registered projections as a side effect.
			foreach (var configuration in sp.GetServices<EventNotificationServiceCollectionExtensions.IConfigureProjection>())
			{
				configuration.Configure();
			}

			return ActivatorUtilities.CreateInstance<AsyncProjectionProcessingHost>(sp);
		});

		// The pull API for hosts that cannot run a background service -- serverless, above all. Always
		// registered: it costs nothing until called, and a Function app that discovered at deploy time
		// that its projections never advance is the outcome this exists to prevent.
		//
		// It resolves to a COMPOSITE over every registered mode rather than to this host alone. Resolving
		// to the async host directly left Inline projections driven by nothing in such a host, which
		// contradicted the sentence above for the one mode whose consumers were promised read-your-writes.
		ProjectionProcessorRegistration.EnsureRegistered(builder.Services);

		// A processing host with no stream to poll returns immediately, so the application would start,
		// report healthy, and process nothing forever. Turn that silence into a startup failure — the same
		// precondition, and the same argument, as AddProjectionRebuild().
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, ProjectionProcessingPrerequisiteValidator>());
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, ProjectionProcessingPrerequisiteValidator>());

		return builder;
	}

	/// <summary>
	/// Replaces any existing <see cref="ISnapshotStrategy"/> registration with the given descriptor.
	/// This is necessary because <see cref="EventSourcingServiceCollectionExtensions.AddExcaliburEventSourcing(IServiceCollection)"/>
	/// registers <see cref="NoSnapshotStrategy"/> as the default via TryAddSingleton before the
	/// builder action runs. Without replace semantics, all Use*Snapshots methods would be no-ops.
	/// </summary>
	private static void ReplaceSnapshotStrategy(IServiceCollection services, ServiceDescriptor descriptor)
	{
		for (var i = services.Count - 1; i >= 0; i--)
		{
			if (services[i].ServiceType == typeof(ISnapshotStrategy))
			{
				services.RemoveAt(i);
			}
		}

		services.Add(descriptor);

		if (!ReferenceEquals(descriptor.GetImplementationInstance(), NoSnapshotStrategy.Instance))
		{
			TryAddDefaultSnapshotManager(services);
		}
	}

	/// <summary>
	/// Registers the built-in snapshot manager over the registered <see cref="ISnapshotStore"/> unless
	/// the host has registered a manager of its own. Called only when a snapshot trigger is configured,
	/// so a host that configured none keeps loading aggregates without reading a snapshot store.
	/// </summary>
	internal static void TryAddDefaultSnapshotManager(IServiceCollection services) =>
		services.TryAddSingleton<ISnapshotManager>(static sp =>
			new DefaultSnapshotManager(ResolveSnapshotStore(sp)));

	/// <summary>
	/// Resolves the one snapshot store this host has: the keyed <c>default</c> registration a provider
	/// publishes, or failing that the plain <see cref="ISnapshotStore"/> registration a host adds for a
	/// store of its own.
	/// </summary>
	/// <param name="services">The resolving provider.</param>
	/// <returns>The snapshot store, or <see langword="null"/> when the host registered none.</returns>
	/// <remarks>
	/// <para>
	/// <b>The built-in snapshot manager and the erasure contributor both resolve through here, and that is
	/// the property.</b> If they resolved separately they could hold different stores, and an erasure would
	/// delete from one nobody wrote to and report completion.
	/// </para>
	/// <para>
	/// A plain registration counts because it is the obvious way to register a store of one's own, and
	/// ignoring it made that host's snapshots invisible to both: none were written, and none were erased.
	/// </para>
	/// <para>
	/// This cannot loop. The plain registration the core itself adds only forwards to the keyed
	/// <c>default</c> one, and it forwards with a lookup that answers <see langword="null"/> for an absent
	/// key. So when the first lookup here finds nothing, a second one that lands on that forwarder repeats
	/// the same miss and stops. Nothing is registered under the keyed <c>default</c> by the core, because a
	/// provider registers its own there only when the key is free, and a core entry would displace it.
	/// </para>
	/// </remarks>
	internal static ISnapshotStore? ResolveSnapshotStore(IServiceProvider services) =>
		services.GetKeyedService<ISnapshotStore>("default") ?? services.GetService<ISnapshotStore>();

	/// <summary>
	/// Requires every registered projection to be written through a store that records how far the
	/// projection has been folded, so a re-delivered event cannot be applied twice.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>What this buys.</b> A projection is applied by loading it, mutating it and writing it back,
	/// and without a recorded position nothing can tell that an event is being applied a second time. A
	/// handler that assigns a value survives that; one that accumulates — incrementing a total,
	/// appending to a list — double-counts on every redelivery, silently and without bound. The
	/// framework cannot tell the two apart, which is why this is a choice the host makes rather than a
	/// default the framework guesses.
	/// </para>
	/// <para>
	/// <b>It fails at startup rather than degrading.</b> A store without the capability is refused by
	/// name, with the projections that cannot be served. Falling back to the unconditional write would
	/// hand back exactly the defect this prevents, reported as success.
	/// </para>
	/// <para>
	/// Requires the last-applied-position migration for your provider, shipped alongside its other
	/// schema scripts.
	/// </para>
	/// </remarks>
	/// <param name="builder">The event sourcing builder.</param>
	/// <returns>The builder, for chaining.</returns>
	public static IEventSourcingBuilder RequirePositionedProjectionWrites(this IEventSourcingBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, PositionedProjectionWriteValidator>());
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, PositionedProjectionWriteValidator>());

		return builder;
	}

	/// <summary>
	/// Declares that registered projections must establish read visibility before a processed page is
	/// acknowledged.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <returns>The builder for fluent configuration.</returns>
	/// <remarks>
	/// <para>
	/// <b>Call this when the store behind a projection has an asynchronous read path</b> — a
	/// search-backed store that makes a write searchable only after a refresh. Without the declaration a
	/// processor that cannot establish visibility acknowledges the page anyway, so the checkpoint advances
	/// past folds a reader cannot yet see and nothing reports the difference. With it, a store presenting
	/// no barrier is refused: at startup for every registered projection at once, and again per apply for
	/// a sharded store whose capabilities are resolved per call.
	/// </para>
	/// <para>
	/// <b>Most hosts neither need this nor should call it.</b> A relational, document or in-memory store
	/// already satisfies read-your-writes for the primary-key read the apply path performs — there is no
	/// window to close, and declaring a requirement against such a store only adds a startup check that
	/// can never fail. Not calling it leaves behaviour exactly as it was.
	/// </para>
	/// <para>
	/// <b>Not calling it is a statement too.</b> It accepts that a reader may lag the acknowledged
	/// checkpoint. That is correct where the store is immediately consistent and a real, if usually
	/// small, exposure where it is not — which is the reason this is a registration a consumer makes
	/// rather than a default inferred from a store's options. A store's options say what the store can
	/// do; only the registration says what this projection path requires.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(es =>
	/// {
	///     es.AddProjection&lt;OrderSummary&gt;(p => p.Async().When&lt;OrderCreated&gt;((proj, e) => proj.Total++));
	///     es.RequireProjectionVisibilityBarrier();
	/// }));
	/// </code>
	/// </example>
	public static IEventSourcingBuilder RequireProjectionVisibilityBarrier(this IEventSourcingBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.TryAddSingleton<ProjectionVisibilityRequirement>();
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, PositionedProjectionWriteValidator>());
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, PositionedProjectionWriteValidator>());

		return builder;
	}
}
