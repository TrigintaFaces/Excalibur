// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;
using Excalibur.Dispatch.Outbox;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Implementation;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Validates, at startup, that every registered event-sourced repository can do what its staging strategy will
/// ask of the registered outbox at the first save of an aggregate that raised an integration event.
/// </summary>
/// <remarks>
/// <para>
/// A repository stages integration events through <see cref="IOutboxPreparer"/> when its strategy is
/// <see cref="OutboxStagingStrategy.EventuallyConsistent"/>, whether that was chosen explicitly or resolved from
/// the default <see cref="OutboxStagingStrategy.Auto"/> because an outbox store is registered. A store that does
/// not offer the capability would let the host start and then throw at that save, so it is refused here, naming
/// the aggregate, the store and the setting.
/// </para>
/// <para>
/// A change-feed outbox (Cosmos DB, DynamoDB, Firestore) registers no <see cref="IOutboxStore"/>, so
/// <see cref="OutboxStagingStrategy.Auto"/> resolves to <see cref="OutboxStagingStrategy.Deferred"/> beside it and
/// the save would succeed while the integration event is staged nowhere. That is refused here too, unless the
/// repository states <see cref="OutboxStagingStrategy.Deferred"/> itself.
/// </para>
/// <para>
/// A repository that stages also needs a registered <c>IPayloadSerializer</c> to frame the integration event;
/// its absence is refused here for the same reason.
/// </para>
/// <para>
/// A host is refused only when it is known to be broken: at least one integration event type must be registered
/// with the event type registry. A host whose registered events include no integration event starts as it always
/// did, because nothing it can save would ask the outbox for anything. When the registry cannot enumerate its
/// types, or none is registered, the question cannot be answered, so the host starts and one warning says what
/// the first such save would do.
/// </para>
/// <para>
/// The check reads each repository's own strategy (the host-wide options with the per-aggregate overrides
/// applied), and resolves <see cref="OutboxStagingStrategy.Auto"/> with the same rule the repository uses. It
/// runs once at start-up and uses no reflection. It asks the outbox store for the capability, which constructs
/// the store the first save would have constructed.
/// </para>
/// </remarks>
internal sealed partial class EventSourcedRepositoryStagingCapabilityValidator : IValidateOptions<EventSourcedRepositoryOptions>
{
	private const string Remedies =
		$"Set {nameof(EventSourcedRepositoryOptions)}.{nameof(EventSourcedRepositoryOptions.OutboxStagingStrategy)} " +
		"to OutboxStagingStrategy.Deferred and publish integration events yourself, or to " +
		"OutboxStagingStrategy.Transactional with a transactional event store and outbox writer, or use an outbox " +
		$"store that offers {nameof(IOutboxPreparer)}: the SQL Server and in-memory stores do once you add " +
		"services.AddOutboxMetadataSerialization(new OutboxMetadataSerialization(options => new YourJsonContext(options))).";

	private readonly IServiceProvider _serviceProvider;

	/// <summary>
	/// Initializes a new instance of the <see cref="EventSourcedRepositoryStagingCapabilityValidator"/> class.
	/// </summary>
	/// <param name="serviceProvider">
	/// The service provider, used to probe for the optionally-registered <see cref="IOutboxStore"/>.
	/// </param>
	public EventSourcedRepositoryStagingCapabilityValidator(IServiceProvider serviceProvider) =>
		_serviceProvider = serviceProvider;

	/// <inheritdoc/>
	public ValidateOptionsResult Validate(string? name, EventSourcedRepositoryOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		// The host-wide explicit choice with no store is refused whatever the host stores: the consumer asked
		// for staging by name and there is nowhere to stage.
		if (options.OutboxStagingStrategy == OutboxStagingStrategy.EventuallyConsistent
			&& _serviceProvider.GetKeyedService<IOutboxStore>("default") is null)
		{
			return ValidateOptionsResult.Fail(NoStore);
		}

		string? problem = null;
		if (options.OutboxStagingStrategy == OutboxStagingStrategy.EventuallyConsistent)
		{
			problem = Refusal(aggregate: null, options.OutboxStagingStrategy);
		}

		foreach (var repository in _serviceProvider.GetServices<RepositoryStagingRegistration>())
		{
			if (problem is not null)
			{
				break;
			}

			// Same fold the repository factory applies: host-wide strategy, then the per-aggregate override.
			var own = new EventSourcedRepositoryOptions { OutboxStagingStrategy = options.OutboxStagingStrategy };
			repository.Configure?.Invoke(own);
			problem = Refusal(repository.AggregateName, own.OutboxStagingStrategy);
		}

		if (problem is null)
		{
			return ValidateOptionsResult.Success;
		}

		// Refuse only a host KNOWN to be broken: one that can store an integration event.
		var registered = _serviceProvider.GetService<IEventTypeRegistry>()?.RegisteredEventTypes;
		if (registered is null || registered.Count == 0)
		{
			// Unknown, not "none": a registry that cannot enumerate, or a serializer that needs no registration.
			if (_serviceProvider.GetService<ILogger<EventSourcedRepositoryStagingCapabilityValidator>>() is { } logger)
			{
				LogCannotTellWhetherIntegrationEventsAreStored(logger, problem);
			}

			return ValidateOptionsResult.Success;
		}

		foreach (var eventType in registered)
		{
			if (typeof(IIntegrationEvent).IsAssignableFrom(eventType))
			{
				return ValidateOptionsResult.Fail(
					$"{problem} The integration event type {eventType.Name} is registered, so this host can save one.");
			}
		}

		return ValidateOptionsResult.Success;
	}

	[LoggerMessage(LogLevel.Warning,
		"The event type registry cannot say whether this host stores integration events, so the host was not " +
		"refused at start-up. If it does: {Problem}")]
	private static partial void LogCannotTellWhetherIntegrationEventsAreStored(ILogger logger, string problem);

	private string? Refusal(string? aggregate, OutboxStagingStrategy configured)
	{
		// Deferred stages nothing, so there is nothing it could fail to do.
		if (configured == OutboxStagingStrategy.Deferred)
		{
			return null;
		}

		// Registration, not resolution, for the transactional pair: the event store may be scoped.
		var isService = _serviceProvider.GetService<IServiceProviderIsService>();
		var hasTransactionalPair = isService is not null
			&& isService.IsService(typeof(ITransactionalOutboxWriter))
			&& isService.IsService(typeof(TransactionalEventStoreMarker));

		// The keyed "default" store is the one the repository factory hands the repository. It is asked for only
		// when the answer depends on it, so a host on the transactional pair constructs nothing here.
		var outboxStore = configured == OutboxStagingStrategy.Transactional
			|| (configured == OutboxStagingStrategy.Auto && hasTransactionalPair)
			? null
			: _serviceProvider.GetKeyedService<IOutboxStore>("default");
		var subject = aggregate is null ? "The host" : $"The event-sourced repository for {aggregate}";
		var resolved = OutboxStagingResolution.Resolve(configured, hasTransactionalPair, outboxStore is not null);
		var setting = configured == resolved
			? $"OutboxStagingStrategy.{configured}"
			: $"OutboxStagingStrategy.{configured}, which resolves to {resolved} here";

		if (resolved == OutboxStagingStrategy.EventuallyConsistent)
		{
			if (outboxStore is null)
			{
				return NoStore;
			}

			if (outboxStore.GetService(typeof(IOutboxPreparer)) is not IOutboxPreparer)
			{
				return $"{subject} is on {setting}, and the registered outbox store ({StoreName(outboxStore)}) does " +
					$"not offer {nameof(IOutboxPreparer)}, which this strategy stages through. Saving an aggregate " +
					$"that raised an integration event would throw. {Remedies}";
			}
		}

		// Both staging strategies frame the integration event with the registered payload serializer.
		if (resolved != OutboxStagingStrategy.Deferred)
		{
			return isService?.IsService(typeof(IPayloadSerializer)) == false
				? $"{subject} is on {setting}, which stages integration events, and no {nameof(IPayloadSerializer)} " +
				  "is registered to frame them. Saving an aggregate that raised an integration event would throw. " +
				  "Add services.AddPluggableSerializer(SerializerIds.SystemTextJson, " +
				  "SystemTextJsonSerializer.Create(YourJsonContext.Default), setAsCurrent: true), or set " +
				  $"{nameof(EventSourcedRepositoryOptions)}.{nameof(EventSourcedRepositoryOptions.OutboxStagingStrategy)} " +
				  "to OutboxStagingStrategy.Deferred and publish integration events yourself."
				: null;
		}

		// Auto beside a change-feed outbox: nothing would throw, and nothing would be staged.
		return isService?.IsService(typeof(IOutboxStagingCapability)) == true
			? $"{subject} is on {setting}, because the registered outbox is a change-feed store (Cosmos DB, " +
			  "DynamoDB or Firestore) that the repository cannot stage through. An aggregate that raised an " +
			  $"integration event would be saved and the event would never be staged. {Remedies}"
			: null;
	}

	// The COMPOSITION, naming every decorator around the registered store as well as the store itself.
	//
	// WHY NOT JUST THE INNER STORE. This name appears in a refusal that says the store does not offer a
	// capability, and the capability is resolved from the OUTER object. A decorator may deliberately
	// withhold a capability its inner store has -- capability resolution on a confidentiality decorator is
	// deny-by-default, so withholding is its designed behaviour rather than a fault. Unwrapping to the
	// innermost store therefore attributed the refusal to the one component that DID have the capability,
	// sending a consumer to a provider's source over a decorator they added one line to enable. Naming the
	// chain is decidable here and true: what lacks the capability is the composition.
	private static string StoreName(IOutboxStore store)
	{
		var chain = new List<string>();
		object current = store;
		while (current is IStoreDecorator { InnerStore: { } inner })
		{
			chain.Add(current.GetType().Name);
			current = inner;
		}

		chain.Add(current.GetType().Name);

		// Outermost first, which is resolution order: the first name is the object that answered null.
		return string.Join(" over ", chain);
	}

	private const string NoStore =
		"OutboxStagingStrategy.EventuallyConsistent was explicitly configured but no IOutboxStore is registered. " +
		"EventuallyConsistent staging requires an outbox store to persist integration events for at-least-once " +
		"delivery after the event append commits; without one the repository would silently skip staging and the " +
		"integration events would be lost with no diagnostic. Register an IOutboxStore that offers " +
		$"{nameof(IOutboxPreparer)}, or use OutboxStagingStrategy.Transactional or Deferred.";
}
