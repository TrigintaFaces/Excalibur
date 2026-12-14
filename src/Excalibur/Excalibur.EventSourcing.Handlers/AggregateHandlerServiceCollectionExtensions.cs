// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Handlers;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering aggregate-handler Deciders.
/// </summary>
public static class AggregateHandlerServiceCollectionExtensions
{
    /// <summary>Registers an aggregate decision handler that returns the committed save result.</summary>
    /// <typeparam name="TAggregate">The event-sourced aggregate type.</typeparam>
    /// <typeparam name="TKey">The aggregate identifier type.</typeparam>
    /// <typeparam name="TMessage">The command declaring a <see cref="SaveResult"/> response.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="resolveId">Resolves the aggregate identity from the command.</param>
    /// <param name="decide">Invokes domain methods that raise events; it does not persist directly.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// The response preserves the repository's committed version, optional session token and projection
    /// attestation. A no-event decision returns the repository's no-write result. Missing aggregates,
    /// concurrency conflicts and cancellation retain their normal repository semantics. The scoped
    /// handler uses statically compiled invocation; no process-wide invoker registration is required.
    /// This registration does not itself stage or publish outgoing messages.
    /// </remarks>
    public static IServiceCollection AddAggregateHandlerWithResult<TAggregate, TKey, TMessage>(
        this IServiceCollection services,
        Func<TMessage, TKey> resolveId,
        Func<TAggregate, TMessage, CancellationToken, Task> decide)
        where TAggregate : class, IAggregateRoot<TKey>, IAggregateSnapshotSupport
        where TKey : notnull
        where TMessage : IDispatchAction<SaveResult>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolveId);
        ArgumentNullException.ThrowIfNull(decide);
        RejectIncompatibleHandler<TMessage>(services, returnsResult: true);
        services.TryAddSingleton(new AggregateHandlerDefinition<TAggregate, TKey, TMessage>(resolveId, decide));
        services.TryAddScoped<IActionHandler<TMessage, SaveResult>, AggregateResultHandler<TAggregate, TKey, TMessage>>();

        // The handler registered above returns SaveResult on every instantiation -- the TMessage
        // constraint on this method guarantees it -- so the result contract this framework owns is
        // registered here rather than being required of the caller. The call is statically typed
        // (no reflection, trimming- and AOT-safe), idempotent across repeated registrations, and
        // runs once during startup, so it adds nothing to per-message cost.
        ResultFactoryRegistry.RegisterFactory<SaveResult>();
        return services;
    }

	/// <summary>
	/// Registers a Decider that routes <typeparamref name="TMessage"/> to an event-sourced
	/// aggregate: resolve identity, load, decide, then save with optimistic concurrency.
	/// </summary>
	/// <typeparam name="TAggregate">The event-sourced aggregate type.</typeparam>
	/// <typeparam name="TKey">The aggregate identifier type.</typeparam>
	/// <typeparam name="TMessage">The dispatched message (command) type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="resolveId">Resolves the aggregate identity from the message.</param>
	/// <param name="decide">
	/// The domain decision applied to the loaded aggregate. It invokes domain methods that raise the
	/// aggregate's own events; it does not persist directly.
	/// </param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// The identity resolver and decision are supplied here rather than reflected off the message,
	/// so the registration is AOT-safe (no runtime code generation). The handler resolves its
	/// <see cref="IEventSourcedRepository{TAggregate, TKey}"/> from the container. A message that
	/// targets a missing aggregate surfaces as <see cref="Excalibur.Data.ResourceNotFoundException"/>;
	/// a stale write surfaces as <see cref="Excalibur.Data.ConcurrencyException"/>.
	/// </remarks>
	public static IServiceCollection AddAggregateHandler<TAggregate, TKey, TMessage>(
		this IServiceCollection services,
		Func<TMessage, TKey> resolveId,
		Func<TAggregate, TMessage, CancellationToken, Task> decide)
		where TAggregate : class, IAggregateRoot<TKey>, IAggregateSnapshotSupport
		where TKey : notnull
		where TMessage : IDispatchAction
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(resolveId);
		ArgumentNullException.ThrowIfNull(decide);
		RejectIncompatibleHandler<TMessage>(services, returnsResult: false);

		// Registered by implementation TYPE, not by a factory closure. The handler index is built from
		// ServiceDescriptor.ImplementationType and ImplementationInstance; a factory registration supplies
		// neither, so a handler registered that way contributes no index entry and the dispatcher cannot
		// find it -- the message is dispatched to nothing. The two values that cannot be resolved from the
		// container, the identity resolver and the decision, travel as a registered definition instead of
		// as captured arguments, which is what makes the type-based registration possible.
		services.TryAddSingleton(
			new AggregateHandlerDefinition<TAggregate, TKey, TMessage>(resolveId, decide));

		services.TryAddScoped<IActionHandler<TMessage>, AggregateHandler<TAggregate, TKey, TMessage>>();

		return services;
	}

    private static void RejectIncompatibleHandler<TMessage>(IServiceCollection services, bool returnsResult)
    {
        var incompatibleDefinition = returnsResult ? typeof(IActionHandler<>) : typeof(IActionHandler<,>);
        foreach (var descriptor in services)
        {
            var serviceType = descriptor.ServiceType;
            if (serviceType.IsGenericType && !serviceType.ContainsGenericParameters
                && serviceType.GetGenericTypeDefinition() == incompatibleDefinition
                && serviceType.GenericTypeArguments[0] == typeof(TMessage))
            {
                throw new InvalidOperationException($"Command '{typeof(TMessage)}' already has an incompatible void or result handler. Register one handler shape per command.");
            }
        }
    }
}
