// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Performance;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.TypeResolution;
using Excalibur.Dispatch.ZeroAlloc;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Excalibur.Dispatch.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Provides extension methods for <see cref="IServiceCollection" /> to register dispatch messaging services.
/// </summary>
[SuppressMessage(
	"Maintainability",
	"CA1506:AvoidExcessiveClassCoupling",
	Justification =
		"This is the dispatch composition root, so it necessarily references every component it registers. "
		+ "The coupling is inherent to the registration surface rather than to any one method, and reducing "
		+ "it would mean splitting the consumer-facing AddDispatch entry points across types.")]
public static class DispatchServiceCollectionExtensions
{
	/// <summary>
	/// Registers <see cref="IMessageContextAccessor" />, which exposes the context of the dispatch the calling
	/// code is running in.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The configured <see cref="IServiceCollection" />. </returns>
	/// <remarks>
	/// <para>
	/// The accessor is not registered by default. A handler receives its context as a parameter of
	/// <c>HandleAsync</c>, and a dispatcher on a host without the accessor publishes nothing, which saves an
	/// execution-context copy on every dispatch. Call this when code that cannot be handed the context, such as a
	/// service beneath a handler, has to read it.
	/// </para>
	/// <para>
	/// With the accessor registered, a <c>DispatchAsync(message, cancellationToken)</c> call made while a dispatch
	/// is running becomes a child of that dispatch. Without it, that call always starts a new root; pass
	/// <c>context.CreateChildContext()</c> to dispatch a child.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException"> <paramref name="services" /> is null. </exception>
	public static IServiceCollection AddMessageContextAccessor(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.TryAddSingleton<IMessageContextAccessor, MessageContextAccessor>();
		return services;
	}

	/// <summary>
	/// Registers the core Dispatch services and middleware pipeline.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The configured <see cref="IServiceCollection" />. </returns>
	[SuppressMessage(
		"Maintainability",
		"CA1506:AvoidExcessiveClassCoupling",
		Justification =
			"This is the pipeline composition root, so it necessarily references every component it registers.")]
	public static IServiceCollection AddDispatchPipeline(this IServiceCollection services)
	{
		// Registered here rather than left to the consumer because pipeline components resolve it —
		// CircuitBreakerMiddleware times its open-duration deadline from it. `AddSystemTimeProvider` existed
		// but had NO callers, so nothing put a TimeProvider in the container and any component depending on
		// one would have failed to resolve. TryAdd, so a test or a consumer can substitute a fake clock.
		RegisterTimeProvider(services);

		// Same reasoning as the TimeProvider above, and the same failure if it is omitted: InboxMiddleware
		// resolves ITenantContext and IOptions<TenantContextOptions> as REQUIRED constructor parameters, and
		// PipelineBuilder constructs middleware from "services from the container AND default values" -- so
		// while those parameters were optional, an unregistered tenant context was silently filled with
		// null and the deployment's tenant partition depended on whether any unrelated feature happened to
		// register one. Required parameters make that inexpressible, which means the pipeline core has to
		// supply them or UseInbox() cannot build.
		// TryAdd throughout, so a consumer who called AddMultiTenancy() or registered their own resolving
		// context keeps theirs and this adds nothing.
		//
		// GUARDED for the same reason as the baggage block below, and the comment there predicted this
		// exactly: AddDefaultTenantContext calls AddOptions<TenantContextOptions>().ValidateOnStart(), and
		// the Configure<StartupValidatorOptions> that ValidateOnStart registers is ADDITIVE -- so an
		// unguarded repeat AddDispatchPipeline() accumulates one descriptor per call. The sentinel is the
		// consistency validator AddDefaultTenantContext TryAddEnumerable's, which is present exactly when
		// this has already run. Caught by AddDispatchIdempotenceShould rather than by reading.
		if (!services.Any(static d => d.ServiceType == typeof(IValidateOptions<TenantContextOptions>)))
		{
			_ = services.AddDefaultTenantContext();
		}

		// Baggage propagation is default-deny, and the caps that bound an opted-in key are only meaningful
		// if a misconfigured one fails at startup. Registering the options here rather than leaving it to
		// the consumer is what makes ValidateOnStart non-vacuous: without a registered validator the call
		// has nothing to run, and a cap that could never admit an entry would drop every allowed key in
		// silence while the configuration still read as though propagation were on.
		// Guarded so a repeat AddDispatchPipeline() adds nothing. ValidateOnStart TryAdds the startup
		// validator itself, but the Configure<StartupValidatorOptions> it registers is additive, so an
		// unguarded repeat call accumulates one descriptor every time. Measured on .NET 10;
		// AddOptions<T>() on its own is re-callable. The sentinel is the validator registered just
		// below: it is TryAddEnumerable'd, so it is present exactly when this block has already run.
		if (!services.Any(static d =>
			d.ServiceType == typeof(IValidateOptions<Excalibur.Dispatch.Options.BaggagePropagationOptions>)))
		{
			_ = services.AddOptions<Excalibur.Dispatch.Options.BaggagePropagationOptions>().ValidateOnStart();
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<Excalibur.Dispatch.Options.BaggagePropagationOptions>,
				Excalibur.Dispatch.Configuration.BaggagePropagationOptionsValidator>());

		services.TryAddSingleton<IMessageBusProvider, MessageBusProvider>();
		// In-process wake shared by the outbox staging middleware (producer) and the outbox background service
		// (consumer), so a message staged in this process is drained without waiting out the polling interval.
		services.TryAddSingleton(static _ => new Excalibur.Dispatch.Outbox.OutboxDispatchSignal());
		services.TryAddSingleton<IMessageContextPool>(static sp => new MessageContextPool(sp));
		services.TryAddSingleton<IMessageContextFactory>(static sp =>
			new PooledMessageContextFactory(sp.GetRequiredService<IMessageContextPool>()));
		services.TryAddSingleton<IMiddlewareApplicabilityStrategy, DefaultMiddlewareApplicabilityStrategy>();
		services.TryAddSingleton<IPipelineProfileRegistry, PipelineProfileRegistry>();

		// Cache freezing. PerformanceOptions.AutoFreezeOnStart defaults to TRUE and the handler doc
		// comments tell consumers freezing happens automatically at startup, so both the manager and the
		// hosted service that acts on that option have to be in the container: without them the option is
		// settable, the promise is documented, and nothing ever freezes.
		services.TryAddSingleton<IDispatchCacheManager>(static sp => new DispatchCacheManager(
			sp.GetService<ILogger<DispatchCacheManager>>(),
			freezeLockTimeout: null));
		// Constructed by factory, not by the activator: the lifetime is optional (a container composed
		// without a generic host has none) and the activator cannot supply a missing constructor argument.
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DispatchCacheOptimizationHostedService>(static sp =>
			new DispatchCacheOptimizationHostedService(
				sp.GetRequiredService<IDispatchCacheManager>(),
				sp.GetService<IHostApplicationLifetime>(),
				sp.GetRequiredService<IOptions<DispatchOptions>>(),
				sp.GetService<ILogger<DispatchCacheOptimizationHostedService>>())));

		// Transport context resolution - enables pipeline profile selection based on message origin
		services.TryAddSingleton<TransportBindingRegistry>();
		services.TryAddSingleton<ITransportContextProvider, TransportContextProvider>();

		services.TryAddSingleton<IDispatcher, Dispatcher>();
		services.TryAddSingleton<IStreamingDispatcher>(static sp =>
			(IStreamingDispatcher)sp.GetRequiredService<IDispatcher>());
		services.TryAddSingleton<IProgressDispatcher>(static sp =>
			(IProgressDispatcher)sp.GetRequiredService<IDispatcher>());
		// Fallback for a container composed with AddDispatchPipeline() alone: discovers middleware from DI
		// via GetServices<IDispatchMiddleware>(). Both AddDispatch entry points replace these registrations
		// (Services.Replace) with the builder-composed pipeline, which is itself built when first resolved
		// and unions in the same GetServices<IDispatchMiddleware>() registrations.
		services.TryAddSingleton<IDispatchPipeline>(sp => new DispatchPipeline(
			sp.GetServices<IDispatchMiddleware>(),
			sp.GetRequiredService<IMiddlewareApplicabilityStrategy>()));
		services.TryAddSingleton<IDispatchMiddlewareInvoker>(sp => new DispatchMiddlewareInvoker(
			sp.GetServices<IDispatchMiddleware>(),
			sp.GetRequiredService<IMiddlewareApplicabilityStrategy>()));
		services.TryAddSingleton<IDictionary<string, MessageBusOptions>>(static _ =>
			new Dictionary<string, MessageBusOptions>(StringComparer.Ordinal));
		services.TryAddSingleton<IRetryPolicy>(static _ => NoOpRetryPolicy.Instance);
		// Shared failure classifier (S-A): the single retry-vs-dead-letter taxonomy consumed by
		// the retry policy/middleware and the outbox/inbox/CDC processors. Consumers override via TryAdd.
		services.TryAddSingleton<IMessageFailureClassifier, DefaultMessageFailureClassifier>();

		// The outbox and inbox drains take this registry as a REQUIRED constructor dependency, so a host
		// that has not opted into the Polly package would otherwise fail to construct them. This is the
		// registration that makes a plain host work, and it is a real bounded registry rather than a
		// silent no-op: the drains used to fall back to a null registry that handed out breakers which
		// never opened, which is indistinguishable at runtime from having protection. The Polly package
		// RemoveAll()s this registration before substituting its own, so opting in still wins.
		services.TryAddSingleton<ITransportCircuitBreakerRegistry, TransportCircuitBreakerRegistry>();
		services.TryAddSingleton<FinalDispatchHandler>();

		// Select the compatibility facade over the shared compiled invocation authority.
		services.ConfigureHandlerInvoker();

		// Retain the runtime-selected activator defaults. Both use preserved context-binding metadata
		// without expression compilation; event serialization has a separate runtime-dependent default.
		if (RuntimeFeature.IsDynamicCodeSupported)
		{
			services.TryAddSingleton<IHandlerActivator, HandlerActivator>();
		}
		else
		{
			// Resolves from the container; interface/registered context binding is preferred, with
			// preserved property metadata as a fallback. No expression compilation is required.
			services.TryAddSingleton<IHandlerActivator, AotHandlerActivator>();
		}

		services.TryAddSingleton<DispatchJsonSerializer>();

		if (RuntimeFeature.IsDynamicCodeSupported)
		{
			// JSON-first default. Consumers override with a binary serializer package (for example
			// AddMemoryPackSerializer()), which registers its own IEventSerializer. The optional
			// consumer-registered event-type registry (AddEventTypes<T>()) lets this serializer resolve
			// registered types without a scan; no registry leaves its behaviour unchanged.
			RegisterReflectionEventSerializer(services);
		}
		else
		{
			// No default is possible here -- see AotEventSerializerRequirement. Resolving the serializer
			// fails, naming the call that fixes it; a composition that never resolves one is unaffected.
			AotEventSerializerRequirement.Register(services);
		}

		// Default no-op telemetry sanitizer — overridden by AddDispatchObservability() with HashingTelemetrySanitizer
		services.TryAddSingleton<Excalibur.Dispatch.Telemetry.ITelemetrySanitizer>(
			static _ => Excalibur.Dispatch.Telemetry.NullTelemetrySanitizer.Instance);

		// Logging is infrastructure this registration owns, not something the consumer must remember.
		// AddHttpClient() calls AddLogging() for exactly this reason: every component it seats takes an
		// ILogger, so the extension that seats them makes ILogger resolvable. AddLogging is try-add based
		// and idempotent, so a host that has already configured logging — or that uses a Host builder —
		// is unaffected. This ENABLES logging; it is not a null-logger fallback, which would silence a
		// host that merely forgot the call.
		_ = services.AddLogging();

		// Default no-op message metrics, the sibling of the sanitizer above and for the same reason:
		// recording is a cross-cutting concern and must never be why a message fails to dispatch.
		// Any consumer registration replaces this one.
		services.TryAddSingleton<Excalibur.Dispatch.Diagnostics.IMessageMetrics>(
			static _ => Excalibur.Dispatch.Diagnostics.NullMessageMetrics.Instance);

		// Seat the default profile's middleware. Read from the same list the profile declares itself
		// from, so "declared but not registered" is not a state this framework can be in: a zero-config
		// AddDispatch() yields a pipeline that runs, rather than one that warns seven times and does
		// nothing. Try-add semantics throughout, so a consumer's own registration always wins.
		foreach (var entry in DefaultPipelineProfiles.DefaultProfileMiddleware)
		{
			entry.Register(services);
		}

		// Register telemetry provider by default so metrics and traces are emitted
		// automatically when the consumer adds OpenTelemetry with AddDispatchInstrumentation().
		// This follows the ASP.NET Core pattern: instrumentation is always available,
		// consumers just need to subscribe via AddOpenTelemetry().
		// Same reason. AddDispatchTelemetry's Configure is deliberately ADDITIVE -- a consumer calling it
		// twice with different lambdas must get both -- so the fix belongs at this internal call site,
		// not in that public method's semantics.
		if (!services.Any(static d => d.ServiceType == typeof(IConfigureOptions<DispatchTelemetryOptions>)))
		{
			_ = services.AddDispatchTelemetry();
		}

		// Captures handler ServiceLifetimes (built lazily from the final descriptor set) so the
		// singleton LocalMessageBus resolves scoped handlers from a scope, never the root container.
		services.TryAddSingleton(new HandlerLifetimeRegistry(services));

		// LocalMessageBus and Dispatcher both resolve IHandlerRegistry, which is built from the DI
		// descriptor set by AddDispatchHandlers. Calling it here with no assemblies scans nothing -- it only
		// seats the registry factory (TryAdd), so the pipeline this method advertises can actually be
		// constructed. AddDispatch's later AddDispatchHandlers(assemblies) call still registers the scanned
		// handlers; the registry reads the descriptor set lazily at resolve time, so it sees them.
		_ = services.AddDispatchHandlers();

		services.TryAddSingleton<LocalMessageBus>();
		_ = services.AddMessageBus(
			"Local",
			isRemote: false,
			static sp => sp.GetRequiredService<LocalMessageBus>());

		// Note: Routing functionality will be registered when AddDispatchRouting() is called explicitly This allows pay-for-play routing
		// configuration based on requirements
		return services;
	}

	/// <summary>
	/// Registers the reflection-based JSON event serializer. Only reached where the runtime supports
	/// dynamic code.
	/// </summary>
	[UnconditionalSuppressMessage(
		"Trimming",
		"IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
		Justification =
			"The only call site is behind RuntimeFeature.IsDynamicCodeSupported. The native compiler substitutes "
			+ "that property to false and removes the branch, so this serializer is never constructed in a trimmed, "
			+ "natively compiled application; where it is constructed, the reflection it performs is available.")]
	[UnconditionalSuppressMessage(
		"AOT",
		"IL3050:Members annotated with 'RequiresDynamicCodeAttribute' may break when AOT compiling",
		Justification =
			"The only call site is behind RuntimeFeature.IsDynamicCodeSupported, and the native compiler removes "
			+ "that branch, so the dynamic code this serializer needs is never required in a natively compiled "
			+ "application.")]
	private static void RegisterReflectionEventSerializer(IServiceCollection services) =>
		services.TryAddSingleton<IEventSerializer>(static sp => new JsonEventSerializer(sp.GetService<IEventTypeRegistry>()));

	/// <summary>
	/// Registers the system <see cref="TimeProvider"/> unless the consumer already supplied one.
	/// </summary>
	/// <remarks>
	/// Pipeline components resolve <see cref="TimeProvider"/> from the container — CircuitBreakerMiddleware
	/// times its open-duration deadline from it. A public <c>AddSystemTimeProvider</c> extension existed but
	/// had NO callers, so nothing ever placed a TimeProvider in the container and any component taking one
	/// would have failed to resolve. <c>TryAdd</c> keeps a consumer's or a test's fake clock winning.
	/// Extracted to its own method so the registration does not push AddDispatchPipeline over its class-
	/// coupling budget.
	/// </remarks>
	private static void RegisterTimeProvider(IServiceCollection services) =>
		services.TryAddSingleton(static _ => TimeProvider.System);


	/// <summary>
	/// Registers dispatch handlers found in the provided assemblies and/or previously registered
	/// via <c>AddDiscoveredHandlers()</c> or <c>AddHandlersFromAssembly()</c>.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="assembliesToScan"> Assemblies containing handlers or <c> null </c>. </param>
	/// <returns> The configured <see cref="IServiceCollection" />. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="services" /> is <c> null </c>. </exception>
	/// <remarks>
	/// <para>
	/// Handler discovery uses a single, explicit, consumer-controlled mechanism:
	/// </para>
	/// <list type="number">
	/// <item><description>
	/// Handlers registered in the DI container (via <c>AddHandlersFromAssembly</c>,
	/// <c>AddDiscoveredHandlers</c>, or manual <c>services.AddScoped&lt;IActionHandler&lt;T&gt;, MyHandler&gt;()</c>)
	/// are discovered by scanning <see cref="IServiceCollection"/> for handler interface descriptors.
	/// </description></item>
	/// <item><description>
	/// If <paramref name="assembliesToScan"/> is provided, those assemblies are scanned via reflection
	/// and their handler types are registered with the DI container before the scan.
	/// </description></item>
	/// </list>
	/// <para>
	/// <b>This method</b> performs no implicit discovery: it registers what is already in the
	/// <see cref="IServiceCollection" /> plus the assemblies you pass, and nothing else. It does not walk
	/// <c>AppDomain.CurrentDomain.GetAssemblies()</c> looking for handlers, so you control exactly which
	/// handlers this call registers.
	/// </para>
	/// <para>
	/// That is a statement about this method rather than about the framework as a whole, and the
	/// distinction matters when you are sizing cold start for a trimmed or serverless deployment. Four
	/// components in this assembly do enumerate loaded assemblies, and they behave differently:
	/// </para>
	/// <list type="bullet">
	/// <item><description>
	/// <b>Message-type registry</b> and <b>type resolver</b> — both return before scanning when dynamic
	/// code is unsupported, so <b>neither scans under Native AOT</b>. The type resolver additionally scans
	/// only when its caller opts in, which is off by default.
	/// </description></item>
	/// <item><description>
	/// <b>JSON event deserialization</b> — scans once per unresolved type name as a last-resort fallback
	/// and memoizes the result in a bounded cache. It is <b>not</b> disabled under Native AOT and is
	/// annotated as trim-unsafe, so publish it trimmed only with the types declared.
	/// </description></item>
	/// <item><description>
	/// <b>Streaming-handler health check</b> — resolves registered streaming handlers from the service
	/// provider and <b>does not scan</b>. Reporting healthy requires a registered handler that actually
	/// resolves, so a type that is compiled in but unregistered reports degraded rather than healthy. An
	/// ambient scan is available as an explicit opt-in and is trim-unsafe when taken.
	/// </description></item>
	/// </list>
	/// <para>
	/// So on an ahead-of-time published host, the two discovery paths and the health check cost nothing,
	/// and the single remaining fallback — JSON event deserialization — is paid at most once per
	/// unresolved type name, on first miss, not per message. To remove it rather than cache it, use
	/// source-generated handler registration together with an explicit message-type registry and declared
	/// event types.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode(
		"Scans the supplied assemblies for handler types, which trimming may remove. Call the no-assembly overload "
		+ "with source-generated handler registration for an ahead-of-time compatible composition.")]
	public static IServiceCollection AddDispatchHandlers(this IServiceCollection services, params Assembly[]? assembliesToScan)
	{
		ArgumentNullException.ThrowIfNull(services);

		var assemblies = assembliesToScan ?? [];

		// Step 1: If assemblies were provided, scan them and register their handlers in DI.
		// This is the reflection path for consumers using AddDispatch(typeof(Program).Assembly).
		RegisterMessageHandlers(services, assemblies);

		return services.AddDispatchHandlers();
	}

	/// <summary>
	/// Registers the handler registry over the handlers already present in the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The configured <see cref="IServiceCollection" />. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="services" /> is <c> null </c>. </exception>
	/// <remarks>
	/// <para>
	/// This overload scans no assemblies. It builds <c>IHandlerRegistry</c> from the DI descriptor set,
	/// so it discovers exactly the handlers already registered -- by source-generated registration, or by
	/// hand. For Native AOT, use source-generated registration or the typed action, event and document
	/// registration helpers. Ordinary DI descriptors preserve constructor metadata but do not guarantee
	/// the property metadata needed for reflective context binding.
	/// </para>
	/// <para>
	/// To discover handlers by scanning an assembly instead, call
	/// <see cref="AddDispatchHandlers(IServiceCollection, Assembly[])" />, which is annotated because that
	/// scan is not statically analysable.
	/// </para>
	/// </remarks>
	[UnconditionalSuppressMessage(
		"Trimming",
		"IL2072:Target parameter of 'HandlerRegistry.Register' has DynamicallyAccessedMemberTypes requirements.",
		Justification =
			"Typed handler descriptors carry annotated constructor/property metadata and bypass this compatibility branch. "
			+ "Ordinary descriptors remain supported for managed applications and generated compositions that preserve their "
			+ "own metadata. Ordinary DI registration alone does not preserve context properties under trimming; Native AOT "
			+ "consumers must use typed/source-generated registration or explicitly annotated registry registration.")]
	public static IServiceCollection AddDispatchHandlers(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Build IHandlerRegistry from DI ServiceDescriptors.
		// This is the single source of truth — it discovers every handler that was registered
		// via AddDiscoveredHandlers() (AOT), AddHandlersFromAssembly() (reflection), or
		// manual DI registration. No magic AppDomain scanning.
		services.TryAddSingleton<IHandlerRegistry>(serviceProvider =>
		{
			var registry = new HandlerRegistry();
			var sharedHandlerTypes = new HashSet<Type>();

			var handlerInterfaces = new[]
			{
				typeof(IActionHandler<>), typeof(IActionHandler<,>), typeof(IEventHandler<>), typeof(IDocumentHandler<>),
			};

			foreach (var descriptor in services)
			{
				if (descriptor is PreservedHandlerServiceDescriptor preserved)
				{
					var serviceType = preserved.ServiceType;
					var expectsResponse = serviceType.GetGenericTypeDefinition() == typeof(IActionHandler<,>);
					var arguments = serviceType.GetGenericArguments();
					registry.Register(arguments[0], preserved.HandlerType, expectsResponse, expectsResponse ? arguments[1] : null);
					if (preserved.Lifetime == ServiceLifetime.Singleton)
					{
						_ = sharedHandlerTypes.Add(preserved.HandlerType);
					}

					continue;
				}

				if (descriptor.ServiceType.IsGenericType)
				{
					var genericDef = descriptor.ServiceType.GetGenericTypeDefinition();
					if (handlerInterfaces.Contains(genericDef))
					{
						var messageType = descriptor.ServiceType.GetGenericArguments()[0];
						// keyed-safe accessors handle the keyed/non-keyed distinction.
						// Refused rather than skipped: a descriptor with no implementation type contributes no
						// index entry, and an unindexed handler is registered, resolvable, and never invoked.
						var implementationType = descriptor.GetImplementationType();
						var instance = descriptor.GetImplementationInstance();

						// An action has exactly one handler, so a factory registration is resolved through its
						// service type and needs no implementation type. Event and document handlers can have
						// several registrations per service type, so a factory there stays refused.
						var actionFactory = implementationType is null && instance is null && !descriptor.IsKeyedService
							&& (genericDef == typeof(IActionHandler<>) || genericDef == typeof(IActionHandler<,>));
						var handlerType = actionFactory
							? descriptor.ServiceType
							: HandlerRegistry.RequireIndexableHandlerType(descriptor.ServiceType, implementationType, instance);

						if (handlerType is { IsAbstract: false, IsInterface: false } || actionFactory)
						{
							var expectsResponse = genericDef == typeof(IActionHandler<,>);
							var responseType = expectsResponse ? descriptor.ServiceType.GetGenericArguments()[1] : null;
							registry.Register(messageType, handlerType, expectsResponse, responseType);
							if (descriptor.Lifetime == ServiceLifetime.Singleton && !actionFactory)
							{
								_ = sharedHandlerTypes.Add(handlerType);
							}

							// An instance or factory registration is the registered object itself: dispatch must
							// resolve it rather than construct the concrete type.
							if (implementationType is null && !descriptor.IsKeyedService)
							{
								registry.RegisterService(handlerType, instance, descriptor.ServiceType);
							}
						}
					}
				}
			}

			if (registry is HandlerRegistry concreteRegistry)
			{
				concreteRegistry.PrecomputeSnapshots();
			}

			var registryEntries = registry.GetAll();
			// ALSO collect handlers shared by their CONCRETE registration. The walk above only sees
			// descriptors whose service type is a handler INTERFACE, but activation resolves the CONCRETE
			// type -- so AddSingleton<THandler>() shares the instance in fact while leaving the interface
			// descriptor at its default transient lifetime, and the refusal below never saw it. A MISSED
			// refusal is the dangerous direction here: the arrangement runs, concurrent dispatches read each
			// other's tenant and correlation id, and nothing reports it. A spurious refusal would at least
			// be loud.
			CollectConcretelySharedHandlers(services, registryEntries, sharedHandlerTypes);

			RefuseSharedContextReceivingHandlers(registryEntries, sharedHandlerTypes);

			// Invocation preflight belongs to the ordinary LocalMessageBus construction, after
			// its actual invoker has been resolved. Registry construction must neither activate
			// handlers nor assume a custom invoker needs framework-generated plans.

			return registry;
		});

		return services;
	}


	/// <summary>
	/// Adds handlers whose own concrete registration is shared across dispatches to
	/// <paramref name="sharedHandlerTypes"/>.
	/// </summary>
	/// <remarks>
	/// A self-registration (<c>ServiceType == ImplementationType</c>) at <see cref="ServiceLifetime.Singleton"/>,
	/// or any registration supplying a ready-made instance, means every dispatch gets the same object. Only
	/// handler types already in the index are considered, so this cannot widen the refusal to a type the
	/// dispatcher never activates. A registration the framework's own scan made is skipped: it is transient
	/// by construction and shares nothing.
	/// </remarks>
	private static void CollectConcretelySharedHandlers(
		IServiceCollection services,
		IReadOnlyList<IHandlerRegistryEntry> entries,
		HashSet<Type> sharedHandlerTypes)
	{
		var indexed = new HashSet<Type>();
		foreach (var entry in entries)
		{
			if (entry is HandlerRegistryEntry concrete)
			{
				_ = indexed.Add(concrete.HandlerType);
			}
		}

		if (indexed.Count == 0)
		{
			return;
		}

		foreach (var descriptor in services)
		{
			if (descriptor is ScannedHandlerServiceDescriptor || !indexed.Contains(descriptor.ServiceType))
			{
				continue;
			}

			// SHARING IS A PROPERTY OF THE LIFETIME, not of how the instance is produced. A singleton
			// descriptor for this handler type yields one object for the whole container whether it names an
			// implementation type, a derived implementation type, a factory, or a ready-made instance. An
			// earlier version of this check also required the implementation type to BE the service type,
			// which silently excluded both AddSingleton<H>(sp => ...) and AddSingleton<H, Derived>() -- two
			// ordinary registration shapes, left unrefused in the direction that leaks.
			//
			// SCOPED SHARES TOO. A scope outlives a dispatch, so every dispatch issued inside one scope gets
			// the same instance: two that overlap (Task.WhenAll in one request), or a handler whose nested
			// dispatch is handled by its own type, each overwrite the context the other is still reading.
			// Only Transient gives a dispatch an instance of its own.
			//
			// Keyed registrations are excluded because the dispatch path resolves the handler type unkeyed, so
			// a keyed singleton is not the instance it would get.
			var sharesOneInstance = !descriptor.IsKeyedService
				&& (descriptor.Lifetime != ServiceLifetime.Transient
					|| descriptor.GetImplementationInstance() is not null);

			if (sharesOneInstance)
			{
				_ = sharedHandlerTypes.Add(descriptor.ServiceType);
			}
		}
	}

	/// <summary>
	/// Refuses a composition in which one handler instance is shared by every dispatch AND has the message
	/// context written into it on every dispatch. The context is per-message state; on a shared instance,
	/// concurrent dispatches overwrite it, and each then reads another dispatch's tenant and correlation id.
	/// </summary>
	/// <remarks>
	/// Runs once, when the handler index is first built: at host start-up or on the first dispatch, whichever
	/// comes first. Nothing on the dispatch path changes.
	/// </remarks>
	private static void RefuseSharedContextReceivingHandlers(
		IReadOnlyList<IHandlerRegistryEntry> entries,
		HashSet<Type> sharedHandlerTypes)
	{
		if (sharedHandlerTypes.Count == 0)
		{
			return;
		}

		foreach (var entry in entries)
		{
			if (entry is HandlerRegistryEntry concrete
				&& sharedHandlerTypes.Contains(concrete.HandlerType)
				&& HandlerActivator.ReceivesContextPerDispatch(concrete.HandlerType))
			{
				throw new InvalidOperationException(
					$"Handler '{concrete.HandlerType.FullName}' is registered Singleton, Scoped or as an instance, and "
					+ "receives the message context on every dispatch, through IMessageContextAware or a settable "
					+ "IMessageContext property. One shared instance would hold whichever dispatch's context was "
					+ "written last, so overlapping dispatches would read each other's tenant and correlation id. "
					+ "Register the handler Transient so every dispatch activates its own, or use the context "
					+ "parameter of HandleAsync instead of holding one. Scoped is not sufficient: a scope outlives a dispatch, so two dispatches sharing one "
					+ "scope share the handler.");
			}
		}
	}

	/// <summary>
	/// Registers the core Dispatch pipeline and message handlers.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="assembliesToScan">
	/// Assemblies containing handlers. When none are supplied, handlers are discovered from the entry
	/// assembly.
	/// </param>
	/// <returns> The <see cref="IDispatchBuilder" />, so components can be chained directly off this call. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="services" /> is <c> null </c>. </exception>
	/// <remarks>
	/// Handlers discovered from the entry assembly are registered as transient, and never replace a
	/// handler already registered for the same message: an implicit scan does not outrank a registration
	/// the consumer wrote by hand.
	/// </remarks>
	/// <example>
	/// <code>
	/// // Zero configuration: handlers are discovered from the entry assembly.
	/// services.AddDispatch();
	///
	/// // Explicit: scan the named assemblies instead.
	/// services.AddDispatch(typeof(Program).Assembly);
	/// </code>
	/// </example>
	[RequiresUnreferencedCode("Discovers handlers by scanning assemblies, which requires types that trimming may remove. Use the source-generated handler registration for an ahead-of-time compatible composition.")]
	public static IDispatchBuilder AddDispatch(this IServiceCollection services, params Assembly[]? assembliesToScan)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Ensure MessageTypeResolver is initialized
		_ = MessageTypeResolver.Instance;

		var assemblies = assembliesToScan ?? [];

		// Zero-config: when the caller named no assembly, discover handlers from the entry assembly.
		//
		// A bare AddDispatch() reaches this overload. The configure-action overload performs no implicit
		// assembly scan, so consumers can use it for explicit, trimming-compatible composition.
		//
		// Nothing is imposed on a caller who named their assemblies; this fires only when they named none.
		// The scan itself is deferential — RegisterMessageHandlers uses TryAdd, so a handler the consumer
		// registered explicitly wins over one merely found — and it registers discovered handlers as transient.
		if (assemblies.Length == 0)
		{
			var entryAssembly = Assembly.GetEntryAssembly();
			if (entryAssembly != null)
			{
				assemblies = [entryAssembly];
			}
		}

		_ = services.AddDispatchPipeline();
		_ = services.AddDispatchHandlers(assemblies);

		// Guard: if a builder-based AddDispatch(configure) already called Build(),
		// skip — the builder path already materialized the pipeline.
		if (services.Any(static d => d.ServiceType == typeof(DispatchBuilderSentinel)))
		{
			return new DispatchBuilder(services);
		}

		// A builder over the same collection: the composition state lives with the collection, so this
		// continues the composition rather than starting one beside it.
		var builder = new DispatchBuilder(services);

		// This route never calls Build(), so it must reach the registrations Build() would otherwise apply
		// directly -- otherwise a composition assembled through this overload validates nothing at start-up
		// and gets neither the empty-composition warning nor the fail-closed authorization guard that
		// AddDispatch(configure) callers receive.
		builder.RegisterOptions();
		builder.RegisterStartupSafetyNets();

		// The pipeline itself, registered as a factory that runs when it is first resolved. This is what
		// makes the builder returned below a live one: a Use*() chained off it lands in the composition the
		// factory reads, so it is in the pipeline. Without it this route composed only from
		// IDispatchMiddleware registrations and every Use*() made here was accepted and silently ignored.
		// Middleware registered later through AddDispatchMiddleware<T>() is still seen: the composed
		// pipeline unions in the registered IDispatchMiddleware set when it is built.
		builder.RegisterPipelineComposition();

		return builder;
	}

	/// <summary>
	/// Registers the core Dispatch pipeline and allows configuration via a builder action.
	/// This is the recommended primary entry point for Dispatch configuration.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> An optional action to configure the <see cref="IDispatchBuilder" />. </param>
	/// <returns> The <see cref="IDispatchBuilder" />, so components can be chained directly off this call. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="services" /> is <c> null </c>. </exception>
	/// <example>
	/// <code>
	/// services.AddDispatch(dispatch =>
	/// {
	///     dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
	///     dispatch.AddPipeline("default", pipeline => pipeline.UseValidation());
	/// });
	/// </code>
	/// </example>
	/// <remarks>
	/// <para>
	/// <paramref name="configure" /> has no default value, so a no-argument <c> AddDispatch() </c> call
	/// resolves to <see cref="AddDispatch(IServiceCollection, Assembly[])" /> rather than to this overload.
	/// That overload discovers handlers from the entry assembly when none were named; this one registers
	/// exactly the handlers <paramref name="configure" /> names, so it introduces no assembly scanning of
	/// its own. A composition that names no handler at all still starts, and logs a warning at start-up
	/// naming the calls that register some.
	/// </para>
	/// <para>
	/// Framework invokers use compiled invocation registrations in both managed and Native AOT applications.
	/// Supply them through source generation, the typed handler registration helpers, or explicit compiled
	/// invoker registration. Ordinary DI descriptors alone do not create an invocation plan. When the
	/// framework local bus is first resolved, its metadata validation reports missing plans before handler
	/// activation. A custom invoker owns its own invocation contract.
	/// </para>
	/// <para>
	/// Trimming and Native AOT also require preserved handler constructor and context-binding metadata.
	/// Typed and generated registration supply their declared metadata requirements. Interface or registered
	/// context setters avoid property discovery; the property fallback uses preserved metadata without
	/// runtime code generation. Serialization and other configured components have their own requirements.
	/// </para>
	/// <para>
	/// What is true of this call is not true of everything reached through it: what
	/// <paramref name="configure" /> registers determines whether the composition stays scanning-free.
	/// Registering handlers by name keeps it so; discovering them from an assembly does not, whatever this
	/// overload does.
	/// </para>
	/// </remarks>
	public static IDispatchBuilder AddDispatch(
		this IServiceCollection services,
		Action<IDispatchBuilder>? configure)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Ensure MessageTypeResolver is initialized
		_ = MessageTypeResolver.Instance;

		// Add core pipeline
		_ = services.AddDispatchPipeline();

		// Ensure IHandlerRegistry is registered (required by LocalMessageBus)
		// This allows the builder pattern to work without explicitly calling AddHandlersFromAssembly
		_ = services.AddDispatchHandlers();

		// A SECOND AddDispatch(configure) on one collection is NOT refused, and that is deliberate.
		// Two independently-authored libraries may each configure dispatch on the same collection, and
		// the conformance kit's idempotence gate invokes a consumer's whole registration action twice to
		// prove exactly that is safe. Microsoft's equivalent accumulates rather than refusing: two calls
		// to services.Configure<TOptions> both apply. Throwing here broke that contract for every
		// consumer deriving MinimalWiringConformanceTestKit.
		//
		// Both calls' configuration survives, and it is worth saying HOW, because Build() below does run
		// per call and that looks like it should lose something. Accumulation and materialisation are
		// separate: every builder over one service collection shares one DispatchBuilderState, so a
		// second configure accumulates into the same middleware set, options instance and pipeline
		// callbacks that the registered composition reads when the provider resolves it. Materialisation
		// is what is guarded -- Build() short-circuits once the composition is registered -- so the
		// second call adds no duplicate registrations. UseMiddleware is idempotent by concrete type, so
		// replaying one registration action, which our own conformance idempotence gate does, seats each
		// middleware once rather than twice.
		//
		// Superseded wording, quoted so anyone who absorbed it recognises it: "The underlying defect is
		// eager materialisation ... one call's middleware, validation and timeout settings can still be
		// lost ... tracked separately." The losses it described were each closed by a different change --
		// shared builder state, UseMiddleware registering its own descriptor, the options Configure
		// closure reading the shared instance lazily, and the authorization fail-closed check moving to a
		// start-up validator that reads the finished composition. Pinned by the two-caller and
		// replayed-action arms in DispatchCompositionIsContinuableShould.

		// Mark that a builder-based configuration was applied, preventing subsequent
		// parameterless AddDispatch() calls from overwriting the middleware invoker.
		services.TryAddSingleton<DispatchBuilderSentinel>();

		// No default is applied to handler lifetime: a handler gets the lifetime it was registered with.
		var builder = new DispatchBuilder(services);
		configure?.Invoke(builder);

		// This overload deliberately does NOT scan for handlers. It once fell back to
		// Assembly.GetEntryAssembly() whenever the configure action named none, and that single branch
		// made the trim analyser treat EVERY caller as reflective — including a caller who composed
		// entirely from source-generated registrations and reflected over nothing. The analyser reads the
		// body, not the argument, so no runtime condition could have narrowed it: the scan had to leave
		// the method for the diagnostic to stop reaching correct consumers.
		//
		// Zero-config is unaffected. A bare AddDispatch() cannot reach this overload at all — configure
		// has no default value, so overload resolution sends it to AddDispatch(params Assembly[]), which
		// discovers the entry assembly and carries the honest annotation for doing so.
		//
		// Materialize pipelines — without this call, ConfigurePipeline() configurations are silently lost.
		// Build() also registers the empty-composition warning and the fail-closed authorization guard
		// (DispatchBuilder.RegisterStartupSafetyNets()) — the params route (AddDispatch(Assembly[]), which
		// never calls Build()) reaches the same registrations, and the same deferred pipeline composition,
		// by calling those methods directly.
		_ = builder.Build();

		return builder;
	}

	/// <summary>
	/// Registers the Dispatch pipeline with sensible defaults and handler discovery from the specified assembly.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="handlerAssembly">The assembly to scan for message handlers.</param>
	/// <returns>The configured <see cref="IServiceCollection"/>.</returns>
	/// <remarks>
	/// <para>
	/// This is a convenience method that registers Dispatch with a standard middleware stack:
	/// validation, logging, timeout, retry, and exception mapping.
	/// </para>
	/// <para>
	/// Equivalent to:
	/// <code>
	/// services.AddDispatch(dispatch => dispatch
	///     .AddHandlersFromAssembly(handlerAssembly)
	///     .WithDefaults());
	/// </code>
	/// </para>
	/// <para>
	/// For full control over middleware composition, use <see cref="AddDispatch(IServiceCollection, Action{IDispatchBuilder}?)"/> instead.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Scans the supplied assembly for handlers, which requires types that trimming may remove. Use the source-generated handler registration for an ahead-of-time compatible composition.")]
	public static IServiceCollection AddDispatchWithDefaults(
		this IServiceCollection services,
		Assembly handlerAssembly)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(handlerAssembly);

		_ = services.AddDispatch(dispatch => dispatch
			.AddHandlersFromAssembly(handlerAssembly)
			.WithDefaults());

		return services;
	}

	/// <summary>
	/// Registers a dispatch middleware component if it has not already been registered.
	/// </summary>
	/// <typeparam name="TMiddleware"> Middleware type. </typeparam>
	/// <param name="services"> The service collection. </param>
	/// <returns> The configured <see cref="IServiceCollection" />. </returns>
	public static IServiceCollection AddDispatchMiddleware<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TMiddleware>(this IServiceCollection services)
		where TMiddleware : class, IDispatchMiddleware
	{
		services.TryAddSingleton<TMiddleware>();

		// Also register as IDispatchMiddleware: the composed pipeline unions in every registered
		// IDispatchMiddleware when it is first resolved, which is how this middleware reaches it.
		_ = services.AddSingleton<IDispatchMiddleware>(static sp => sp.GetRequiredService<TMiddleware>());

		return services;
	}

	/// <summary>
	/// Uses reflection to locate all message handler implementations in the provided assemblies. Scanning large sets of assemblies may slow
	/// start up, so callers should pass only those that actually contain handlers when invoking AddExcalibur.Dispatch.
	/// </summary>
	[RequiresUnreferencedCode("Uses reflection to scan assemblies for handler implementations")]
	private static void RegisterMessageHandlers(IServiceCollection services, Assembly[] assemblies)
	{
		// Build a list of concrete types implementing the handler interfaces
		var handlerTypes = assemblies
			.SelectMany(static a => a.GetLoadableTypes())
			.Where(static t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false })
			.Select(static t => (
				Type: t,
				Interfaces: t.GetInterfaces()
					.Where(static i =>
						i.IsGenericType &&
						(
							i.GetGenericTypeDefinition() == typeof(IActionHandler<,>) ||
							i.GetGenericTypeDefinition() == typeof(IActionHandler<>) ||
							i.GetGenericTypeDefinition() == typeof(IEventHandler<>) ||
							i.GetGenericTypeDefinition() == typeof(IDocumentHandler<>)
						))
					.ToArray()))
			.Where(static x => x.Interfaces.Length > 0)
			.ToList();

		RegisterAmbiguousSingleHandlerScanWarnings(services, handlerTypes);

		// Register each handler against the DI container
		foreach (var handler in handlerTypes)
		{
			// Register the handler type itself so the activator can resolve it. MARKED as ours, so a
			// consumer who later names a lifetime for this handler displaces this registration rather than
			// silently yielding to it -- both calls use TryAdd, so without the mark whichever ran first won,
			// and the documented order is this one.
			services.TryAdd(new ScannedHandlerServiceDescriptor(handler.Type));

			// Register the handler for each interface it implements. Which of the two branches applies
			// is decided by the same predicate HandlerRegistry.Register uses to choose fan-out over
			// replacement, so the container and the registry cannot disagree about whether a message
			// type has one handler or many.
			foreach (var iface in handler.Interfaces)
			{
				var descriptor = ServiceDescriptor.Transient(iface, handler.Type);

				if (typeof(IDispatchEvent).IsAssignableFrom(iface.GetGenericArguments()[0]))
				{
					// Events fan out to every handler. A plain TryAdd here would match on the service
					// type alone and silently discard every event handler after the first one found.
					services.TryAddEnumerable(descriptor);
				}
				else
				{
					// One handler wins for everything else, and it must be the consumer's: TryAdd
					// yields to a registration made before this call, and a registration made after it
					// already wins, because the registry takes the last descriptor for a non-event
					// message type.
					services.TryAdd(descriptor);
				}
			}
		}
	}

	/// <summary>
	/// Detects when a single assembly scan discovers more than one handler for a message type that takes
	/// exactly one -- <see cref="IActionHandler{TMessage}" />, <see cref="IActionHandler{TMessage,TResponse}" />
	/// or <see cref="IDocumentHandler{TMessage}" /> -- and arranges for it to be reported once at start-up
	/// via <see cref="AmbiguousHandlerScanFinding" />/<see cref="AmbiguousHandlerScanStartupWarning" />.
	/// Which of the colliding handlers <c>TryAdd</c> keeps depends on <see cref="Assembly.GetTypes" />
	/// enumeration order, which is neither documented nor stable, so silently picking one is never a safe
	/// default -- the ambiguity is the defect, not the choice of winner. Two handlers for one EVENT type is
	/// legitimate fan-out and is excluded: only interfaces whose message type does not implement
	/// <see cref="IDispatchEvent" /> are considered. This is scanned-versus-scanned only; a consumer
	/// registration made before the scan still wins via the existing <c>TryAdd</c> yield-to-caller
	/// behavior and never reaches here.
	/// </summary>
	private static void RegisterAmbiguousSingleHandlerScanWarnings(
		IServiceCollection services, List<(Type Type, Type[] Interfaces)> handlerTypes)
	{
		Dictionary<Type, List<Type>>? handlersByInterface = null;

		foreach (var handler in handlerTypes)
		{
			foreach (var iface in handler.Interfaces)
			{
				if (typeof(IDispatchEvent).IsAssignableFrom(iface.GetGenericArguments()[0]))
				{
					continue;
				}

				handlersByInterface ??= [];
				if (!handlersByInterface.TryGetValue(iface, out var handlersForInterface))
				{
					handlersForInterface = [];
					handlersByInterface[iface] = handlersForInterface;
				}

				handlersForInterface.Add(handler.Type);
			}
		}

		if (handlersByInterface is null)
		{
			return;
		}

		var foundAmbiguity = false;
		foreach (var (iface, handlersForInterface) in handlersByInterface)
		{
			if (handlersForInterface.Count < 2)
			{
				continue;
			}

			foundAmbiguity = true;
			services.AddSingleton(new AmbiguousHandlerScanFinding(
				iface.GetGenericArguments()[0], iface.Name, handlersForInterface));
		}

		if (foundAmbiguity)
		{
			services.TryAddEnumerable(
				ServiceDescriptor.Singleton<IHostedService, AmbiguousHandlerScanStartupWarning>());
		}
	}


	internal sealed class DispatchBuilderSentinel;
}
