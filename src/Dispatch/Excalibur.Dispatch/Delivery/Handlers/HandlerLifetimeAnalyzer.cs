// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Analyzes handler constructor dependencies to determine if a transient handler can be safely
/// promoted to singleton registration. Follows the ASP.NET Core minimal API pattern where
/// stateless handlers are effectively singleton for optimal dispatch performance.
/// </summary>
internal static class HandlerLifetimeAnalyzer
{
	/// <summary>
	/// Handler interface generic type definitions eligible for singleton promotion.
	/// </summary>
	private static readonly Type[] HandlerInterfaceDefinitions =
	[
		typeof(IActionHandler<>),
		typeof(IActionHandler<,>),
		typeof(IEventHandler<>),
	];

	/// <summary>
	/// Scans the service collection for transient handler registrations and promotes eligible
	/// ones to singleton. A handler is eligible if all its constructor dependencies are registered
	/// as singletons (or have no dependencies).
	/// </summary>
	/// <param name="services">The service collection to scan and modify.</param>
	/// <returns>The number of handlers promoted to singleton.</returns>
	[RequiresUnreferencedCode("Uses reflection to inspect handler constructor parameters")]
	public static int PromoteEligibleHandlers(IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var promoted = 0;

		// Under Native AOT a field carries reflection metadata only when something roots it, and nothing roots
		// a handler's fields, so a handler with state can read as having none. Proving statelessness needs
		// complete metadata, so the proof is not attempted where it cannot be complete.
		if (!RuntimeFeature.IsDynamicCodeSupported)
		{
			return promoted;
		}

		// Build a snapshot of current registrations for lifetime lookup
		var lifetimeMap = BuildLifetimeMap(services);

		// Find transient handler registrations that can be promoted
		for (var i = services.Count - 1; i >= 0; i--)
		{
			var descriptor = services[i];

			if (descriptor.Lifetime != ServiceLifetime.Transient)
			{
				continue;
			}

			if (!IsHandlerInterface(descriptor.ServiceType))
			{
				continue;
			}

			// keyed-safe accessor handles the keyed/non-keyed distinction.
			var implType = descriptor.GetImplementationType();
			if (implType is null || implType.IsAbstract || implType.IsInterface)
			{
				continue;
			}

			if (!CanBePromotedToSingleton(implType, lifetimeMap))
			{
				continue;
			}

			// Replace with singleton registration, preserving the service key for keyed handlers.
			services[i] = descriptor.IsKeyedService
				? ServiceDescriptor.KeyedSingleton(descriptor.ServiceType, descriptor.ServiceKey, implType)
				: ServiceDescriptor.Singleton(descriptor.ServiceType, implType);

			// Also promote the concrete type registration if it exists
			for (var j = services.Count - 1; j >= 0; j--)
			{
				var candidate = services[j];
				if (j == i || candidate.Lifetime != ServiceLifetime.Transient)
				{
					continue;
				}

				// keyed-safe accessor handles the keyed/non-keyed distinction.
				var candidateImplType = candidate.GetImplementationType();
				if (candidate.ServiceType == implType && candidateImplType == implType)
				{
					services[j] = candidate.IsKeyedService
						? ServiceDescriptor.KeyedSingleton(implType, candidate.ServiceKey, implType)
						: ServiceDescriptor.Singleton(implType, implType);
					break;
				}
			}

			promoted++;
		}

		return promoted;
	}

	/// <summary>
	/// Determines if a handler type can be safely promoted to singleton.
	/// A handler is eligible only if ALL of the following hold:
	/// - It does not receive the message context per dispatch (IMessageContextAware or a context setter); AND
	/// - It has a parameterless constructor, OR all constructor parameters are registered as singletons; AND
	/// - It holds no instance state anywhere in its type hierarchy (see <see cref="HasInstanceState"/>). This
	///   applies to EVERY branch: a parameterless constructor means nothing is injected, not that the type is
	///   stateless.
	/// </summary>
	private static bool CanBePromotedToSingleton(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.AllFields)] Type handlerType,
		Dictionary<Type, ServiceLifetime> lifetimeMap)
	{
		// A context written into the instance per dispatch is per-message state by definition.
		if (HandlerActivator.ReceivesContextPerDispatch(handlerType))
		{
			return false;
		}

		var constructors = handlerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
		if (constructors.Length == 0)
		{
			// No public constructor, so nothing can be injected — but the type can still carry mutable
			// instance state, which a shared instance would leak between dispatches.
			return !HasInstanceState(handlerType, lifetimeMap);
		}

		// Use the constructor with the most parameters (DI convention)
		var ctor = constructors.OrderByDescending(static c => c.GetParameters().Length).First();
		var parameters = ctor.GetParameters();

		if (parameters.Length == 0)
		{
			// A parameterless constructor means nothing is INJECTED. It does not mean the handler is
			// stateless: a type with no constructor arguments can still declare a mutable counter, and a
			// shared instance would then leak that state across every dispatch and race under concurrency.
			// This branch previously returned true unconditionally, skipping the mutable-state gate below
			// that the method's own summary promises. The gate has to apply here too.
			return !HasInstanceState(handlerType, lifetimeMap);
		}

		// Check all constructor parameters are registered as singletons
		foreach (var param in parameters)
		{
			var paramType = param.ParameterType;

			// Check direct registration
			if (lifetimeMap.TryGetValue(paramType, out var lifetime))
			{
				if (lifetime != ServiceLifetime.Singleton)
				{
					return false; // Has scoped/transient dependency
				}

				continue;
			}

			// For open generic types (ILogger<T>, IOptions<T>), check if the generic definition is singleton
			if (paramType.IsGenericType)
			{
				var genericDef = paramType.GetGenericTypeDefinition();
				if (lifetimeMap.TryGetValue(genericDef, out var genericLifetime))
				{
					if (genericLifetime != ServiceLifetime.Singleton)
					{
						return false;
					}

					continue;
				}
			}

			// Unknown dependency — don't promote (conservative)
			return false;
		}

		// Conservative safety gate: do not promote handlers with instance state.
		return !HasInstanceState(handlerType, lifetimeMap);
	}

	/// <summary>
	/// Whether any instance field declared anywhere in <paramref name="handlerType"/>'s hierarchy could hold
	/// per-message state. The proof is conservative: a field is admitted only when it is <c>readonly</c> AND its
	/// type cannot carry state of its own -- an immutable scalar or <see cref="string"/>, or a service
	/// registered Singleton, which is shared by the container anyway. Anything else, including a readonly
	/// reference to a mutable collection, refuses promotion.
	/// </summary>
	/// <remarks>
	/// The base chain is walked because <see cref="Type.GetFields(BindingFlags)"/> never returns a private
	/// field declared on a base class, and an auto-property's backing field is private.
	/// </remarks>
	private static bool HasInstanceState(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.AllFields)] Type handlerType,
		Dictionary<Type, ServiceLifetime>? lifetimeMap)
	{
		for (var type = (Type?)handlerType; type is not null && type != typeof(object); type = type.BaseType)
		{
			var fields = type.GetFields(
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			for (var i = 0; i < fields.Length; i++)
			{
				var field = fields[i];
				if (!field.IsInitOnly || !CannotHoldState(field.FieldType, lifetimeMap))
				{
					return true;
				}
			}
		}

		return false;
	}

	private static bool CannotHoldState(Type fieldType, Dictionary<Type, ServiceLifetime>? lifetimeMap)
	{
		if (fieldType.IsPrimitive || fieldType.IsEnum || fieldType == typeof(string) || fieldType == typeof(decimal)
			|| fieldType == typeof(Guid) || fieldType == typeof(DateTime) || fieldType == typeof(DateTimeOffset)
			|| fieldType == typeof(TimeSpan))
		{
			return true;
		}

		if (lifetimeMap is null)
		{
			return false;
		}

		if (lifetimeMap.TryGetValue(fieldType, out var lifetime))
		{
			return lifetime == ServiceLifetime.Singleton;
		}

		return fieldType.IsGenericType
			&& lifetimeMap.TryGetValue(fieldType.GetGenericTypeDefinition(), out var genericLifetime)
			&& genericLifetime == ServiceLifetime.Singleton;
	}

	private static bool IsHandlerInterface(Type serviceType)
	{
		if (!serviceType.IsGenericType)
		{
			return false;
		}

		var genericDef = serviceType.GetGenericTypeDefinition();
		foreach (var handlerDef in HandlerInterfaceDefinitions)
		{
			if (genericDef == handlerDef)
			{
				return true;
			}
		}

		return false;
	}

	private static Dictionary<Type, ServiceLifetime> BuildLifetimeMap(IServiceCollection services)
	{
		var map = new Dictionary<Type, ServiceLifetime>(services.Count);

		foreach (var descriptor in services)
		{
			// Use the shortest lifetime if multiple registrations exist (conservative). The enum orders
			// Singleton = 0 < Scoped = 1 < Transient = 2, so the shorter-lived registration is the GREATER value.
			if (map.TryGetValue(descriptor.ServiceType, out var existing))
			{
				if (descriptor.Lifetime > existing)
				{
					map[descriptor.ServiceType] = descriptor.Lifetime;
				}
			}
			else
			{
				map[descriptor.ServiceType] = descriptor.Lifetime;
			}
		}

		return map;
	}
}
