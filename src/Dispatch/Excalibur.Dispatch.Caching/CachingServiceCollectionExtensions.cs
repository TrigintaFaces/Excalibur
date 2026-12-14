// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Resilience;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Extensions;

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Excalibur.Dispatch.Caching.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MsMemoryCacheOptions = Microsoft.Extensions.Caching.Memory.MemoryCacheOptions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Provides extension methods for configuring caching services in the Excalibur framework. Supports Microsoft.Extensions.Caching
/// for memory, distributed, and hybrid caching scenarios.
/// </summary>
public static class CachingServiceCollectionExtensions
{
	/// <summary>
	/// Static accumulator for cache policy registrations discovered during DI composition.
	/// Read by <see cref="CachePolicyRegistryPopulator"/> on first options resolution.
	/// </summary>
	internal static readonly ConcurrentBag<Action<CachePolicyRegistry, IServiceProvider>> CachePolicyPendingRegistrations = [];

	/// <summary>
	/// Names the trimming requirement that binding cache options from configuration places on the composing application.
	/// </summary>
	private const string ConfigurationBindingTrimmingReason =
		"Binds the cache options from configuration by reflecting over the options type, which requires properties that "
		+ "trimming may remove. Use the overload that takes a configuration delegate for a trim-compatible composition.";

	/// <summary>
	/// Names the runtime-code-generation requirement that binding cache options from configuration places on the
	/// composing application.
	/// </summary>
	private const string ConfigurationBindingDynamicCodeReason =
		"Binds the cache options from configuration by reflecting over the options type, which requires runtime code "
		+ "generation. Use the overload that takes a configuration delegate for an ahead-of-time compatible composition.";

	/// <summary>
	/// Registers a message-specific cache policy for AOT-safe resolution.
	/// </summary>
	/// <typeparam name="TMessage">The message type the policy applies to.</typeparam>
	/// <typeparam name="TPolicy">The cache policy implementation type.</typeparam>
	/// <param name="services">The service collection to register with.</param>
	/// <returns>The updated <see cref="IServiceCollection"/>.</returns>
	/// <remarks>
	/// <para>
	/// This method registers the policy as a closed-generic DI service and accumulates a typed
	/// registration for the <see cref="CachePolicyRegistry"/>. In AOT mode, the registry is used
	/// to resolve policies without <see cref="Type.MakeGenericType"/>.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddCachePolicy<TMessage, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPolicy>(
		this IServiceCollection services)
		where TMessage : class, IDispatchMessage
		where TPolicy : class, IResultCachePolicy<TMessage>
	{
		ArgumentNullException.ThrowIfNull(services);

		// Register closed-generic policy in DI for JIT path
		services.TryAddSingleton<IResultCachePolicy<TMessage>, TPolicy>();

		// Accumulate typed registration for AOT-safe CachePolicyRegistry.
		// At DI composition time, TMessage and TPolicy are concrete types,
		// so the AOT compiler preserves the concrete ShouldCache instantiation.
		CachePolicyPendingRegistrations.Add(static (registry, sp) =>
		{
			registry.Register(typeof(TMessage), (serviceProvider, message, result) =>
			{
				var policy = serviceProvider.GetService<IResultCachePolicy<TMessage>>();
				return policy?.ShouldCache((TMessage)message, result) ?? true;
			});
		});

		// Ensure core services + registry + populator are registered
		RegisterCoreCachingServices(services);

		// Register populator (idempotent via TryAddEnumerable)
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IPostConfigureOptions<CacheOptions>, CachePolicyRegistryPopulator>());

		return services;
	}

	/// <summary>
	/// Registers the caching middleware and related services with default hybrid caching.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="configure"> Optional callback to configure <see cref="CacheOptions" />. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	public static IServiceCollection AddDispatchCaching(this IServiceCollection services, Action<CacheOptions>? configure = null)
	{
		_ = services.ConfigureOptions(configure, static defaults =>
		{
			defaults.Enabled = true;
			defaults.CacheMode = CacheMode.Hybrid;
		});

		_ = services.AddOptions<CacheOptions>()
			.ValidateOnStart();

		// Register core caching services (includes HybridCache registration)
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Registers the caching middleware and related services using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="configuration"> The configuration section to bind to <see cref="CacheOptions"/>. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	[RequiresUnreferencedCode(ConfigurationBindingTrimmingReason)]
	[RequiresDynamicCode(ConfigurationBindingDynamicCodeReason)]
	public static IServiceCollection AddDispatchCaching(this IServiceCollection services, IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<CacheOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		// Register core caching services (includes HybridCache registration)
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Configures in-memory caching using IMemoryCache. Best for single-server scenarios with fast, temporary caching needs.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="configureMemory"> Optional callback to configure memory cache options. </param>
	/// <param name="configureCaching"> Optional callback to configure general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	public static IServiceCollection AddDispatchMemoryCaching(
		this IServiceCollection services,
		Action<MsMemoryCacheOptions>? configureMemory = null,
		Action<CacheOptions>? configureCaching = null)
	{
		_ = services.ConfigureOptions(configureCaching, static defaults =>
		{
			defaults.Enabled = true;
			defaults.CacheMode = CacheMode.Memory;
		});

		// Add memory cache with optional configuration
		_ = configureMemory != null ? services.AddMemoryCache(configureMemory) : services.AddMemoryCache();

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Configures in-memory caching using IMemoryCache with options from <see cref="IConfiguration"/> sections.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="memoryCacheConfiguration"> Optional configuration section for memory cache options. </param>
	/// <param name="cachingConfiguration"> Optional configuration section for general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	[RequiresUnreferencedCode(ConfigurationBindingTrimmingReason)]
	[RequiresDynamicCode(ConfigurationBindingDynamicCodeReason)]
	public static IServiceCollection AddDispatchMemoryCaching(
		this IServiceCollection services,
		IConfiguration? memoryCacheConfiguration,
		IConfiguration? cachingConfiguration)
	{
		if (cachingConfiguration is not null)
		{
			_ = services.AddOptions<CacheOptions>().Bind(cachingConfiguration).ValidateOnStart();
		}
		else
		{
			_ = services.ConfigureOptions<CacheOptions>(null, static defaults =>
			{
				defaults.Enabled = true;
				defaults.CacheMode = CacheMode.Memory;
			});
		}

		// Add memory cache with optional configuration
		if (memoryCacheConfiguration is not null)
		{
			// Bind the members configuration can actually express, not the whole type. A wholesale
			// Bind(o) drags in MemoryCacheOptions.Clock, an ISystemClock, which has no configuration shape
			// and which the configuration binding source generator cannot generate -- so the generator
			// fails the build rather than silently falling back to reflection. Microsoft does not bind this
			// type wholesale either; a collaborator is supplied in code and only values come from config.
			// Nothing is lost: an ISystemClock was never settable from appsettings.json.
			_ = services.AddMemoryCache(o => BindMemoryCacheValues(memoryCacheConfiguration, o));
		}
		else
		{
			_ = services.AddMemoryCache();
		}

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Configures distributed caching using Redis (StackExchange.Redis). Best for multi-server scenarios requiring shared cache state.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="configureRedis"> Callback to configure Redis cache options. </param>
	/// <param name="configureCaching"> Optional callback to configure general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	public static IServiceCollection AddDispatchRedisCaching(
		this IServiceCollection services,
		Action<RedisCacheOptions> configureRedis,
		Action<CacheOptions>? configureCaching = null)
	{
		ArgumentNullException.ThrowIfNull(configureRedis);

		_ = services.ConfigureOptions(configureCaching, static defaults =>
		{
			defaults.Enabled = true;
			defaults.CacheMode = CacheMode.Distributed;
		});

		// Add Redis distributed cache
		_ = services.AddStackExchangeRedisCache(configureRedis);

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Configures distributed caching using Redis with options from <see cref="IConfiguration"/> sections.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="redisConfiguration"> The configuration section for Redis cache options. </param>
	/// <param name="cachingConfiguration"> Optional configuration section for general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	[RequiresUnreferencedCode(ConfigurationBindingTrimmingReason)]
	[RequiresDynamicCode(ConfigurationBindingDynamicCodeReason)]
	public static IServiceCollection AddDispatchRedisCaching(
		this IServiceCollection services,
		IConfiguration redisConfiguration,
		IConfiguration? cachingConfiguration = null)
	{
		ArgumentNullException.ThrowIfNull(redisConfiguration);

		if (cachingConfiguration is not null)
		{
			_ = services.AddOptions<CacheOptions>().Bind(cachingConfiguration).ValidateOnStart();
		}
		else
		{
			_ = services.ConfigureOptions<CacheOptions>(null, static defaults =>
			{
				defaults.Enabled = true;
				defaults.CacheMode = CacheMode.Distributed;
			});
		}

		// Add Redis distributed cache
		// Same reason as the memory cache above: a wholesale Bind(o) reaches
		// RedisCacheOptions.ConfigurationOptions and through it CommandMap, EndPoints, LoggerFactory,
		// ReconnectRetryPolicy, SocketManager and Tunnel -- none of which has a configuration shape.
		_ = services.AddStackExchangeRedisCache(o => BindRedisCacheValues(redisConfiguration, o));

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Configures hybrid caching combining memory and distributed caching. Provides fast local cache with distributed cache fallback and synchronization.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="configureHybrid"> Optional callback to configure hybrid cache options. </param>
	/// <param name="configureRedis"> Optional callback to configure Redis as the distributed cache backend. </param>
	/// <param name="configureCaching"> Optional callback to configure general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	public static IServiceCollection AddDispatchHybridCaching(
		this IServiceCollection services,
		Action<HybridCacheOptions>? configureHybrid = null,
		Action<RedisCacheOptions>? configureRedis = null,
		Action<CacheOptions>? configureCaching = null)
	{
		_ = services.ConfigureOptions(configureCaching, static defaults =>
		{
			defaults.Enabled = true;
			defaults.CacheMode = CacheMode.Hybrid;
		});

		// Add Redis as the distributed cache backend if configured
		if (configureRedis != null)
		{
			_ = services.AddStackExchangeRedisCache(configureRedis);
		}

		// Add hybrid cache with optional configuration
		_ = configureHybrid != null ? services.AddHybridCache(configureHybrid) : services.AddHybridCache();

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Configures hybrid caching with options from <see cref="IConfiguration"/> sections.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="hybridConfiguration"> Optional configuration section for hybrid cache options. </param>
	/// <param name="redisConfiguration"> Optional configuration section for Redis as the distributed cache backend. </param>
	/// <param name="cachingConfiguration"> Optional configuration section for general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	[RequiresUnreferencedCode(ConfigurationBindingTrimmingReason)]
	[RequiresDynamicCode(ConfigurationBindingDynamicCodeReason)]
	public static IServiceCollection AddDispatchHybridCaching(
		this IServiceCollection services,
		IConfiguration? hybridConfiguration,
		IConfiguration? redisConfiguration,
		IConfiguration? cachingConfiguration)
	{
		if (cachingConfiguration is not null)
		{
			_ = services.AddOptions<CacheOptions>().Bind(cachingConfiguration).ValidateOnStart();
		}
		else
		{
			_ = services.ConfigureOptions<CacheOptions>(null, static defaults =>
			{
				defaults.Enabled = true;
				defaults.CacheMode = CacheMode.Hybrid;
			});
		}

		// Add Redis as the distributed cache backend if configured
		if (redisConfiguration is not null)
		{
			// Same reason as the memory cache above: a wholesale Bind(o) reaches
		// RedisCacheOptions.ConfigurationOptions and through it CommandMap, EndPoints, LoggerFactory,
		// ReconnectRetryPolicy, SocketManager and Tunnel -- none of which has a configuration shape.
		_ = services.AddStackExchangeRedisCache(o => BindRedisCacheValues(redisConfiguration, o));
		}

		// Add hybrid cache with optional configuration
		if (hybridConfiguration is not null)
		{
			_ = services.AddHybridCache(o => hybridConfiguration.Bind(o));
		}
		else
		{
			_ = services.AddHybridCache();
		}

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Adds a custom distributed cache implementation.
	/// </summary>
	/// <typeparam name="TImplementation"> The type implementing IDistributedCache. </typeparam>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="configureCaching"> Optional callback to configure general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	public static IServiceCollection AddDispatchDistributedCaching<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		Action<CacheOptions>? configureCaching = null)
		where TImplementation : class, IDistributedCache
	{
		_ = services.ConfigureOptions(configureCaching, static defaults =>
		{
			defaults.Enabled = true;
			defaults.CacheMode = CacheMode.Distributed;
		});

		// Register the custom distributed cache
		services.TryAddSingleton<IDistributedCache, TImplementation>();

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Adds a custom distributed cache implementation with options from an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <typeparam name="TImplementation"> The type implementing IDistributedCache. </typeparam>
	/// <param name="services"> The <see cref="IServiceCollection" /> to configure. </param>
	/// <param name="cachingConfiguration"> The configuration section for general cache options. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	[RequiresUnreferencedCode(ConfigurationBindingTrimmingReason)]
	[RequiresDynamicCode(ConfigurationBindingDynamicCodeReason)]
	public static IServiceCollection AddDispatchDistributedCaching<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		IConfiguration cachingConfiguration)
		where TImplementation : class, IDistributedCache
	{
		ArgumentNullException.ThrowIfNull(cachingConfiguration);

		_ = services.AddOptions<CacheOptions>().Bind(cachingConfiguration).ValidateOnStart();

		// Register the custom distributed cache
		services.TryAddSingleton<IDistributedCache, TImplementation>();

		// Register core caching services
		RegisterCoreCachingServices(services);

		return services;
	}

	/// <summary>
	/// Marks a service collection whose distributed cache registration has already been bounded, so
	/// repeated caching registrations do not stack decorators.
	/// </summary>
	private sealed class DistributedCacheLatencyBoundMarker;

	/// <summary>
	/// Replaces the registered <see cref="IDistributedCache"/> with one whose asynchronous calls are bounded
	/// by <see cref="CacheBehaviorOptions.CacheTimeout"/>.
	/// </summary>
	/// <param name="services">The service collection to modify.</param>
	/// <remarks>
	/// <para>
	/// The bound lives here, on the backend call, rather than around the cache lookup-or-create operation.
	/// That operation runs the handler inside it and is shared between concurrent callers of one key, so a
	/// deadline around it bounds the handler and is abandoned per-caller, which defeats the single-flight
	/// behaviour that makes caching worth having. Bounding the backend call keeps the deadline inside the
	/// shared operation, where one timeout serves every waiting caller.
	/// </para>
	/// <para>
	/// This decorates whatever backend is registered at the time caching is added, which for every entry
	/// point in this class is the backend that entry point just registered. A consumer that registers a
	/// distributed cache <em>after</em> adding caching is simply not bounded by this option and relies on
	/// its cache client's own timeouts, as it would have anyway. Nothing here can add waiting: the
	/// decorator only ever shortens a call.
	/// </para>
	/// </remarks>
	private static void BoundDistributedCacheLatency(IServiceCollection services)
	{
		if (services.Any(static d => d.ServiceType == typeof(DistributedCacheLatencyBoundMarker)))
		{
			return;
		}

		var index = -1;
		for (var i = services.Count - 1; i >= 0; i--)
		{
			var candidate = services[i];
			if (candidate.ServiceType == typeof(IDistributedCache) && !candidate.IsKeyedService)
			{
				index = i;
				break;
			}
		}

		if (index < 0)
		{
			// Memory-only composition: there is no distributed backend whose latency could be bounded.
			return;
		}

		var original = services[index];

		// An in-memory "distributed" cache cannot stall on I/O, so bounding it would buy nothing and cost a
		// linked token source per call.
		if (original.GetImplementationType() == typeof(MemoryDistributedCache))
		{
			return;
		}

		// When the original registration names a concrete TYPE (Add{X}Cache(...) extensions --
		// including AddStackExchangeRedisCache, which registers ServiceDescriptor.Singleton<IDistributedCache,
		// RedisCacheImpl>() -- register that type as ITSELF, at the SAME lifetime, so the container builds and
		// owns the instance ResolveOriginalDistributedCache below resolves. Without this, that method's
		// ActivatorUtilities.CreateInstance call constructs an instance the container never tracks: RedisCache
		// is IDisposable (it owns the ConnectionMultiplexer), so every backend created this way leaked its
		// connection for the container's entire lifetime. Instance- and factory-based original registrations
		// are unaffected -- disposal ownership for those was already the consumer's or the container's,
		// exactly as before.
		var implementationType = original.GetImplementationType();
		if (implementationType is not null)
		{
			services.Add(ServiceDescriptor.Describe(implementationType, implementationType, original.Lifetime));
		}

		services[index] = ServiceDescriptor.Describe(
			typeof(IDistributedCache),
			sp =>
			{
				var inner = ResolveOriginalDistributedCache(original, sp);
				var options = sp.GetRequiredService<IOptions<CacheOptions>>();

				// The meter factory is registered below, so the timeout counter never depends on the consumer
				// having registered metrics. Logging stays optional: decorating IDistributedCache must not make
				// its resolution depend on a consumer having registered logging.
				var meterFactory = sp.GetRequiredService<IMeterFactory>();
				var logger = sp.GetService<ILogger<TimeoutDistributedCache>>()
					?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TimeoutDistributedCache>.Instance;

				// The breaker MUST be handed to the decorator, not merely exist in the container. Bounding a
				// backend call converts a slow backend into an ordinary cache miss, which is invisible to
				// everything above this point -- so if the decorator cannot report the timeout, nothing can,
				// and the breaker stays closed forever against a backend that is failing every request.
				var circuitBreaker = sp.GetService<ICircuitBreakerPolicy>();

				// Honour a consumer-registered TimeProvider so the deadline runs on the same clock as the
				// rest of their application; TimeProvider.System when they have registered none.
				var timeProvider = sp.GetService<TimeProvider>();

				return inner is IBufferDistributedCache buffered
					? new BufferTimeoutDistributedCache(buffered, options, meterFactory, logger, circuitBreaker, timeProvider)
					: new TimeoutDistributedCache(inner, options, meterFactory, logger, circuitBreaker, timeProvider);
			},
			original.Lifetime);

		services.Add(ServiceDescriptor.Singleton(new DistributedCacheLatencyBoundMarker()));
		_ = services.AddMetrics();
	}

	/// <summary>
	/// Materializes the distributed cache described by the registration that was decorated.
	/// </summary>
	/// <param name="original">The registration that was replaced by the bounded one.</param>
	/// <param name="services">The service provider resolving the registration.</param>
	/// <returns>The undecorated distributed cache.</returns>
	/// <remarks>
	/// <para>
	/// The keyed-safe accessors are used deliberately. ServiceDescriptor.ImplementationType,
	/// .ImplementationInstance and .ImplementationFactory THROW on a keyed descriptor, so reading them
	/// directly would turn a consumer registering IDistributedCache as a keyed service into an exception at
	/// container build. A boundary guard enforces this repo-wide.
	/// </para>
	/// <para>
	/// The type-based case resolves the implementation type AS A SERVICE
	/// (<c>services.GetRequiredService(type)</c>), not via <c>ActivatorUtilities.CreateInstance</c>.
	/// <see cref="BoundDistributedCacheLatency"/> registers that type at the original registration's own
	/// lifetime immediately before replacing the <see cref="IDistributedCache"/> entry, so this resolves
	/// through the container's normal tracked-instance path -- a disposable backend (<c>RedisCache</c>) is
	/// then disposed with the container instead of leaking for its entire lifetime.
	/// </para>
	/// </remarks>
	private static IDistributedCache ResolveOriginalDistributedCache(ServiceDescriptor original, IServiceProvider services)
	{
		if (original.GetImplementationInstance() is IDistributedCache instance)
		{
			return instance;
		}

		var factory = original.GetImplementationFactory();
		if (factory is not null)
		{
			return (IDistributedCache)factory(services);
		}

		return (IDistributedCache)services.GetRequiredService(original.GetImplementationType()!);
	}

	/// <summary>
	/// Registers core caching services including middleware and invalidation services.
	/// </summary>
	/// <param name="services">The service collection to register services with.</param>
	private static void RegisterCoreCachingServices(IServiceCollection services)
	{
		// Register cross-property validator for CacheOptions
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<CacheOptions>, CacheOptionsValidator>());

		// A distributed CacheMode with no IDistributedCache registered is silently in-process, so it is
		// refused at startup. This cannot live on CacheOptionsValidator: whether a provider is registered
		// is a property of the service graph, not of the options object.
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, CachingPrerequisiteValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, CachingPrerequisiteValidator>());

		// HybridCache is required by CachingMiddleware regardless of CacheMode.
		// In Memory-only mode it acts as L1-only; in Distributed mode the DisableLocalCache flag is set.
		_ = services.AddHybridCache();

		// HybridCache serializes every CachedValue, for its in-memory tier as well as a distributed one, through the serializer
		// registered for the type. Without this it falls back to reflection-based System.Text.Json, which a trimmed or Native
		// AOT host cannot run. A consumer's own registration for CachedValue still wins.
		services.TryAddSingleton<IHybridCacheSerializer<CachedValue>, CachedValueHybridCacheSerializer>();

		// Bound the distributed backend so a slow L2 degrades to a miss rather than stalling the request.
		BoundDistributedCacheLatency(services);

		// Register tag tracker: DistributedCacheTagTracker for Distributed/Hybrid modes with a real
		// distributed cache, InMemoryCacheTagTracker otherwise. A tag's current state is a single
		// version stamp under one key, so every IDistributedCache backend resolves and invalidates it
		// with a single atomic Get/Set -- there is no multi-key read-modify-write left to lose a
		// concurrent write, so no backend needs a specialized tracker of its own. The in-memory tracker's meter
		// comes from the container's factory, so the factory is registered here.
		_ = services.AddMetrics();
		services.TryAddSingleton<ICacheTagTracker>(sp =>
		{
			var opts = sp.GetRequiredService<IOptions<CacheOptions>>().Value;
			if (opts.CacheMode is CacheMode.Distributed or CacheMode.Hybrid)
			{
				var distributedCache = sp.GetService<IDistributedCache>();
				if (distributedCache is not null
					&& !string.Equals(distributedCache.GetType().Name, "MemoryDistributedCache", StringComparison.Ordinal))
				{
					return new DistributedCacheTagTracker(
						distributedCache,
						sp.GetRequiredService<IOptions<CacheOptions>>(),
						sp.GetService<TimeProvider>());
				}
			}

			// Constructed explicitly: its meter comes from the container's factory, and no reflection-based
			// constructor selection is involved.
			return new InMemoryCacheTagTracker(
				sp.GetRequiredService<IMeterFactory>(),
				sp.GetRequiredService<IOptions<CacheOptions>>(),
				sp.GetService<ILogger<InMemoryCacheTagTracker>>());
		});

		// Register middleware
		services.TryAddSingleton<CachingMiddleware>();
		services.TryAddSingleton<CacheInvalidationMiddleware>();

		// Register conditional wrapper middleware concrete types for pipeline resolution
		services.TryAddSingleton<CachingMiddlewareWrapper>();
		services.TryAddSingleton<CacheInvalidationMiddlewareWrapper>();

		// Union in as IDispatchMiddleware -- without this the wrappers were only reachable via
		// UseCaching()'s explicit UseMiddleware<T>() calls, so the bare AddDispatchCaching() form (and
		// its Memory/Redis/Hybrid/Distributed siblings, which all funnel through this method) registered
		// the types but never ran them.
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IDispatchMiddleware, CachingMiddlewareWrapper>());
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IDispatchMiddleware, CacheInvalidationMiddlewareWrapper>());

		// DefaultCacheKeyBuilder takes the concrete serializer, so caching composed on its own must seat it
		// rather than rely on the consumer also having called AddDispatchPipeline/AddDispatchSerializer.
		services.TryAddSingleton<Excalibur.Dispatch.Serialization.DispatchJsonSerializer>();

		// Register cache services
		services.TryAddSingleton<ICacheInvalidationService, HybridCacheInvalidationService>();

		// Note: Projection caching services moved to Excalibur.Caching.Projections
		// Use services.AddExcaliburProjectionCaching() after AddDispatchCaching() for projection invalidation

		// Note: CachedRouterService decoration should be done in Excalibur.Patterns where the implementation belongs (architectural
		// boundary separation)

		// Use default key builder unless overridden
		services.TryAddSingleton<ICacheKeyBuilder, DefaultCacheKeyBuilder>();

		// Register cache result policy with a default policy that always caches
		services.TryAddSingleton<IResultCachePolicy>(new DefaultResultCachePolicy(static (_, _) => true));

		// Register AOT-safe cache policy registry (populated via IPostConfigureOptions)
		services.TryAddSingleton<CachePolicyRegistry>();
	}

	/// <summary>
	/// Wrapper middleware that conditionally applies caching based on configuration.
	/// </summary>
	/// <param name="options">Cache configuration options.</param>
	/// <param name="cachingMiddleware">The underlying caching middleware.</param>
	[SuppressMessage("CodeQuality", "CA1812:Avoid uninstantiated internal classes",
		Justification = "Class is instantiated by dependency injection container.")]
	internal sealed class CachingMiddlewareWrapper(IOptions<CacheOptions> options, CachingMiddleware cachingMiddleware) : IDispatchMiddleware
	{
		/// <inheritdoc />
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Cache;

		/// <inheritdoc />
		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken) =>
			options.Value.Enabled
				? cachingMiddleware.InvokeAsync(message, context, nextDelegate, cancellationToken)
				: nextDelegate(message, context, cancellationToken);
	}

	/// <summary>
	/// Wrapper middleware that conditionally applies cache invalidation based on configuration.
	/// </summary>
	/// <param name="options">Cache configuration options.</param>
	/// <param name="invalidationMiddleware">The underlying cache invalidation middleware.</param>
	[SuppressMessage("CodeQuality", "CA1812:Avoid uninstantiated internal classes",
		Justification = "Class is instantiated by dependency injection container.")]
	internal sealed class CacheInvalidationMiddlewareWrapper(
		IOptions<CacheOptions> options,
		CacheInvalidationMiddleware invalidationMiddleware) : IDispatchMiddleware
	{
		/// <inheritdoc />
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Cache;

		/// <inheritdoc />
		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken) =>
			options.Value.Enabled
				? invalidationMiddleware.InvokeAsync(message, context, nextDelegate, cancellationToken)
				: nextDelegate(message, context, cancellationToken);
	}

	/// <summary>
	/// Populates <see cref="CachePolicyRegistry"/> from cache policy actions accumulated during DI composition.
	/// Runs once on first <see cref="CacheOptions"/> resolution via <see cref="IPostConfigureOptions{TOptions}"/>.
	/// </summary>
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
		Justification = "Instantiated via DI through TryAddEnumerable ServiceDescriptor")]
	internal sealed class CachePolicyRegistryPopulator(
		CachePolicyRegistry registry,
		IServiceProvider serviceProvider) : IPostConfigureOptions<CacheOptions>
	{
		private volatile bool _populated;

		public void PostConfigure(string? name, CacheOptions options)
		{
			if (_populated)
			{
				return;
			}

			_populated = true;

			foreach (var registration in CachePolicyPendingRegistrations)
			{
				registration(registry, serviceProvider);
			}

			registry.Freeze();
		}
	}

	/// <summary>
	///     Binds only the <see cref="MsMemoryCacheOptions" /> members a consumer can express in
	///     configuration. Collaborators on that type are supplied in code, never from configuration.
	/// </summary>
	private static void BindMemoryCacheValues(IConfiguration configuration, MsMemoryCacheOptions options)
	{
		ArgumentNullException.ThrowIfNull(configuration);
		ArgumentNullException.ThrowIfNull(options);

		if (long.TryParse(configuration["SizeLimit"], CultureInfo.InvariantCulture, out var sizeLimit))
		{
			options.SizeLimit = sizeLimit;
		}

		if (double.TryParse(configuration["CompactionPercentage"], CultureInfo.InvariantCulture, out var compaction))
		{
			options.CompactionPercentage = compaction;
		}

		if (TimeSpan.TryParse(configuration["ExpirationScanFrequency"], CultureInfo.InvariantCulture, out var scan))
		{
			options.ExpirationScanFrequency = scan;
		}

		if (bool.TryParse(configuration["TrackStatistics"], out var trackStatistics))
		{
			options.TrackStatistics = trackStatistics;
		}
	}

	/// <summary>
	///     Binds only the <see cref="RedisCacheOptions" /> members a consumer can express in
	///     configuration. The nested StackExchange.Redis ConfigurationOptions carries collaborators with
	///     no configuration shape, so it is supplied in code via the configureRedis callback instead.
	/// </summary>
	private static void BindRedisCacheValues(IConfiguration configuration, RedisCacheOptions options)
	{
		ArgumentNullException.ThrowIfNull(configuration);
		ArgumentNullException.ThrowIfNull(options);

		var connection = configuration["Configuration"];
		if (!string.IsNullOrWhiteSpace(connection))
		{
			options.Configuration = connection;
		}

		var instanceName = configuration["InstanceName"];
		if (!string.IsNullOrWhiteSpace(instanceName))
		{
			options.InstanceName = instanceName;
		}
	}
}
