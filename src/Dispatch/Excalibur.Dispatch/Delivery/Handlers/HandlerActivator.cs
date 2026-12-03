// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Default handler activator that uses reflection to set context properties.
/// </summary>
/// <remarks>
/// This implementation uses reflection which may not be fully AOT-compatible. For AOT scenarios, the source generator will provide an
/// optimized implementation.
/// </remarks>
public sealed class HandlerActivator : IHandlerActivator
{
	private static readonly Type[] NoFactoryArgumentTypes = [];
	private static readonly object[] NoFactoryArguments = [];

	/// <summary>
	/// Cache of compiled context setters keyed by handler type.
	/// Uses FrozenDictionary after freeze for optimal read performance.
	/// </summary>
	private static readonly ConcurrentDictionary<Type, Action<object, IMessageContext>?> _contextSetterCache = new();
	private static readonly ConcurrentDictionary<Type, bool> _contextAccessorDependencyCache = new();
	private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IMessageContext, object>> _activationPlanCache = new();
	private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IMessageContext, object>> _registeredActivationPlanCache = new();
	private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IMessageContext, object>> _factoryActivationPlanCache = new();
	private static ConditionalWeakTable<IServiceProvider, ConcurrentDictionary<Type, ServiceResolutionMode>> _serviceResolutionModesByProvider = new();

	private static FrozenDictionary<Type, Action<object, IMessageContext>?>? _frozenSetterCache;
	private static FrozenDictionary<Type, Func<IServiceProvider, IMessageContext, object>>? _frozenActivationPlanCache;
	private static FrozenDictionary<Type, Func<IServiceProvider, IMessageContext, object>>? _frozenRegisteredActivationPlanCache;
	private static FrozenDictionary<Type, Func<IServiceProvider, IMessageContext, object>>? _frozenFactoryActivationPlanCache;
	private static readonly Lock _cacheLock = new();

	private enum ServiceResolutionMode
	{
		RegisteredRequiredService,
		RegisteredGetService,
		Factory,
	}

	/// <summary>
	/// Activates a handler and sets its context property if available.
	/// </summary>
	/// <remarks>
	/// This method uses cached compiled delegates instead of reflection.
	/// Property setters are compiled once at first access and cached for subsequent calls.
	/// In AOT scenarios, the source generator registers context setters into <see cref="HandlerActivatorRegistry"/>.
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public object ActivateHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		IMessageContext context,
		IServiceProvider provider)
	{
		ArgumentNullException.ThrowIfNull(handlerType);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(provider);

		if (!RuntimeFeature.IsDynamicCodeSupported)
		{
			ThrowForAotWithoutDynamicCode(handlerType);
		}

		// Activation plan captures service resolution path + context setting strategy once per handler type.
		var activationPlan = GetOrCreateActivationPlan(handlerType);
		return activationPlan(provider, context);
	}

	/// <summary>
	/// Throws <see cref="InvalidOperationException"/> when this expression-compiling activator is reached in an
	/// environment that does not support runtime code generation.
	/// </summary>
	[DoesNotReturn]
	private static void ThrowForAotWithoutDynamicCode(Type handlerType)
	{
		throw new InvalidOperationException(
			$"HandlerActivator cannot activate handler '{handlerType.Name}' because this application does not support " +
			"runtime code generation, and this activator compiles expressions. " +
			$"Register {nameof(AotHandlerActivator)} as IHandlerActivator before calling AddDispatch, " +
			"or register a custom IHandlerActivator that does not require dynamic code.");
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	internal object ActivateRegisteredHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		IMessageContext context,
		IServiceProvider provider)
	{
		ArgumentNullException.ThrowIfNull(handlerType);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(provider);

		var activationPlan = GetOrCreateRegisteredActivationPlan(handlerType);
		return activationPlan(provider, context);
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	internal object ActivateFactoryHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		IMessageContext context,
		IServiceProvider provider)
	{
		ArgumentNullException.ThrowIfNull(handlerType);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(provider);

		var activationPlan = GetOrCreateFactoryActivationPlan(handlerType);
		return activationPlan(provider, context);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool RequiresContextInjection(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		ArgumentNullException.ThrowIfNull(handlerType);

		// A handler indexed by its service interface was registered by a factory, so its concrete type is not
		// known until it is resolved; keep it on the context-carrying paths so the resolved handler can be given
		// the context it may declare.
		if (handlerType.IsInterface ||
			typeof(IMessageContextAware).IsAssignableFrom(handlerType) ||
			GetOrCreateContextSetter(handlerType) is not null || HandlerActivatorRegistry.HasContextSetter(handlerType))
		{
			return true;
		}

		// A handler can also ask for the context by taking IMessageContextAccessor in its constructor
		// rather than exposing a settable IMessageContext property. Both are the handler DECLARING that
		// it reads the ambient context, so both must keep it off the ultra-local fast path -- that path
		// publishes no ambient context, and the accessor would hand such a handler a silent null.
		// Decidable here because it is the handler's own constructor signature. A service resolved
		// BELOW the handler that reads the accessor is not visible from here and is not meant to be:
		// that case fails loudly at its own call site rather than returning null.
		return DeclaresContextAccessorDependency(handlerType);
	}

	/// <summary>
	/// Determines whether the activator writes the message context INTO an instance of
	/// <paramref name="handlerType"/> on every dispatch -- through <see cref="IMessageContextAware"/>, a
	/// generated setter, or a settable <see cref="IMessageContext"/> property. Such an instance holds the
	/// context as state, so one instance shared between dispatches hands each the context written last.
	/// </summary>
	/// <remarks>
	/// Unlike <see cref="RequiresContextInjection"/>, a constructor dependency on
	/// <see cref="IMessageContextAccessor"/> is not counted: the accessor reads the context per call and is
	/// safe to share.
	/// </remarks>
	internal static bool ReceivesContextPerDispatch(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType) =>
		typeof(IMessageContextAware).IsAssignableFrom(handlerType)
		|| HandlerActivatorRegistry.HasContextSetter(handlerType)
		|| GetOrCreateContextSetter(handlerType) is not null;

	/// <summary>
	/// Determines whether <paramref name="handlerType"/> takes an <see cref="IMessageContextAccessor"/>
	/// through any public constructor. Cached per type: it is a fixed fact about the signature.
	/// </summary>
	private static bool DeclaresContextAccessorDependency(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_contextAccessorDependencyCache.TryGetValue(handlerType, out var cached))
		{
			return cached;
		}

		// The reflection stays in this method rather than a GetOrAdd lambda: the lambda parameter
		// carries no DynamicallyAccessedMembers annotation, so trimming cannot see that the
		// constructors are needed (IL2070).
		var declares = false;
		foreach (var ctor in handlerType.GetConstructors())
		{
			foreach (var parameter in ctor.GetParameters())
			{
				if (parameter.ParameterType == typeof(IMessageContextAccessor))
				{
					declares = true;
					break;
				}
			}

			if (declares)
			{
				break;
			}
		}

		_contextAccessorDependencyCache[handlerType] = declares;
		return declares;
	}

	/// <summary>
	/// Gets or creates an activation plan for the specified handler type.
	/// The activation plan resolves the handler and applies context via precompiled setter.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Func<IServiceProvider, IMessageContext, object> GetOrCreateActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		// Fast path: frozen cache lookup with zero synchronization overhead.
		if (_frozenActivationPlanCache != null)
		{
			return _frozenActivationPlanCache.TryGetValue(handlerType, out var cached)
				? cached
				: CreateAndCacheActivationPlan(handlerType);
		}

		// Warmup phase: populate mutable cache.
		lock (_cacheLock)
		{
			if (_activationPlanCache.TryGetValue(handlerType, out var cached))
			{
				return cached;
			}

			return CreateAndCacheActivationPlan(handlerType);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Func<IServiceProvider, IMessageContext, object> GetOrCreateRegisteredActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_frozenRegisteredActivationPlanCache != null)
		{
			return _frozenRegisteredActivationPlanCache.TryGetValue(handlerType, out var cached)
				? cached
				: CreateAndCacheRegisteredActivationPlan(handlerType);
		}

		lock (_cacheLock)
		{
			if (_registeredActivationPlanCache.TryGetValue(handlerType, out var cached))
			{
				return cached;
			}

			return CreateAndCacheRegisteredActivationPlan(handlerType);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Func<IServiceProvider, IMessageContext, object> GetOrCreateFactoryActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_frozenFactoryActivationPlanCache != null)
		{
			return _frozenFactoryActivationPlanCache.TryGetValue(handlerType, out var cached)
				? cached
				: CreateAndCacheFactoryActivationPlan(handlerType);
		}

		lock (_cacheLock)
		{
			if (_factoryActivationPlanCache.TryGetValue(handlerType, out var cached))
			{
				return cached;
			}

			return CreateAndCacheFactoryActivationPlan(handlerType);
		}
	}

	/// <summary>
	/// Creates and caches an activation plan for a handler type.
	/// </summary>
	private static Func<IServiceProvider, IMessageContext, object> CreateAndCacheActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		var contextApplier = GetContextApplier(handlerType);
		var factory = ActivatorUtilities.CreateFactory(handlerType, NoFactoryArgumentTypes);

		Func<IServiceProvider, IMessageContext, object> activationPlan = contextApplier is null
			? (serviceProvider, _) =>
			{
				return ResolveHandlerInstance(handlerType, serviceProvider, factory);
			}
		: (serviceProvider, context) =>
		{
			var resolved = ResolveHandlerInstance(handlerType, serviceProvider, factory);
			contextApplier(resolved, context);
			return resolved;
		};

		lock (_cacheLock)
		{
			_activationPlanCache[handlerType] = activationPlan;
		}

		return activationPlan;
	}

	private static Func<IServiceProvider, IMessageContext, object> CreateAndCacheRegisteredActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		var contextApplier = GetContextApplier(handlerType);

		Func<IServiceProvider, IMessageContext, object> activationPlan = contextApplier is null
			? (serviceProvider, _) => serviceProvider.GetRequiredService(handlerType)
			: (serviceProvider, context) =>
			{
				var resolved = serviceProvider.GetRequiredService(handlerType);
				contextApplier(resolved, context);
				return resolved;
			};

		lock (_cacheLock)
		{
			_registeredActivationPlanCache[handlerType] = activationPlan;
		}

		return activationPlan;
	}

	private static Func<IServiceProvider, IMessageContext, object> CreateAndCacheFactoryActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		var contextApplier = GetContextApplier(handlerType);
		var factory = ActivatorUtilities.CreateFactory(handlerType, NoFactoryArgumentTypes);

		Func<IServiceProvider, IMessageContext, object> activationPlan = contextApplier is null
			? (serviceProvider, _) => factory(serviceProvider, NoFactoryArguments)
			: (serviceProvider, context) =>
			{
				var resolved = factory(serviceProvider, NoFactoryArguments);
				contextApplier(resolved, context);
				return resolved;
			};

		lock (_cacheLock)
		{
			_factoryActivationPlanCache[handlerType] = activationPlan;
		}

		return activationPlan;
	}

	/// <summary>
	/// Gets or creates a compiled context setter delegate for the specified handler type.
	/// Uses expression compilation to avoid per-call reflection overhead.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Action<object, IMessageContext>? GetOrCreateContextSetter(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_frozenSetterCache != null)
		{
			return _frozenSetterCache.TryGetValue(handlerType, out var cached)
				? cached
				: CreateAndCacheSetter(handlerType);
		}

		lock (_cacheLock)
		{
			if (_contextSetterCache.TryGetValue(handlerType, out var cached))
			{
				return cached;
			}

			return CreateAndCacheSetter(handlerType);
		}
	}

	/// <summary>
	/// Creates a compiled setter delegate and caches it.
	/// </summary>
	private static Action<object, IMessageContext>? CreateAndCacheSetter(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		PropertyInfo? contextProperty = null;
		var properties = handlerType.GetProperties();
		foreach (var property in properties)
		{
			var setMethod = property.SetMethod;
			if (setMethod is null)
			{
				continue;
			}

			// Context injection only applies to writable instance properties.
			// Static IMessageContext properties (used by some tests/diagnostics handlers)
			// are not handler context targets and cannot be bound from an instance setter plan.
			if (!setMethod.IsStatic &&
				property.GetIndexParameters().Length == 0 &&
				property.PropertyType == typeof(IMessageContext))
			{
				contextProperty = property;
				break;
			}
		}

		var setter = contextProperty is null
			? null
			: CompilePropertySetter(handlerType, contextProperty);

		lock (_cacheLock)
		{
			_contextSetterCache[handlerType] = setter;
		}

		return setter;
	}

	// Interface injection is the public AOT contract. Decide it before even discovering a
	// property setter, so explicit/inherited implementations and dual declarations agree.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Action<object, IMessageContext>? GetContextApplier(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (typeof(IMessageContextAware).IsAssignableFrom(handlerType))
		{
			return static (handler, context) => ((IMessageContextAware)handler).SetContext(context);
		}

		return BuildContextApplier(handlerType, GetOrCreateContextSetter(handlerType));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Action<object, IMessageContext>? BuildContextApplier(
		Type handlerType,
		Action<object, IMessageContext>? fallbackSetter)
	{
		var slot = HandlerActivatorRegistry.GetContextSetterSlot(handlerType);
		return (handler, context) =>
		{
			var setter = slot.Current ?? fallbackSetter;
			setter?.Invoke(handler, context);
		};
	}

	/// <summary>
	/// Compiles an expression tree to a delegate for setting the context property.
	/// This avoids reflection on every call.
	/// </summary>
	private static Action<object, IMessageContext> CompilePropertySetter(Type handlerType, PropertyInfo property)
	{
		// Build expression: (object handler, IMessageContext context) => ((HandlerType)handler).Property = context
		var handlerParam = Expression.Parameter(typeof(object), "handler");
		var contextParam = Expression.Parameter(typeof(IMessageContext), "context");

		var castHandler = Expression.Convert(handlerParam, handlerType);
		var propertyAccess = Expression.Property(castHandler, property);
		var assign = Expression.Assign(propertyAccess, contextParam);

		var lambda = Expression.Lambda<Action<object, IMessageContext>>(assign, handlerParam, contextParam);
		return lambda.Compile();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static object ResolveHandlerInstance(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType,
		IServiceProvider serviceProvider,
		ObjectFactory factory)
	{
		var modeCache = _serviceResolutionModesByProvider.GetValue(
			serviceProvider,
			static _ => new ConcurrentDictionary<Type, ServiceResolutionMode>());

		if (modeCache.TryGetValue(handlerType, out var cachedMode))
		{
			return ResolveWithMode(cachedMode, handlerType, serviceProvider, factory);
		}

		if (serviceProvider is IServiceProviderIsService providerIsService)
		{
			var resolvedMode = providerIsService.IsService(handlerType)
				? ServiceResolutionMode.RegisteredRequiredService
				: ServiceResolutionMode.Factory;
			_ = modeCache.TryAdd(handlerType, resolvedMode);
			return ResolveWithMode(resolvedMode, handlerType, serviceProvider, factory);
		}

		var resolved = serviceProvider.GetService(handlerType);
		if (resolved is not null)
		{
			_ = modeCache.TryAdd(handlerType, ServiceResolutionMode.RegisteredGetService);
			return resolved;
		}

		_ = modeCache.TryAdd(handlerType, ServiceResolutionMode.Factory);
		return factory(serviceProvider, NoFactoryArguments);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static object ResolveWithMode(
		ServiceResolutionMode mode,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType,
		IServiceProvider serviceProvider,
		ObjectFactory factory)
	{
		return mode switch
		{
			ServiceResolutionMode.RegisteredRequiredService => serviceProvider.GetRequiredService(handlerType),
			ServiceResolutionMode.RegisteredGetService => serviceProvider.GetService(handlerType)
				?? throw new InvalidOperationException($"Service of type {handlerType.FullName} is no longer available."),
			_ => factory(serviceProvider, NoFactoryArguments),
		};
	}

	/// <summary>
	/// Gets a value indicating whether activation caches have been frozen.
	/// </summary>
	internal static bool IsCacheFrozen =>
		_frozenSetterCache is not null &&
		_frozenActivationPlanCache is not null &&
		_frozenRegisteredActivationPlanCache is not null &&
		_frozenFactoryActivationPlanCache is not null;

	/// <summary>
	/// Freezes the context setter cache for optimal read performance.
	/// Should be called during application startup after all handler types are known.
	/// </summary>
	public static void FreezeCache()
	{
		lock (_cacheLock)
		{
			_frozenSetterCache = _contextSetterCache.ToFrozenDictionary();
			_frozenActivationPlanCache = _activationPlanCache.ToFrozenDictionary();
			_frozenRegisteredActivationPlanCache = _registeredActivationPlanCache.ToFrozenDictionary();
			_frozenFactoryActivationPlanCache = _factoryActivationPlanCache.ToFrozenDictionary();
		}
	}

	/// <summary>
	/// Pre-warms the cache with known handler types.
	/// Call this at startup with all registered handler types for optimal performance.
	/// </summary>
	/// <remarks>
	/// Building an activation plan ahead of first use reflects over the handler's constructors and
	/// properties, so the types must survive trimming. Skip this call on a trimmed or natively compiled
	/// application; the plans it warms are only ever used where runtime code generation is available.
	/// </remarks>
	[RequiresUnreferencedCode(
		"Builds activation plans ahead of use, reflecting over each handler's constructors and properties, which trimming may remove.")]
	public static void PreWarmCache(IEnumerable<Type> handlerTypes)
	{
		ArgumentNullException.ThrowIfNull(handlerTypes);

		foreach (var type in handlerTypes)
		{
			_ = GetOrCreateActivationPlan(type);
			_ = GetOrCreateRegisteredActivationPlan(type);
			_ = GetOrCreateFactoryActivationPlan(type);
			_ = GetContextApplier(type);
		}
	}

	/// <summary>
	/// Pre-binds handler resolution modes for a specific service provider.
	/// This removes first-hit service probing on dispatch hot paths.
	/// </summary>
	internal static void PreBindResolutionModes(IServiceProvider serviceProvider, IEnumerable<Type> handlerTypes)
	{
		ArgumentNullException.ThrowIfNull(serviceProvider);
		ArgumentNullException.ThrowIfNull(handlerTypes);

		var modeCache = _serviceResolutionModesByProvider.GetValue(
			serviceProvider,
			static _ => new ConcurrentDictionary<Type, ServiceResolutionMode>());
		var providerIsService = serviceProvider as IServiceProviderIsService;

		foreach (var handlerType in handlerTypes)
		{
			if (modeCache.ContainsKey(handlerType))
			{
				continue;
			}

			ServiceResolutionMode mode;
			if (providerIsService is not null)
			{
				mode = providerIsService.IsService(handlerType)
					? ServiceResolutionMode.RegisteredRequiredService
					: ServiceResolutionMode.Factory;
			}
			else
			{
				try
				{
					mode = serviceProvider.GetService(handlerType) is not null
						? ServiceResolutionMode.RegisteredGetService
						: ServiceResolutionMode.Factory;
				}
				catch (InvalidOperationException)
				{
					// Avoid failing startup prebind when a registered handler has unresolved dependencies.
					// Actual activation will still fail at dispatch-time if dependencies remain missing.
					mode = ServiceResolutionMode.RegisteredRequiredService;
				}
			}

			_ = modeCache.TryAdd(handlerType, mode);
		}
	}

	/// <summary>
	/// Seeds the resolution mode for a handler on a specific provider without probing.
	/// Used by hot-path dispatch plans to avoid first-hit branching on scoped providers.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void EnsureResolutionMode(
		IServiceProvider serviceProvider,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType,
		bool isRegistered)
	{
		ArgumentNullException.ThrowIfNull(serviceProvider);
		ArgumentNullException.ThrowIfNull(handlerType);

		var modeCache = _serviceResolutionModesByProvider.GetValue(
			serviceProvider,
			static _ => new ConcurrentDictionary<Type, ServiceResolutionMode>());
		if (modeCache.ContainsKey(handlerType))
		{
			return;
		}

		var mode = isRegistered
			? ServiceResolutionMode.RegisteredRequiredService
			: ServiceResolutionMode.Factory;
		_ = modeCache.TryAdd(handlerType, mode);
	}


	/// <summary>
	/// Clears all activator caches. Intended for tests and benchmark setup.
	/// </summary>
	internal static void ClearCache()
	{
		lock (_cacheLock)
		{
			_contextSetterCache.Clear();
			_activationPlanCache.Clear();
			_registeredActivationPlanCache.Clear();
			_factoryActivationPlanCache.Clear();
			_frozenSetterCache = null;
			_frozenActivationPlanCache = null;
			_frozenRegisteredActivationPlanCache = null;
			_frozenFactoryActivationPlanCache = null;
			_serviceResolutionModesByProvider = new ConditionalWeakTable<IServiceProvider, ConcurrentDictionary<Type, ServiceResolutionMode>>();
		}
	}
}
