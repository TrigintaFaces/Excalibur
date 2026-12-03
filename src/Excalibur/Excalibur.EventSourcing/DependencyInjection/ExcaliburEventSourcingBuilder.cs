// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Versioning;
using Excalibur.EventSourcing.Implementation;

using Excalibur.EventSourcing.Snapshots;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// Use Excalibur.EventSourcing as canonical source

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Fluent builder for configuring Excalibur event sourcing services.
/// </summary>
/// <remarks>
/// <para> This builder provides a fluent API for configuring event sourcing infrastructure:
/// <list type="bullet">
/// <item> Repository registration with automatic or explicit factory methods </item>
/// <item> Snapshot strategy configuration (interval, time-based, size-based, composite) </item>
/// <item> Event store and serializer configuration </item>
/// <item> Outbox store integration </item>
/// </list>
/// </para>
/// <para> <b> Usage: </b>
/// <code>
///services.AddExcalibur(x => x.AddEventSourcing(builder =&gt; builder
///.AddRepository&lt;OrderAggregate, Guid&gt;()
///.UseIntervalSnapshots(100)
///.UseSnapshotStrategy&lt;CustomStrategy&gt;()));
/// </code>
/// </para>
/// </remarks>
public class ExcaliburEventSourcingBuilder : IEventSourcingBuilder
{
	/// <summary>
	/// Initializes a new instance of the <see cref="ExcaliburEventSourcingBuilder" /> class.
	/// </summary>
	/// <param name="services"> The service collection to configure. </param>
	public ExcaliburEventSourcingBuilder(IServiceCollection services)
	{
		Services = services ?? throw new ArgumentNullException(nameof(services));

		// GUARANTEE THAT ITenantContext RESOLVES. The repository factories below take it as an OPTIONAL
		// dependency (sp.GetService<ITenantContext>()), and a null there is not a benign default: the
		// repository addresses one tenant partition when a context is registered and a DIFFERENT one when
		// it is not, so rows written in either state are invisible in the other -- silently, with no error
		// on the write or the read. A host that registered event sourcing and no tenant context reached
		// that state through the ordinary dependency-injection path, with no direct construction.
		//
		// THIS MATCHES WHAT AddOutbox AND AddInbox ALREADY DO (DeliveryServiceCollectionExtensions.cs:49
		// and :104), so the consistency guard this activates is already the norm for any composition using
		// either of those. Event sourcing was the gap, not the exception.
		//
		// AddDefaultTenantContext is TryAdd-based, so a consumer's own ITenantContext still wins. It also
		// registers TenantContextConsistencyValidator, which refuses -- at start-up -- a resolving tenant
		// context while RequireTenant is false. That refusal is the point: it is the arrangement that
		// applies the single-tenant schema while routing several tenants through the same keyed rows.
		_ = Services.AddDefaultTenantContext();
	}

	/// <summary>
	/// Gets the service collection being configured.
	/// </summary>
	public IServiceCollection Services { get; }

	/// <summary>
	/// Registers an event-sourced repository for an aggregate type with string keys.
	/// </summary>
	/// <typeparam name="TAggregate"> The aggregate type with string identifier. </typeparam>
	/// <param name="aggregateFactory"> Factory function to create aggregate instances from a string key. </param>
	/// <param name="configureOptions"> Optional per-aggregate repository configuration (e.g., outbox staging strategy). </param>
	/// <returns> The builder for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// This method registers an <see cref="IEventSourcedRepository{TAggregate}" /> that automatically upcasts events during aggregate
	/// replay when <see cref="UpcastingOptions.EnableAutoUpcastOnReplay" /> is enabled and <see cref="IUpcastingPipeline" /> is registered.
	/// </para>
	/// </remarks>
	public IEventSourcingBuilder AddRepository<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TAggregate>(
		Func<string, TAggregate> aggregateFactory,
		Action<EventSourcedRepositoryOptions>? configureOptions = null)
		where TAggregate : class, Domain.Model.IAggregateRoot<string>, Domain.Model.IAggregateSnapshotSupport
	{
		ArgumentNullException.ThrowIfNull(aggregateFactory);
		AggregateStreamIdentity.Require<TAggregate, string>();

		if (configureOptions is not null)
		{
			_ = Services.Configure(typeof(TAggregate).Name, configureOptions);
		}

		EventSourcingServiceCollectionExtensions.AddEventDataEncoder(Services);
		// Lets the start-up check see this repository's own staging choice, not only the host-wide one.
		_ = Services.AddSingleton(new RepositoryStagingRegistration(typeof(TAggregate).Name, configureOptions));
		Services.TryAddSingleton<IEventSourcedRepository<TAggregate>>(sp =>
		{
			var opts = ResolveRepositoryOptions<TAggregate>(sp, configureOptions);
			return new EventSourcedRepository<TAggregate>(
				sp.GetRequiredKeyedService<IEventStore>("default"),
				sp.GetRequiredService<IEventSerializer>(),
				aggregateFactory,
				opts,
				autoSnapshotOptions: sp.GetService<IOptionsMonitor<AutoSnapshotOptions>>(),
				upcastingPipeline: StoredEventResolver.ReplayPipeline(sp),
				snapshotManager: sp.GetService<ISnapshotManager>(),
				snapshotStrategy: sp.GetService<ISnapshotStrategy>(),
				transactionalOutboxWriter: sp.GetService<ITransactionalOutboxWriter>(),
				outboxStore: sp.GetKeyedService<IOutboxStore>("default"),
				snapshotVersionManager: sp.GetService<SnapshotVersionManager>(),
				eventNotificationBroker: sp.GetService<IEventNotificationBroker>(),
                outboxPayloadSerializer: sp.GetService<IPayloadSerializer>(),
                tenantContext: sp.GetRequiredService<ITenantContext>())
            {
                TransactionalProjections = sp.GetService<ITransactionalProjectionCoordinator>(),
                EventDataEncoder = sp.GetRequiredService<EventDataEncoder>(),
                OutboxRegisteredThatCannotBeStagedThrough = OutboxCannotBeStagedThrough(sp),
            };
		});

		return this;
	}

	/// <summary>
	/// Registers an event-sourced repository for an aggregate type with generic key type.
	/// </summary>
	/// <typeparam name="TAggregate"> The aggregate type. </typeparam>
	/// <typeparam name="TKey"> The key type for the aggregate. </typeparam>
	/// <param name="aggregateFactory"> Factory function to create aggregate instances from a key. </param>
	/// <param name="configureOptions"> Optional per-aggregate repository configuration (e.g., outbox staging strategy). </param>
	/// <returns> The builder for fluent configuration. </returns>
	/// <remarks> Use this method for aggregates with non-string keys (e.g., Guid, int). </remarks>
	public IEventSourcingBuilder AddRepository<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TAggregate, TKey>(
		Func<TKey, TAggregate> aggregateFactory,
		Action<EventSourcedRepositoryOptions>? configureOptions = null)
		where TAggregate : class, Domain.Model.IAggregateRoot<TKey>, Domain.Model.IAggregateSnapshotSupport
		where TKey : notnull
	{
		ArgumentNullException.ThrowIfNull(aggregateFactory);
		AggregateStreamIdentity.Require<TAggregate, TKey>();

		EventSourcingServiceCollectionExtensions.AddEventDataEncoder(Services);
		// Lets the start-up check see this repository's own staging choice, not only the host-wide one.
		_ = Services.AddSingleton(new RepositoryStagingRegistration(typeof(TAggregate).Name, configureOptions));
		Services.TryAddSingleton<IEventSourcedRepository<TAggregate, TKey>>(sp =>
		{
			var opts = ResolveRepositoryOptions<TAggregate>(sp, configureOptions);
			return new EventSourcedRepository<TAggregate, TKey>(
				sp.GetRequiredKeyedService<IEventStore>("default"),
				sp.GetRequiredService<IEventSerializer>(),
				aggregateFactory,
				opts,
				autoSnapshotOptions: sp.GetService<IOptionsMonitor<AutoSnapshotOptions>>(),
				upcastingPipeline: StoredEventResolver.ReplayPipeline(sp),
				snapshotManager: sp.GetService<ISnapshotManager>(),
				snapshotStrategy: sp.GetService<ISnapshotStrategy>(),
				transactionalOutboxWriter: sp.GetService<ITransactionalOutboxWriter>(),
				outboxStore: sp.GetKeyedService<IOutboxStore>("default"),
				snapshotVersionManager: sp.GetService<SnapshotVersionManager>(),
				eventNotificationBroker: sp.GetService<IEventNotificationBroker>(),
                outboxPayloadSerializer: sp.GetService<IPayloadSerializer>(),
                tenantContext: sp.GetRequiredService<ITenantContext>())
            {
                TransactionalProjections = sp.GetService<ITransactionalProjectionCoordinator>(),
                EventDataEncoder = sp.GetRequiredService<EventDataEncoder>(),
                OutboxRegisteredThatCannotBeStagedThrough = OutboxCannotBeStagedThrough(sp),
            };
		});

		return this;
	}

	/// <summary>
	/// Registers an event-sourced repository for an aggregate type that implements <see cref="Domain.Model.IAggregateRoot{TAggregate, TKey}" /> with static
	/// factory methods.
	/// </summary>
	/// <typeparam name="TAggregate"> The aggregate type implementing <see cref="Domain.Model.IAggregateRoot{TAggregate, TKey}" />. </typeparam>
	/// <typeparam name="TKey"> The key type for the aggregate. </typeparam>
	/// <returns> The builder for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// This overload automatically uses the <c> static Create(TKey) </c> method from <see cref="Domain.Model.IAggregateRoot{TAggregate, TKey}" /> to create
	/// aggregate instances. No factory function is required.
	/// </para>
	/// <para> <b> Usage: </b>
	/// <code>
	///services.AddExcalibur(x => x.AddEventSourcing(builder =&gt; builder
	///.AddRepository&lt;OrderAggregate, Guid&gt;()));  // Uses OrderAggregate.Create(id)
	/// </code>
	/// </para>
	/// </remarks>
	public IEventSourcingBuilder AddRepository<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TAggregate, TKey>()
		where TAggregate : class, Domain.Model.IAggregateRoot<TAggregate, TKey>, Domain.Model.IAggregateSnapshotSupport
		where TKey : notnull
	{
		return AddRepository<TAggregate, TKey>(TAggregate.Create);
	}

	/// <inheritdoc/>
	public IEventSourcingBuilder UseEventStore<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TEventStore>()
		where TEventStore : class, IEventStore
	{
		_ = Services.AddKeyedSingleton<IEventStore, TEventStore>("default");
		return this;
	}

	/// <inheritdoc />
	public IEventSourcingBuilder RegisterEventTypes<TEvent>()
	{
		_ = Services.AddEventTypes<TEvent>();
		return this;
	}

	/// <inheritdoc />
	public IEventSourcingBuilder RegisterEventTypes(params Type[] eventTypes)
	{
		_ = Services.AddEventTypes(eventTypes);
		return this;
	}

	/// <inheritdoc />
	public IEventSourcingBuilder RegisterEventTypeAlias(string storedTypeName, Type eventType)
	{
		_ = Services.AddEventTypeAlias(storedTypeName, eventType);
		return this;
	}

	/// <inheritdoc />
	[RequiresUnreferencedCode("Scans the assembly for IDomainEvent types via reflection, which is not trim-safe. Use RegisterEventTypes<TEvent>() or RegisterEventTypes(params Type[]) for a trim/AOT-safe path.")]
	public IEventSourcingBuilder RegisterEventTypesFromAssembly(System.Reflection.Assembly assembly)
	{
		_ = Services.AddEventTypesFromAssembly(assembly);
		return this;
	}

	/// <summary>
	/// The default <see cref="EventSourcedRepositoryOptions.TargetSnapshotVersion" />, shared with
	/// <see cref="SnapshotUpgradingOptions.CurrentSnapshotVersion" />. A value equal to this default
	/// carries no intent, so it never overrides a more specific source.
	/// </summary>
	private const int DefaultTargetSnapshotVersion = 1;

	/// <summary>
	/// Resolves repository options, folding the framework-wide <see cref="SnapshotUpgradingOptions" /> in as
	/// defaults, then the <see cref="EventSourcedRepositoryOptions" /> global registration, then the per-aggregate override.
	/// </summary>
	/// <remarks>
	/// The enabling flag COMBINES (logical OR) across sources rather than overwrite, so registering the dedicated
	/// <see cref="EventSourcedRepositoryOptions" /> can never silently turn off what
	/// <see cref="SnapshotUpgradingOptions" /> already turned on.
	/// </remarks>
	// A change-feed outbox declares the staging capability and registers no IOutboxStore, so the repository is
	// handed no store and would otherwise treat the host as having no outbox at all.
	private static bool OutboxCannotBeStagedThrough(IServiceProvider sp) =>
		sp.GetService<IServiceProviderIsService>() is { } isService
		&& isService.IsService(typeof(Excalibur.Dispatch.Outbox.IOutboxStagingCapability));

	private static IOptions<EventSourcedRepositoryOptions> ResolveRepositoryOptions<TAggregate>(
		IServiceProvider sp,
		Action<EventSourcedRepositoryOptions>? configureOptions)
	{
		var snapshotUpgradingOptions = sp.GetService<IOptions<SnapshotUpgradingOptions>>()?.Value;

		var options = new EventSourcedRepositoryOptions
		{
			EnableAutoSnapshotUpgrade = snapshotUpgradingOptions?.EnableAutoUpgradeOnLoad ?? false,
			TargetSnapshotVersion = snapshotUpgradingOptions?.CurrentSnapshotVersion ?? DefaultTargetSnapshotVersion,
		};

		var globalOptions = sp.GetService<IOptions<EventSourcedRepositoryOptions>>()?.Value;
		if (globalOptions is not null)
		{
			options.EnableAutoSnapshotUpgrade |= globalOptions.EnableAutoSnapshotUpgrade;
			if (globalOptions.TargetSnapshotVersion != DefaultTargetSnapshotVersion)
			{
				options.TargetSnapshotVersion = globalOptions.TargetSnapshotVersion;
			}

			options.OutboxStagingStrategy = globalOptions.OutboxStagingStrategy;
		}

		// Apply per-aggregate overrides last, so they win outright over both folded sources.
		configureOptions?.Invoke(options);

		return Microsoft.Extensions.Options.Options.Create(options);
	}
}

/// <summary>
/// Builder for creating composite snapshot strategies.
/// </summary>
public sealed class CompositeSnapshotStrategyBuilder
{
	private readonly List<ISnapshotStrategy> _strategies = [];
	private bool _requireAll;

	/// <summary>
	/// Adds an interval-based snapshot strategy.
	/// </summary>
	/// <param name="eventInterval"> The number of events between snapshots. Default: 100. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public CompositeSnapshotStrategyBuilder AddIntervalStrategy(int eventInterval = 100)
	{
		_strategies.Add(new IntervalSnapshotStrategy(eventInterval));
		return this;
	}

	/// <summary>
	/// Adds a time-based snapshot strategy.
	/// </summary>
	/// <param name="timeInterval"> The time interval between snapshots. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public CompositeSnapshotStrategyBuilder AddTimeBasedStrategy(TimeSpan timeInterval)
	{
		_strategies.Add(new TimeBasedSnapshotStrategy(timeInterval));
		return this;
	}

	/// <summary>
	/// Adds a size-based snapshot strategy.
	/// </summary>
	/// <param name="maxSizeInBytes"> The maximum size in bytes before creating a snapshot. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public CompositeSnapshotStrategyBuilder AddSizeBasedStrategy(long maxSizeInBytes)
	{
		_strategies.Add(new SizeBasedSnapshotStrategy(maxSizeInBytes));
		return this;
	}

	/// <summary>
	/// Sets whether all strategies must agree to create a snapshot.
	/// </summary>
	/// <param name="requireAll"> True if all strategies must agree; otherwise, any strategy triggers snapshot. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public CompositeSnapshotStrategyBuilder RequireAll(bool requireAll = true)
	{
		_requireAll = requireAll;
		return this;
	}

	/// <summary>
	/// Builds the composite snapshot strategy.
	/// </summary>
	/// <returns> The configured composite snapshot strategy. </returns>
	public ISnapshotStrategy Build()
	{
		var mode = _requireAll
			? CompositeSnapshotStrategy.CompositeMode.All
			: CompositeSnapshotStrategy.CompositeMode.Any;
		return new CompositeSnapshotStrategy(mode, [.. _strategies]);
	}
}
