// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers closed handler types while preserving context-binding metadata for Native AOT.</summary>
/// <remarks>
/// Dispatch resolves the concrete handler registration. As with ordinary implementation-type DI descriptors,
/// interface and concrete resolutions are independent. An existing concrete registration is preserved.
/// These closed registrations also publish their compiled invocation contracts. Existing explicit manual
/// invokers retain precedence. These helpers do not discover assemblies or generate code at runtime.
/// </remarks>
public static class TypedHandlerServiceCollectionExtensions
{
	/// <summary>Registers a handler for an action with no response.</summary>
	/// <typeparam name="TAction">The action type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="lifetime">The handler lifetime, unless its concrete registration already exists.</param>
	/// <returns>The service collection.</returns>
	public static IServiceCollection AddActionHandler<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] THandler>(
		this IServiceCollection services, ServiceLifetime lifetime = ServiceLifetime.Transient)
		where TAction : IDispatchAction
		where THandler : class, IActionHandler<TAction>
	{
		ValidateRegistration(services, lifetime);
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<TAction, THandler>();
		return AddTypedHandler<IActionHandler<TAction>, THandler>(services, lifetime);
	}

	/// <summary>Registers a handler for an action with a response.</summary>
	/// <typeparam name="TAction">The action type.</typeparam>
	/// <typeparam name="TResponse">The response type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="lifetime">The handler lifetime, unless its concrete registration already exists.</param>
	/// <returns>The service collection.</returns>
	public static IServiceCollection AddActionHandler<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TAction, TResponse,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] THandler>(
		this IServiceCollection services, ServiceLifetime lifetime = ServiceLifetime.Transient)
		where TAction : IDispatchAction<TResponse>
		where THandler : class, IActionHandler<TAction, TResponse>
	{
		ValidateRegistration(services, lifetime);
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<TAction, THandler, TResponse>();
		return AddTypedHandler<IActionHandler<TAction, TResponse>, THandler>(services, lifetime);
	}

	/// <summary>Registers a handler for an event.</summary>
	/// <typeparam name="TEvent">The event type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="lifetime">The handler lifetime, unless its concrete registration already exists.</param>
	/// <returns>The service collection.</returns>
	public static IServiceCollection AddEventHandler<TEvent,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] THandler>(
		this IServiceCollection services, ServiceLifetime lifetime = ServiceLifetime.Transient)
		where TEvent : IDispatchEvent
		where THandler : class, IEventHandler<TEvent>
	{
		ValidateRegistration(services, lifetime);
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<TEvent, THandler>();
		return AddTypedHandler<IEventHandler<TEvent>, THandler>(services, lifetime);
	}

	/// <summary>Registers a handler for a document.</summary>
	/// <typeparam name="TDocument">The document type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="lifetime">The handler lifetime, unless its concrete registration already exists.</param>
	/// <returns>The service collection.</returns>
	public static IServiceCollection AddDocumentHandler<TDocument,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] THandler>(
		this IServiceCollection services, ServiceLifetime lifetime = ServiceLifetime.Transient)
		where TDocument : IDispatchDocument
		where THandler : class, IDocumentHandler<TDocument>
	{
		ValidateRegistration(services, lifetime);
		PrecompiledDirectDispatchRegistry.RegisterDocumentHandler<TDocument, THandler>();
		return AddTypedHandler<IDocumentHandler<TDocument>, THandler>(services, lifetime);
	}

	/// <summary>Registers a dispatch behaviour that wraps the handler call for one action type.</summary>
	/// <typeparam name="TMessage">The action type.</typeparam>
	/// <typeparam name="TResponse">The response type.</typeparam>
	/// <typeparam name="TBehavior">The behaviour type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection.</returns>
	/// <remarks>
	/// The behaviour is a singleton composed into the action's handler slot once per container, in registration
	/// order (the first registered is outermost). Registering the same behaviour for the same action again has no
	/// effect. Framework invokers require a compiled invocation registration with the declared response
	/// contract. A custom invoker can use a provider-owned slot with a prebound compiled response factory.
	/// A behavior continuation binds that invocation's selected registration; repeated calls invoke the
	/// handler independently.
	/// </remarks>
	public static IServiceCollection AddDispatchBehavior<TMessage, TResponse,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior>(
		this IServiceCollection services)
		where TMessage : IDispatchAction<TResponse>
		where TBehavior : class, IDispatchBehavior<TMessage, TResponse>
	{
		ArgumentNullException.ThrowIfNull(services);
		services.TryAddSingleton<TBehavior>();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<DispatchBehaviorRegistration, DispatchBehaviorRegistration<TMessage, TResponse, TBehavior>>());
		return services;
	}

	private static void ValidateRegistration(IServiceCollection services, ServiceLifetime lifetime)
	{
		ArgumentNullException.ThrowIfNull(services);
		if (!Enum.IsDefined(lifetime))
		{
			throw new ArgumentOutOfRangeException(nameof(lifetime));
		}
	}

	private static IServiceCollection AddTypedHandler<TService,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] THandler>(
		IServiceCollection services, ServiceLifetime lifetime)
		where TService : class
		where THandler : class, TService
	{
		ArgumentNullException.ThrowIfNull(services);
		if (!Enum.IsDefined(lifetime))
		{
			throw new ArgumentOutOfRangeException(nameof(lifetime));
		}

		// Displace the framework scan's OWN registration, and nothing else. The discriminator is PROVENANCE,
		// not whether the caller typed a lifetime: a consumer who registered this handler themselves -- as a
		// type, a factory, or a configured INSTANCE -- keeps what they registered, because the TryAdd below
		// then finds it and yields exactly as it always has. Replacing on explicitness instead would discard
		// a consumer's own instance and substitute type activation.
		RemoveScannedRegistration(services, typeof(THandler));
		services.TryAdd(new ServiceDescriptor(typeof(THandler), typeof(THandler), lifetime));
		services.Add(new PreservedHandlerServiceDescriptor(typeof(TService), typeof(THandler), lifetime));
		return services;
	}

	/// <summary>
	/// Removes the concrete handler registration the framework's own assembly scan made, if it is still the
	/// one in place.
	/// </summary>
	/// <remarks>
	/// Walks backwards because it removes while iterating, and removes every match rather than the first so
	/// a repeated scan cannot leave one behind. A consumer's registration is never a
	/// <see cref="ScannedHandlerServiceDescriptor"/>, so this cannot reach one.
	/// </remarks>
	private static void RemoveScannedRegistration(IServiceCollection services, Type handlerType)
	{
		for (var index = services.Count - 1; index >= 0; index--)
		{
			if (services[index] is ScannedHandlerServiceDescriptor scanned && scanned.ServiceType == handlerType)
			{
				services.RemoveAt(index);
			}
		}
	}
}
