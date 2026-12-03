// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Validation;

using Microsoft.Extensions.Logging;

using MR = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Final step in the dispatch pipeline responsible for sending messages to the appropriate message bus.
/// Retry behavior is provided via <see cref="IRetryPolicy"/>.
/// </summary>
/// <param name="busProvider">Resolves the bus by name.</param>
/// <param name="logger">Used for logging failures.</param>
/// <param name="retryPolicy">Retry policy for transient failures, or <c>null</c> to disable retries.</param>
/// <param name="busOptionsMap">Configuration for individual message buses.</param>
public sealed partial class FinalDispatchHandler(
	IMessageBusProvider busProvider,
	ILogger<FinalDispatchHandler> logger,
	IRetryPolicy? retryPolicy,
	IDictionary<string, MessageBusOptions> busOptionsMap)
{
	private const string ValidationResultPropertyKey = "__ValidationResult";
	private const string AuthorizationResultPropertyKey = "__AuthorizationResult";
	private const string LocalBusName = "local";
	private const int MaxCacheEntries = 1024;
	private static readonly ConcurrentDictionary<Type, Type?> ActionResultTypeCache = new();
	private readonly ILogger<FinalDispatchHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
	private readonly IMessageBus? _cachedLocalBus = ResolveLocalBus(busProvider);
	private readonly bool _localRetriesEnabled = ResolveLocalRetriesEnabled(busOptionsMap, retryPolicy);

	// PERF: Pre-resolved bus + policy cache for single-target dispatch.
	// Avoids ConcurrentDictionary lookup + policy computation on every dispatch.
	private readonly ConcurrentDictionary<string, (IMessageBus Bus, bool UseNoOpPolicy)> _resolvedBusCache =
		new(StringComparer.OrdinalIgnoreCase);

	// Discover only metadata during construction; remote bus factories may perform network I/O.
	private readonly (bool UseNoOpPolicy, string Name)? _singleTransport =
		DescribeSingleTransport(busProvider, busOptionsMap, retryPolicy);
	private IMessageBus? _singleTransportBus;

	/// <summary>
	/// Publishes the provided message to the message bus determined by routing.
	/// </summary>
	/// <param name="message">Message to dispatch.</param>
	/// <param name="context">Processing context for the message.</param>
	/// <param name="cancellationToken">Token to cancel the dispatch.</param>
	/// <returns>The result of the bus operation.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the message type is not supported.</exception>
	/// <exception cref="Exception">Forwarded if the underlying bus throws.</exception>
	[UnconditionalSuppressMessage(
		"Trimming",
		"IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
		Justification =
			"Result construction is guarded at runtime: CreateTypedResult branches on RuntimeFeature.IsDynamicCodeSupported "
			+ "and, when dynamic code is unavailable, builds the result from the source-generated factory registry.")]
	[UnconditionalSuppressMessage(
		"AotAnalysis",
		"IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
		Justification =
			"Ahead-of-time compilation IS supported on this path: CreateTypedResult branches on "
			+ "RuntimeFeature.IsDynamicCodeSupported and builds the result from the source-generated factory "
			+ "registry, failing fast when the result type has no generated factory. Only the dynamic-code "
			+ "branch reflects, and it is unreachable without runtime code generation.")]
	[SuppressMessage(
		"Design",
		"CA1506:AvoidExcessiveClassCoupling",
		Justification = "Final dispatch composes the end-to-end pipeline across messaging abstractions and transports.")]
	public ValueTask<IMessageResult> HandleAsync(
		IDispatchMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);

		var routingDecision = RoutingDecisionAccessor.GetRoutingDecisionFast(context);
		if (RetryOwnershipScope.Owns(message, context) &&
			(message is IDispatchAction || routingDecision?.Endpoints is not { Count: > 1 }) &&
			message is IDispatchAction or IDispatchEvent or IDispatchDocument)
		{
			return HandleOwnedSingleTargetAsync(message, context, routingDecision, cancellationToken);
		}
		if (message is IDispatchAction actionMessage && routingDecision?.Endpoints is not { Count: > 0 })
		{
			return HandleLocalActionFastPathAsync(actionMessage, context, routingDecision, cancellationToken);
		}

		if (message is IDispatchEvent eventMessage && routingDecision?.Endpoints is not { Count: > 0 })
		{
			return HandleLocalEventFastPathAsync(eventMessage, context, routingDecision, cancellationToken);
		}

		if (message is IDispatchDocument documentMessage && routingDecision?.Endpoints is not { Count: > 0 })
		{
			return HandleLocalDocumentFastPathAsync(documentMessage, context, routingDecision, cancellationToken);
		}

		if (routingDecision?.Endpoints is { Count: 1 } singleEndpoints)
		{
			return HandleSingleTargetAsync(message, context, singleEndpoints[0], routingDecision, cancellationToken);
		}

		return HandleMultiTargetAsync(message, context, routingDecision, cancellationToken);
	}

	private static IMessageResult CreateSuccessResult(IMessageContext context, RoutingDecision? routingDecision)
	{
		// PERF: Fast path for MessageContext -- skip dictionary lookups entirely when no
		// validation, authorization, or cache hit was set (the common case for remote dispatch).
		if (context is MessageContext messageContext)
		{
			var hasCacheHit = StagedCacheHit.IsCacheHit(messageContext);
			var hasValidation = messageContext.TryGetItemFast(ValidationResultPropertyKey, out _);
			var hasAuthorization = messageContext.TryGetItemFast(AuthorizationResultPropertyKey, out _);

			if (!hasValidation && !hasAuthorization)
			{
				return hasCacheHit ? SimpleMessageResult.SuccessFromCacheResult : SimpleMessageResult.SuccessResult;
			}

			return MR.Success(
				routingDecision,
				hasValidation ? context.ValidationResult() : null,
				hasAuthorization ? context.AuthorizationResult() : null,
				ToDisposition(hasCacheHit));
		}

		var cacheHit = IsCacheHit(context);
		var validationResult = context.ValidationResult();
		var authorizationResult = context.AuthorizationResult();

		if (validationResult is null && authorizationResult is null)
		{
			return cacheHit ? SimpleMessageResult.SuccessFromCacheResult : SimpleMessageResult.SuccessResult;
		}

		return MR.Success(
			routingDecision,
			validationResult,
			authorizationResult,
			ToDisposition(cacheHit));
	}

	[RequiresUnreferencedCode("Action dispatch uses reflection for typed result construction.")]
	[RequiresDynamicCode("Action dispatch uses reflection for typed result construction.")]
	private async ValueTask<IMessageResult> HandleOwnedSingleTargetAsync(
		IDispatchMessage message,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		IMessageBus? bus;
		if (routingDecision?.Endpoints is { Count: > 0 } endpoints)
		{
			var name = endpoints[0];
			if (TryResolveSingleTransport(name, out bus, out _))
			{
				// A matching but currently absent bus reaches the existing null guard below.
			}
			else if (_resolvedBusCache.TryGetValue(name, out var cached))
			{
				bus = cached.Bus;
			}
			else
			{
				if (!busProvider.TryGet(name, out bus))
				{
					bus = null;
				}
			}
			if (bus is null)
			{
				return MR.Failed(new MessageProblemDetails
				{
					Type = ProblemDetailsTypes.Routing,
					Title = "Routing failed",
					Status = 404,
					Detail = $"No message bus registered for '{name}'",
					Instance = Guid.NewGuid().ToString(),
				}, context.ValidationResult() as IValidationResult, context.AuthorizationResult() as IAuthorizationResult);
			}
		}
		else if (!TryGetLocalBus(out bus) || bus is null)
		{
			return CreateNoLocalBusResult(routingDecision, context);
		}

		// The enclosing middleware owns this failure's budget and classifier. Publish once and
		// preserve the original exception; a generic 500 would erase permanent/cancellation semantics.
		if (message is IDispatchAction action)
		{
			var actionType = action.GetType();
			if (!IsServedFromCache(context) && bus is LocalMessageBus local && !local.HasHandlerFor(actionType))
			{
				throw LocalMessageBus.CreateMissingHandlerException(actionType, GetActionResultType(actionType));
			}

			var reply = await SendActionAsync(bus, action, context, cancellationToken).ConfigureAwait(false);
			return reply.Failure ?? CreateActionDispatchResult(context, routingDecision, GetActionResultType(actionType), reply.Response);
		}
		if (message is IDispatchEvent dispatchEvent)
		{
			return SuccessOrFailure(await bus.PublishAsync(dispatchEvent, context, cancellationToken).ConfigureAwait(false), context, routingDecision);
		}
		if (message is IDispatchDocument document)
		{
			return SuccessOrFailure(await bus.PublishAsync(document, context, cancellationToken).ConfigureAwait(false), context, routingDecision);
		}
		return CreateSuccessResult(context, routingDecision);
	}

	private static List<IRouteResult> GetTargetRoutes(RoutingDecision? routingDecision)
	{
		if (routingDecision?.Endpoints is { Count: > 0 } endpoints)
		{
			var routes = new List<IRouteResult>(endpoints.Count);
			for (var i = 0; i < endpoints.Count; i++)
			{
				routes.Add(new RouteResult(endpoints[i]));
			}

			return routes;
		}

		return [new RouteResult("local")];
	}

	private static IMessageBus? ResolveLocalBus(IMessageBusProvider provider)
	{
		_ = provider.TryGet(LocalBusName, out var localBus);
		return localBus;
	}

	private static bool ResolveLocalRetriesEnabled(
		IDictionary<string, MessageBusOptions> optionsMap,
		IRetryPolicy? configuredRetryPolicy)
	{
		if (configuredRetryPolicy is null)
		{
			return false;
		}

		return optionsMap.TryGetValue(LocalBusName, out var localOptions) && localOptions?.EnableRetries == true;
	}

	/// <summary>
	/// Captures a single transport's name and policy without invoking its factory.
	/// Returns null when zero or multiple non-local buses exist (fall back to string-keyed cache).
	/// </summary>
	private static (bool UseNoOpPolicy, string Name)? DescribeSingleTransport(
		IMessageBusProvider provider,
		IDictionary<string, MessageBusOptions> optionsMap,
		IRetryPolicy? configuredRetryPolicy)
	{
		string? singleName = null;
		foreach (var name in provider.GetAllMessageBusNames())
		{
			if (string.Equals(name, LocalBusName, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (singleName is not null)
			{
				// More than one non-local bus -- use the string-keyed cache
				return null;
			}

			singleName = name;
		}

		if (singleName is null)
		{
			return null;
		}

		_ = optionsMap.TryGetValue(singleName, out var opts);
		var useNoOp = !(opts?.EnableRetries == true && configuredRetryPolicy is not null);
		return (useNoOp, singleName);
	}

	private bool TryResolveSingleTransport(string name, out IMessageBus? bus, out bool useNoOpPolicy)
	{
		bus = null;
		useNoOpPolicy = false;
		if (_singleTransport is not { } single ||
			!string.Equals(name, single.Name, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		useNoOpPolicy = single.UseNoOpPolicy;
		bus = Volatile.Read(ref _singleTransportBus);
		if (bus is null && busProvider.TryGet(single.Name, out var resolved) && resolved is not null)
		{
			bus = Interlocked.CompareExchange(ref _singleTransportBus, resolved, null) ?? resolved;
		}

		// Cache only successful resolution. Absence and custom-provider faults can be retried.
		return true;
	}

	[RequiresUnreferencedCode("This method uses reflection to create typed MessageResult instances and set properties dynamically")]
	[RequiresDynamicCode("This method uses reflection to construct generic methods at runtime.")]
	private static IMessageResult CreateTypedResult(IDispatchAction action, IMessageContext context, object? response)
	{
		var actionResultType = GetActionResultType(action.GetType());
		return CreateTypedResult(response, context, actionResultType);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Action dispatch result uses reflection for typed result construction.")]
	[RequiresDynamicCode("Action dispatch result uses reflection for typed result construction.")]
	private static IMessageResult CreateActionDispatchResult(
		IMessageContext context,
		RoutingDecision? routingDecision,
		Type? actionResultType,
		object? response)
	{
		if (actionResultType is null && response is null)
		{
			return CreateSuccessResult(context, routingDecision);
		}

		return CreateTypedResult(response, context, actionResultType);
	}

	[RequiresUnreferencedCode("This method uses reflection to create typed MessageResult instances and set properties dynamically")]
	[RequiresDynamicCode("This method uses reflection to construct generic methods at runtime.")]
	private static IMessageResult CreateTypedResult(
		object? result,
		IMessageContext context,
		Type? actionResultType)
		=> CreateTypedResult(result, context, actionResultType, RuntimeFeature.IsDynamicCodeSupported);

	/// <summary>
	/// Builds the typed dispatch result. <paramref name="dynamicCodeSupported"/> is a parameter rather
	/// than a direct <see cref="RuntimeFeature.IsDynamicCodeSupported"/> read so the AOT path can be
	/// exercised on a JIT test host.
	/// </summary>
	[RequiresUnreferencedCode("This method uses reflection to create typed MessageResult instances and set properties dynamically")]
	[RequiresDynamicCode("This method uses reflection to construct generic methods at runtime.")]
	internal static IMessageResult CreateTypedResult(
		object? result,
		IMessageContext context,
		Type? actionResultType,
		bool dynamicCodeSupported)
	{
		var resultType = result?.GetType();

		if (resultType is null)
		{
			resultType = actionResultType;

			// Fast path for non-response actions: avoid reflective generic result factory.
			if (resultType is null)
			{
				return CreateSuccessResult(context, RoutingDecisionAccessor.GetRoutingDecisionFast(context));
			}
		}

		// Factories wrap the handler's value; they never construct the response payload.
		// A successful null reference response therefore needs no payload constructor.
		// Read cache hit flag from context
		var disposition = ToDisposition(IsCacheHit(context));
		var routing = RoutingDecisionAccessor.GetRoutingDecisionFast(context);
		var validation = GetValidationResultFast(context);
		var authorization = GetAuthorizationResultFast(context);

		var lean = routing is null && validation is null && authorization is null;

		// AOT path: source-generated factory registry only. Checked before the lean path, because the
		// lean path compiles an expression tree and so is unreachable without runtime code generation.
		if (!dynamicCodeSupported)
		{
			return CreateAotResult(resultType, result, routing, validation, authorization, disposition, lean);
		}

		if (lean)
		{
			var leanFactory = ResultFactoryCache.GetOrCreateLeanFactory(resultType);
			return leanFactory(result, disposition);
		}

		// Use cached factory delegate instead of per-dispatch reflection
		var factory = ResultFactoryCache.GetOrCreateFactory(resultType);
		return factory(
			result,
			routing,
			validation,
			authorization,
			disposition);
	}

	/// <summary>
	/// Builds a dispatch result in an AOT environment using only source-generated factory
	/// registrations, and fails fast when the result type has none.
	/// </summary>
	private static IMessageResult CreateAotResult(
		Type resultType,
		object? result,
		RoutingDecision? routing,
		object? validation,
		object? authorization,
		MessageDisposition disposition,
		bool lean)
	{
		if (lean)
		{
			var leanFactory = ResultFactoryRegistry.GetLeanFactory(resultType);
			if (leanFactory is null)
			{
				ThrowForAotWithoutRegisteredResultFactory(resultType);
			}

			return leanFactory(result, disposition);
		}

		var factory = ResultFactoryRegistry.GetFactory(resultType);
		if (factory is null)
		{
			ThrowForAotWithoutRegisteredResultFactory(resultType);
		}

		return factory(result, routing, validation, authorization as IAuthorizationResult, disposition);
	}

	/// <summary>
	/// Throws <see cref="InvalidOperationException"/> when a dispatch result must be constructed in an
	/// AOT environment but no factory is registered for the result type.
	/// </summary>
	/// <remarks>
	/// Falling back to the reflective factory here would succeed or fail depending on whether the
	/// runtime happened to retain a usable instantiation for the type, so it fails fast instead.
	/// </remarks>
	[DoesNotReturn]
	private static void ThrowForAotWithoutRegisteredResultFactory(Type resultType)
	{
		throw new InvalidOperationException(
			$"FinalDispatchHandler cannot construct a dispatch result for result type '{resultType.FullName ?? resultType.Name}' " +
			"in an AOT environment because no factory is registered for it, and building one requires runtime " +
			"code generation (MakeGenericType, Expression.Compile). " +
			"Reference the Excalibur.Dispatch.SourceGenerators package as an Analyzer to generate factories for the " +
			"result types your project declares, or register the type explicitly during startup with " +
			$"ResultFactoryRegistry.RegisterFactory<{resultType.Name}>().");
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool HasStagedResult(IMessageContext context) => StagedCacheHit.GetResult(context) is not null;

	/// <summary>
	/// The outcome of sending an action to a bus: its response, or the failed result the bus returned.
	/// </summary>
	private readonly record struct BusReply(object? Response, IMessageResult? Failure)
	{
		internal static BusReply From(IMessageResult result) =>
			result.Succeeded ? new BusReply(result.UntypedReturnValue, null) : new BusReply(null, result);
	}

	/// <summary>
	/// Sends an action and returns its response. A staged cache hit is served without sending; the in-process bus
	/// hands its handler's response back directly, and any other bus reports it on the result it returns.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ValueTask<BusReply> SendActionAsync(
		IMessageBus bus,
		IDispatchAction action,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		if (IsServedFromCache(context))
		{
			return new ValueTask<BusReply>(new BusReply(StagedCacheHit.GetResult(context), null));
		}

		if (bus is LocalMessageBus local)
		{
			var send = local.SendAsync(action, context, cancellationToken);
			return send.IsCompletedSuccessfully
				? new ValueTask<BusReply>(new BusReply(send.Result, null))
				: AwaitLocalAsync(send);
		}

		var publish = bus.PublishAsync(action, context, cancellationToken);
		return publish.IsCompletedSuccessfully
			? new ValueTask<BusReply>(BusReply.From(publish.Result))
			: AwaitPublishAsync(publish);

		static async ValueTask<BusReply> AwaitLocalAsync(ValueTask<object?> pending) =>
			new(await pending.ConfigureAwait(false), null);

		static async ValueTask<BusReply> AwaitPublishAsync(ValueTask<IMessageResult> pending) =>
			BusReply.From(await pending.ConfigureAwait(false));
	}

	/// <summary> The dispatch result of a delivered event or document: the bus's failure, or a success. </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static IMessageResult SuccessOrFailure(IMessageResult busResult, IMessageContext context, RoutingDecision? routingDecision) =>
		busResult.Succeeded ? CreateSuccessResult(context, routingDecision) : busResult;

	/// <summary> Converts a failed publish into a fault, for fan-out paths that account for faults per route. </summary>
	private static async Task PublishOrThrowAsync(ValueTask<IMessageResult> publish)
	{
		var result = await publish.ConfigureAwait(false);
		if (!result.Succeeded)
		{
			var reason = !string.IsNullOrWhiteSpace(result.ErrorMessage) ? result.ErrorMessage
				: !string.IsNullOrWhiteSpace(result.ProblemDetails?.Detail) ? result.ProblemDetails.Detail
				: "The message bus reported a failed publish.";
			throw new InvalidOperationException(reason);
		}
	}

	// A result left on a reused context is not a cache hit; only the explicit marker skips the handler.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsServedFromCache(IMessageContext context) => IsCacheHit(context) && HasStagedResult(context);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static MessageDisposition ToDisposition(bool cacheHit) =>
		cacheHit ? MessageDisposition.ServedFromCache : MessageDisposition.Handled;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsCacheHit(IMessageContext context) => StagedCacheHit.IsCacheHit(context);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static object? GetValidationResultFast(IMessageContext context)
	{
		if (context is MessageContext messageContext)
		{
			return messageContext.TryGetItemFast(ValidationResultPropertyKey, out var fastValue)
				? fastValue
				: null;
		}

		return context.ValidationResult();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static object? GetAuthorizationResultFast(IMessageContext context)
	{
		if (context is MessageContext messageContext)
		{
			return messageContext.TryGetItemFast(AuthorizationResultPropertyKey, out var fastValue)
				? fastValue
				: null;
		}

		return context.AuthorizationResult();
	}

	[RequiresUnreferencedCode("This method uses reflection to inspect generic interface types")]
	private static Type? GetActionResultType(Type actionType)
	{
		if (ActionResultTypeCache.TryGetValue(actionType, out var cached))
		{
			return cached;
		}

		var resultType = ResolveActionResultType(actionType);

		// Bounded cache: skip caching when full to prevent unbounded memory growth
		if (ActionResultTypeCache.Count < MaxCacheEntries)
		{
			ActionResultTypeCache.TryAdd(actionType, resultType);
		}

		return resultType;
	}

	[RequiresUnreferencedCode("Uses reflection to inspect generic interface types for action result type resolution.")]
	private static Type? ResolveActionResultType(Type actionType)
	{
		var interfaces = actionType.GetInterfaces();
		for (var i = 0; i < interfaces.Length; i++)
		{
			var contract = interfaces[i];
			if (!contract.IsGenericType || contract.GetGenericTypeDefinition() != typeof(IDispatchAction<>))
			{
				continue;
			}

			var genericArguments = contract.GetGenericArguments();
			return genericArguments.Length > 0 ? genericArguments[0] : null;
		}

		return null;
	}

	// Source-generated logging methods
	[LoggerMessage(DeliveryEventId.FinalDispatchNoBusFound, LogLevel.Error,
		"No message bus found for name '{BusName}'")]
	private static partial void LogNoMessageBusFound(ILogger logger, string? busName);

	[LoggerMessage(DeliveryEventId.FinalDispatchFailed, LogLevel.Error,
		"Unhandled exception during final dispatch of {MessageType}")]
	private static partial void LogUnhandledExceptionDuringDispatch(
		ILogger logger,
		string messageType,
		Exception ex);

	/// <summary>
	/// Handles multi-target routing dispatch (cold path). Extracted from HandleAsync to keep
	/// the hot path non-async and avoid state machine allocation.
	/// </summary>
	[SuppressMessage(
		"Design",
		"CA1506:AvoidExcessiveClassCoupling",
		Justification = "Multi-target dispatch composes the end-to-end pipeline across messaging abstractions and transports.")]
	[RequiresUnreferencedCode("Multi-target dispatch uses reflection for action result type resolution.")]
	[RequiresDynamicCode("Multi-target dispatch uses reflection for typed result construction.")]
	private async ValueTask<IMessageResult> HandleMultiTargetAsync(
		IDispatchMessage message,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		var routes = GetTargetRoutes(routingDecision);
		if (message is IDispatchAction && routes.Count > 1)
		{
			routes = [routes[0]];
		}

		var targets = new List<(IRouteResult Route, IMessageBus Bus)>(routes.Count);
		foreach (var route in routes)
		{
			var name = route.MessageBusName;
			if (!busProvider.TryGet(name, out var resolvedBus) || resolvedBus is null)
			{
				route.DeliveryStatus = RouteDeliveryStatus.Failed;
				route.Failure = new RouteFailure($"No message bus registered for '{name}'");

				LogNoMessageBusFound(_logger, name);
				var problemDetails = new MessageProblemDetails
				{
					Type = ProblemDetailsTypes.Routing,
					Title = "Routing failed",
					Status = 404,
					Detail = $"No message bus registered for '{name}'",
					Instance = Guid.NewGuid().ToString(),
				};
				return MR.Failed(
					problemDetails,
					context.ValidationResult() as IValidationResult,
					context.AuthorizationResult() as IAuthorizationResult);
			}

			targets.Add((route, resolvedBus));
		}

		// Handle all events (IDispatchEvent and IIntegrationEvent which inherits from it)
		if (message is IDispatchEvent dispatchEvent)
		{
			return await PublishToBusesAsync(
					dispatchEvent,
					static (bus, evt, ctx, token) => PublishOrThrowAsync(bus.PublishAsync(evt, ctx, token)))
				.ConfigureAwait(false);
		}

		if (message is IDispatchDocument doc)
		{
			return await PublishToBusesAsync(
					doc,
					static (bus, document, ctx, token) => PublishOrThrowAsync(bus.PublishAsync(document, ctx, token)))
				.ConfigureAwait(false);
		}

		if (message is IDispatchAction action)
		{
			var primary = targets[0];
			_ = busOptionsMap.TryGetValue(primary.Route.MessageBusName, out var primaryOptions);
			var retriesEnabled = primaryOptions?.EnableRetries == true && retryPolicy != null;

			try
			{
				if (!retriesEnabled)
				{
					return await ExecutePrimaryActionAsync(cancellationToken).ConfigureAwait(false);
				}

				return await retryPolicy!.ExecuteAsync(ExecutePrimaryActionAsync, cancellationToken).ConfigureAwait(false);

				async Task<IMessageResult> ExecutePrimaryActionAsync(CancellationToken ct)
				{
					var reply = await SendActionAsync(primary.Bus, action, context, ct).ConfigureAwait(false);
					if (reply.Failure is { } failure)
					{
						primary.Route.DeliveryStatus = RouteDeliveryStatus.Failed;
						return failure;
					}

					primary.Route.DeliveryStatus = RouteDeliveryStatus.Succeeded;
					primary.Route.Failure = null;
					return CreateTypedResult(action, context, reply.Response);
				}
			}
			catch (Exception ex) when (primary.Bus is not LocalMessageBus)
			{
				LogUnhandledExceptionDuringDispatch(_logger, message.GetType().Name, ex);
				primary.Route.DeliveryStatus = RouteDeliveryStatus.Failed;
				primary.Route.Failure = RouteFailure.FromException(ex);

				var problemDetails = new MessageProblemDetails
				{
					Type = ProblemDetailsTypes.HandlerError,
					Title = "Final dispatch failed",
					Status = 500,
					Detail = ex.Message,
					Instance = Guid.NewGuid().ToString(),
				};
				return MR.Failed(
					problemDetails,
					context.ValidationResult() as IValidationResult,
					context.AuthorizationResult() as IAuthorizationResult);
			}
		}

		var unsupported = new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.Routing,
			Title = "Unsupported message type",
			Status = 400,
			Detail = $"Message type '{message.GetType().Name}' is not supported.",
			Instance = Guid.NewGuid().ToString(),
		};
		return MR.Failed(
			unsupported,
			context.ValidationResult() as IValidationResult,
			context.AuthorizationResult() as IAuthorizationResult);

		async Task<IMessageResult> PublishToBusesAsync<TMessage>(
			TMessage payload,
			Func<IMessageBus, TMessage, IMessageContext, CancellationToken, Task> publish)
		{
			var failures = new List<string>();
			var owner = RetryOwnershipScope.GetOwner(message, context);
			var retryAttempt = owner?.CaptureAttempt();
			var retryableFailure = false;
			var allFailuresKnownNonRetryable = true;
			var hasPoisonFailure = false;
			var hasUncertainFailure = false;
			var hasUnknownFailure = false;
			List<Exception>? typedFaults = null;

			foreach (var target in targets)
			{
				if (owner is not null)
				{
					var outcome = await owner.PublishDestinationAsync(retryAttempt!, target.Route.MessageBusName,
						() => publish(target.Bus, payload, context, cancellationToken), cancellationToken).ConfigureAwait(false);
					if (outcome.Fault is { SourceException: var fault })
					{
						target.Route.DeliveryStatus = RouteDeliveryStatus.Failed;
						target.Route.Failure = RouteFailure.FromException(fault);
						failures.Add($"{target.Route.MessageBusName}: {fault.Message}");
						retryableFailure |= outcome.Retryable;
						allFailuresKnownNonRetryable &= outcome.FailureKind is MessageFailureKind.Permanent or MessageFailureKind.Poison;
						hasPoisonFailure |= outcome.FailureKind == MessageFailureKind.Poison;
						hasUncertainFailure |= outcome.FailureKind == MessageFailureKind.Uncertain;
						hasUnknownFailure |= outcome.FailureKind == MessageFailureKind.Unknown;
						(typedFaults ??= []).Add(fault);
						LogUnhandledExceptionDuringDispatch(_logger, message.GetType().Name, fault);
					}
					else
					{
						target.Route.DeliveryStatus = RouteDeliveryStatus.Succeeded;
						target.Route.Failure = null;
					}
					continue;
				}
				_ = busOptionsMap.TryGetValue(target.Route.MessageBusName, out var options);
				var policy = options?.EnableRetries == true && retryPolicy != null
					? retryPolicy
					: NoOpRetryPolicy.Instance;

				try
				{
					await policy.ExecuteAsync(
						ct => publish(target.Bus, payload, context, ct),
						cancellationToken).ConfigureAwait(false);
					target.Route.DeliveryStatus = RouteDeliveryStatus.Succeeded;
					target.Route.Failure = null;
				}
				// Unconditional, including the in-process bus. A publish to N buses is a fan-out, not a call: its
				// outcome is per-route, which is what DeliveryStatus and Failure above record. Letting one route's
				// fault escape the loop would leave every later route unpublished, and which routes those are
				// depends on the order the endpoints happen to be listed in.
				catch (Exception ex)
				{
					target.Route.DeliveryStatus = RouteDeliveryStatus.Failed;
					target.Route.Failure = RouteFailure.FromException(ex);
					failures.Add($"{target.Route.MessageBusName}: {ex.Message}");
					LogUnhandledExceptionDuringDispatch(_logger, message.GetType().Name, ex);
				}
			}

			if (failures.Count > 0)
			{
				var problemDetails = new MessageProblemDetails
				{
					Type = ProblemDetailsTypes.Transport,
					Title = "Final dispatch failed",
					Status = 500,
					Detail = $"Failed to publish to {failures.Count} bus(es): {string.Join("; ", failures)}",
					Instance = Guid.NewGuid().ToString(),
				};
				var failed = MR.Failed(
					problemDetails,
					context.ValidationResult() as IValidationResult,
					context.AuthorizationResult() as IAuthorizationResult);
				if (retryAttempt is not null)
				{
					RetryOwnershipScope.ReportFanout(retryAttempt, failed, retryableFailure,
						hasUnknownFailure ? MessageFailureKind.Unknown
							: hasUncertainFailure ? MessageFailureKind.Uncertain
							: allFailuresKnownNonRetryable ? hasPoisonFailure ? MessageFailureKind.Poison : MessageFailureKind.Permanent : null,
						hasUnknownFailure || hasUncertainFailure || allFailuresKnownNonRetryable
							? typedFaults!.Count == 1 ? typedFaults[0] : new AggregateException(typedFaults)
							: null);
				}
				return failed;
			}

			return MR.Success(
				routingDecision,
				context.ValidationResult(),
				context.AuthorizationResult());
		}
	}

	// PERF-7: Non-async wrapper avoids state machine allocation when handler completes synchronously.
	[RequiresUnreferencedCode("Action fast-path dispatch uses reflection for result type resolution.")]
	[RequiresDynamicCode("Action fast-path dispatch uses reflection for typed result construction.")]
	private ValueTask<IMessageResult> HandleLocalActionFastPathAsync(
		IDispatchAction action,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		if (!TryGetLocalBus(out var localBus) || localBus is null)
		{
			return new ValueTask<IMessageResult>(CreateNoLocalBusResult(routingDecision, context));
		}

		var actionType = action.GetType();

		// An unregistered handler is a configuration fault, not a dispatch outcome. Raise it here, outside the try below, so it reaches
		// the caller instead of being reported as a message-level failure the caller cannot distinguish from a handler that threw.
		// Only when this dispatch would actually reach the bus: a cache hit is served from the context and needs no handler at all.
		if (!IsServedFromCache(context) && localBus is LocalMessageBus localActionBus && !localActionBus.HasHandlerFor(actionType))
		{
			throw LocalMessageBus.CreateMissingHandlerException(actionType, GetActionResultType(actionType));
		}

		var actionResultType = GetActionResultType(actionType);

		// The bus registered under the local name is not always the in-process one: a consumer can claim that
		// name first, and registration is first-wins. When they have, this is a transport dispatch wearing a
		// local name, and its fault is a delivery outcome rather than a handler's.
		try
		{
			if (!_localRetriesEnabled)
			{
				var send = SendActionAsync(localBus, action, context, cancellationToken);
				if (!send.IsCompletedSuccessfully)
				{
					return HandleLocalActionFastPathSlowAsync(
						send,
						localBus,
						context,
						routingDecision,
						actionResultType);
				}

				var reply = send.Result;
				return new ValueTask<IMessageResult>(reply.Failure ?? CreateActionDispatchResult(
					context,
					routingDecision,
					actionResultType,
					reply.Response));
			}

			return HandleLocalActionFastPathWithRetryAsync(
				localBus,
				action,
				context,
				routingDecision,
				actionResultType,
				cancellationToken);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return new ValueTask<IMessageResult>(CreateSingleTargetErrorResult(ex, context, routingDecision));
		}
	}

	[RequiresUnreferencedCode("Action fast-path dispatch uses reflection for typed result construction.")]
	[RequiresDynamicCode("Action fast-path dispatch uses reflection for typed result construction.")]
	private async ValueTask<IMessageResult> HandleLocalActionFastPathSlowAsync(
		ValueTask<BusReply> send,
		IMessageBus localBus,
		IMessageContext context,
		RoutingDecision? routingDecision,
		Type? actionResultType)
	{
		try
		{
			var reply = await send.ConfigureAwait(false);
			return reply.Failure ?? CreateActionDispatchResult(
				context,
				routingDecision,
				actionResultType,
				reply.Response);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	[RequiresUnreferencedCode("Action fast-path dispatch uses reflection for typed result construction.")]
	[RequiresDynamicCode("Action fast-path dispatch uses reflection for typed result construction.")]
	private async ValueTask<IMessageResult> HandleLocalActionFastPathWithRetryAsync(
		IMessageBus localBus,
		IDispatchAction action,
		IMessageContext context,
		RoutingDecision? routingDecision,
		Type? actionResultType,
		CancellationToken cancellationToken)
	{
		try
		{
			return await retryPolicy!.ExecuteAsync(ExecuteLocalAsync, cancellationToken).ConfigureAwait(false);

			async Task<IMessageResult> ExecuteLocalAsync(CancellationToken ct)
			{
				var reply = await SendActionAsync(localBus, action, context, ct).ConfigureAwait(false);
				return reply.Failure ?? CreateActionDispatchResult(
					context,
					routingDecision,
					actionResultType,
					reply.Response);
			}
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	// PERF-7: Non-async wrapper avoids state machine allocation when handler completes synchronously.
	private ValueTask<IMessageResult> HandleLocalEventFastPathAsync(
		IDispatchEvent dispatchEvent,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		if (!TryGetLocalBus(out var localBus) || localBus is null)
		{
			return new ValueTask<IMessageResult>(CreateNoLocalBusResult(routingDecision, context));
		}

		// Same reason as the action path above: the local name does not guarantee the in-process bus.
		try
		{
			if (!_localRetriesEnabled)
			{
				var publishTask = localBus.PublishAsync(dispatchEvent, context, cancellationToken);
				if (!publishTask.IsCompletedSuccessfully)
				{
					return HandleLocalEventFastPathSlowAsync(publishTask, localBus, context, routingDecision);
				}

				return new ValueTask<IMessageResult>(SuccessOrFailure(publishTask.Result, context, routingDecision));
			}

			return HandleLocalEventFastPathWithRetryAsync(localBus, dispatchEvent, context, routingDecision, cancellationToken);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return new ValueTask<IMessageResult>(CreateSingleTargetErrorResult(ex, context, routingDecision));
		}
	}

	private async ValueTask<IMessageResult> HandleLocalEventFastPathSlowAsync(
		ValueTask<IMessageResult> publishTask,
		IMessageBus localBus,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		try
		{
			return SuccessOrFailure(await publishTask.ConfigureAwait(false), context, routingDecision);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleLocalEventFastPathWithRetryAsync(
		IMessageBus localBus,
		IDispatchEvent dispatchEvent,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		try
		{
			return await retryPolicy!.ExecuteAsync(ExecuteLocalAsync, cancellationToken).ConfigureAwait(false);

			async Task<IMessageResult> ExecuteLocalAsync(CancellationToken ct)
			{
				return SuccessOrFailure(await localBus.PublishAsync(dispatchEvent, context, ct).ConfigureAwait(false), context, routingDecision);
			}
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	// PERF-7: Non-async wrapper avoids state machine allocation when handler completes synchronously.
	[UnconditionalSuppressMessage(
		"Trimming", "IL2026:RequiresUnreferencedCode",
		Justification = "Only CreateMissingHandlerException is called here, which formats a message and resolves no member.")]
	[UnconditionalSuppressMessage(
		"AOT", "IL3050:RequiresDynamicCode",
		Justification = "Only CreateMissingHandlerException is called here, which formats a message and constructs no type.")]
	private ValueTask<IMessageResult> HandleLocalDocumentFastPathAsync(
		IDispatchDocument document,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		if (!TryGetLocalBus(out var localBus) || localBus is null)
		{
			return new ValueTask<IMessageResult>(CreateNoLocalBusResult(routingDecision, context));
		}

		var documentType = document.GetType();

		// Same fault, same treatment as the action path above: raised outside the try, so it is not reported as a handler failure.
		if (localBus is LocalMessageBus localDocumentBus && !localDocumentBus.HasHandlerFor(documentType))
		{
			throw LocalMessageBus.CreateMissingHandlerException(documentType);
		}

		// Same reason as the action path above: the local name does not guarantee the in-process bus.
		try
		{
			if (!_localRetriesEnabled)
			{
				var publishTask = localBus.PublishAsync(document, context, cancellationToken);
				if (!publishTask.IsCompletedSuccessfully)
				{
					return HandleLocalDocumentFastPathSlowAsync(publishTask, localBus, context, routingDecision);
				}

				return new ValueTask<IMessageResult>(SuccessOrFailure(publishTask.Result, context, routingDecision));
			}

			return HandleLocalDocumentFastPathWithRetryAsync(localBus, document, context, routingDecision, cancellationToken);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return new ValueTask<IMessageResult>(CreateSingleTargetErrorResult(ex, context, routingDecision));
		}
	}

	private async ValueTask<IMessageResult> HandleLocalDocumentFastPathSlowAsync(
		ValueTask<IMessageResult> publishTask,
		IMessageBus localBus,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		try
		{
			return SuccessOrFailure(await publishTask.ConfigureAwait(false), context, routingDecision);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleLocalDocumentFastPathWithRetryAsync(
		IMessageBus localBus,
		IDispatchDocument document,
		IMessageContext context,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		try
		{
			return await retryPolicy!.ExecuteAsync(ExecuteLocalAsync, cancellationToken).ConfigureAwait(false);

			async Task<IMessageResult> ExecuteLocalAsync(CancellationToken ct)
			{
				return SuccessOrFailure(await localBus.PublishAsync(document, context, ct).ConfigureAwait(false), context, routingDecision);
			}
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	// PERF: Non-async wrapper avoids state machine allocation when the bus completes synchronously.
	// The async slow path is split into HandleSingleTargetSlowAsync.
	[RequiresUnreferencedCode("Single-target dispatch uses reflection for result type resolution.")]
	[RequiresDynamicCode("Single-target dispatch uses reflection for typed result construction.")]
	private ValueTask<IMessageResult> HandleSingleTargetAsync(
		IDispatchMessage message,
		IMessageContext context,
		string busName,
		RoutingDecision? routingDecision,
		CancellationToken cancellationToken)
	{
		// Reuse the successful single-transport resolution without a dictionary/provider lookup.
		(IMessageBus Bus, bool UseNoOpPolicy) cached;
		if (TryResolveSingleTransport(busName, out var singleBus, out var singleUseNoOpPolicy))
		{
			cached = (singleBus!, singleUseNoOpPolicy);
		}
		else
		{
			// Use GetOrAdd to avoid TOCTOU race between TryGetValue and TryAdd under concurrent dispatch.
			// The factory may execute more than once for the same key (ConcurrentDictionary guarantee),
			// but bus resolution is idempotent so this is safe.
			cached = _resolvedBusCache.GetOrAdd(busName, key =>
			{
				if (!busProvider.TryGet(key, out var freshBus) || freshBus is null)
				{
					return default;
				}

				_ = busOptionsMap.TryGetValue(key, out var opts);
				var isNoOp = !(opts?.EnableRetries == true && retryPolicy != null);
				return (freshBus, isNoOp);
			});

		}

		if (cached.Bus is null)
		{
			// Remove the default entry so future calls retry resolution
			_resolvedBusCache.TryRemove(busName, out _);

			LogNoMessageBusFound(_logger, busName);
			var problemDetails = new MessageProblemDetails
			{
				Type = ProblemDetailsTypes.Routing,
				Title = "Routing failed",
				Status = 404,
				Detail = $"No message bus registered for '{busName}'",
				Instance = Guid.NewGuid().ToString(),
			};

			return new ValueTask<IMessageResult>(MR.Failed(
				problemDetails,
				context.ValidationResult() as IValidationResult,
				context.AuthorizationResult() as IAuthorizationResult));
		}

		var resolvedBus = cached.Bus;
		var useNoOpPolicy = cached.UseNoOpPolicy;

		try
		{
			if (message is IDispatchAction action)
			{
				var actionResultType = GetActionResultType(action.GetType());

				if (useNoOpPolicy)
				{
					var send = SendActionAsync(resolvedBus, action, context, cancellationToken);
					if (!send.IsCompletedSuccessfully)
					{
						return HandleSingleTargetActionSlowAsync(
							send, resolvedBus, context, routingDecision, actionResultType);
					}

					var reply = send.Result;
					return new ValueTask<IMessageResult>(reply.Failure ?? CreateActionDispatchResult(
						context,
						routingDecision,
						actionResultType,
						reply.Response));
				}

				return HandleSingleTargetActionWithRetryAsync(
					resolvedBus, action, context, routingDecision, actionResultType, retryPolicy!, cancellationToken);
			}

			if (message is IDispatchEvent dispatchEvent)
			{
				if (useNoOpPolicy)
				{
					var publishTask = resolvedBus.PublishAsync(dispatchEvent, context, cancellationToken);
					if (!publishTask.IsCompletedSuccessfully)
					{
						return HandleSingleTargetEventSlowAsync(publishTask, resolvedBus, context, routingDecision);
					}

					return new ValueTask<IMessageResult>(SuccessOrFailure(publishTask.Result, context, routingDecision));
				}

				return HandleSingleTargetEventWithRetryAsync(
					resolvedBus, dispatchEvent, context, routingDecision, retryPolicy!, cancellationToken);
			}

			if (message is IDispatchDocument document)
			{
				if (useNoOpPolicy)
				{
					var publishTask = resolvedBus.PublishAsync(document, context, cancellationToken);
					if (!publishTask.IsCompletedSuccessfully)
					{
						return HandleSingleTargetDocumentSlowAsync(publishTask, resolvedBus, context, routingDecision);
					}

					return new ValueTask<IMessageResult>(SuccessOrFailure(publishTask.Result, context, routingDecision));
				}

				return HandleSingleTargetDocumentWithRetryAsync(
					resolvedBus, document, context, routingDecision, retryPolicy!, cancellationToken);
			}
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			LogUnhandledExceptionDuringDispatch(_logger, message.GetType().Name, ex);

			var problemDetails = new MessageProblemDetails
			{
				Type = ProblemDetailsTypes.HandlerError,
				Title = "Final dispatch failed",
				Status = 500,
				Detail = ex.Message,
				Instance = Guid.NewGuid().ToString(),
			};

			return new ValueTask<IMessageResult>(MR.Failed(
				problemDetails,
				context.ValidationResult() as IValidationResult,
				context.AuthorizationResult() as IAuthorizationResult));
		}

		var unsupported = new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.Routing,
			Title = "Unsupported message type",
			Status = 400,
			Detail = $"Message type '{message.GetType().Name}' is not supported.",
			Instance = Guid.NewGuid().ToString(),
		};

		return new ValueTask<IMessageResult>(MR.Failed(
			unsupported,
			context.ValidationResult() as IValidationResult,
			context.AuthorizationResult() as IAuthorizationResult));
	}

	// PERF: Async slow-path helpers for HandleSingleTargetAsync, split to avoid state machine on sync completion.
	[RequiresUnreferencedCode("Action dispatch result uses reflection for typed result construction.")]
	[RequiresDynamicCode("Action dispatch result uses reflection for typed result construction.")]
	private async ValueTask<IMessageResult> HandleSingleTargetActionSlowAsync(
		ValueTask<BusReply> send,
		IMessageBus resolvedBus,
		IMessageContext context,
		RoutingDecision? routingDecision,
		Type? actionResultType)
	{
		try
		{
			var reply = await send.ConfigureAwait(false);
			return reply.Failure ?? CreateActionDispatchResult(context, routingDecision, actionResultType, reply.Response);
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	[RequiresUnreferencedCode("Action dispatch result uses reflection for typed result construction.")]
	[RequiresDynamicCode("Action dispatch result uses reflection for typed result construction.")]
	private async ValueTask<IMessageResult> HandleSingleTargetActionWithRetryAsync(
		IMessageBus resolvedBus,
		IDispatchAction action,
		IMessageContext context,
		RoutingDecision? routingDecision,
		Type? actionResultType,
		IRetryPolicy policy,
		CancellationToken cancellationToken)
	{
		try
		{
			return await policy.ExecuteAsync(ExecuteActionAsync, cancellationToken).ConfigureAwait(false);

			async Task<IMessageResult> ExecuteActionAsync(CancellationToken ct)
			{
				var reply = await SendActionAsync(resolvedBus, action, context, ct).ConfigureAwait(false);
				return reply.Failure ?? CreateActionDispatchResult(context, routingDecision, actionResultType, reply.Response);
			}
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleSingleTargetEventSlowAsync(
		ValueTask<IMessageResult> publishTask,
		IMessageBus resolvedBus,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		try
		{
			return SuccessOrFailure(await publishTask.ConfigureAwait(false), context, routingDecision);
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleSingleTargetEventWithRetryAsync(
		IMessageBus resolvedBus,
		IDispatchEvent dispatchEvent,
		IMessageContext context,
		RoutingDecision? routingDecision,
		IRetryPolicy policy,
		CancellationToken cancellationToken)
	{
		try
		{
			IMessageResult? published = null;
			await policy.ExecuteAsync(
				async ct => { published = await resolvedBus.PublishAsync(dispatchEvent, context, ct).ConfigureAwait(false); },
				cancellationToken).ConfigureAwait(false);
			return SuccessOrFailure(published!, context, routingDecision);
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleSingleTargetDocumentSlowAsync(
		ValueTask<IMessageResult> publishTask,
		IMessageBus resolvedBus,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		try
		{
			return SuccessOrFailure(await publishTask.ConfigureAwait(false), context, routingDecision);
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleSingleTargetDocumentWithRetryAsync(
		IMessageBus resolvedBus,
		IDispatchDocument document,
		IMessageContext context,
		RoutingDecision? routingDecision,
		IRetryPolicy policy,
		CancellationToken cancellationToken)
	{
		try
		{
			IMessageResult? published = null;
			await policy.ExecuteAsync(
				async ct => { published = await resolvedBus.PublishAsync(document, context, ct).ConfigureAwait(false); },
				cancellationToken).ConfigureAwait(false);
			return SuccessOrFailure(published!, context, routingDecision);
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private IMessageResult CreateSingleTargetErrorResult(
		Exception ex,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		_ = routingDecision; // No longer carried on IMessageResult
		LogUnhandledExceptionDuringDispatch(_logger, ex.GetType().Name, ex);

		var problemDetails = new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.HandlerError,
			Title = "Final dispatch failed",
			Status = 500,
			Detail = ex.Message,
			Instance = Guid.NewGuid().ToString(),
		};

		return MR.Failed(
			problemDetails,
			context.ValidationResult() as IValidationResult,
			context.AuthorizationResult() as IAuthorizationResult);
	}

	#region PERF-7 Error Result Helpers

	// PERF-7: Shared error result factories eliminate duplicate MessageProblemDetails construction
	// across the three fast-path methods. Error paths are cold, so the indirection has no impact.

	private static IMessageResult CreateNoLocalBusResult(RoutingDecision? routingDecision, IMessageContext context)
	{
		_ = routingDecision; // No longer carried on IMessageResult
		var problemDetails = new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.Routing,
			Title = "Routing failed",
			Status = 404,
			Detail = $"No message bus registered for '{LocalBusName}'",
			Instance = Guid.NewGuid().ToString(),
		};

		return MR.Failed(
			problemDetails,
			context.ValidationResult() as IValidationResult,
			context.AuthorizationResult() as IAuthorizationResult);
	}

	#endregion PERF-7 Error Result Helpers

	private bool TryGetLocalBus(out IMessageBus? bus)
	{
		bus = _cachedLocalBus;
		return bus is not null || busProvider.TryGet(LocalBusName, out bus);
	}

	#region Result Factory Cache (PERF-6, PERF-13/PERF-14)

	/// <summary>
	/// Gets a value indicating whether the result factory cache has been frozen.
	/// </summary>
	public static bool IsResultFactoryCacheFrozen => ResultFactoryCache.IsCacheFrozen;

	/// <summary>
	/// Freezes the result factory cache for optimal read performance (PERF-13/PERF-14).
	/// </summary>
	/// <remarks>
	/// Call this method after all result types have been encountered (e.g., after warmup).
	/// Once frozen, the cache uses <see cref="FrozenDictionary{TKey, TValue}"/> for O(1) lookups
	/// with zero synchronization overhead.
	/// </remarks>
	public static void FreezeResultFactoryCache() => ResultFactoryCache.Freeze();

	/// <summary>
	/// Clears the result factory cache. Primarily intended for testing scenarios.
	/// </summary>
	internal static void ClearResultFactoryCache() => ResultFactoryCache.Clear();

	/// <summary>
	/// Cached factory for creating typed MessageResult.Success instances.
	/// Eliminates per-dispatch reflection overhead.
	/// </summary>
	/// <remarks>
	/// PERF-13/PERF-14: Uses three-phase lazy freeze pattern for optimal lookup performance:
	/// <list type="number">
	/// <item>Warmup phase: ConcurrentDictionary for thread-safe population during startup</item>
	/// <item>Freeze transition: ToFrozenDictionary() when cache stabilizes</item>
	/// <item>Frozen phase: FrozenDictionary for zero-sync O(1) lookups</item>
	/// </list>
	/// Call <see cref="FreezeResultFactoryCache"/> after handler registration is complete (automatically after
	/// application startup when dispatch cache optimization is enabled, or manually via <c>IDispatchCacheManager.FreezeAll()</c>).
	/// </remarks>
	private static class ResultFactoryCache
	{
		/// <summary>
		/// The base generic method for MessageResult.Success&lt;T&gt; with 5 parameters, cached once.
		/// </summary>
		private static readonly MethodInfo? GenericSuccessMethod5Params;

		/// <summary>
		/// The base generic method for MessageResult.Success&lt;T&gt; with 1 parameter, cached once.
		/// </summary>
		private static readonly MethodInfo? GenericSuccessMethod1Param;

		/// <summary>
		/// Warmup cache for thread-safe population during startup (PERF-13/PERF-14).
		/// Null after freeze is called.
		/// </summary>
		private static ConcurrentDictionary<Type, SuccessFactory>? _warmupCache = new();

		private static ConcurrentDictionary<Type, LeanSuccessFactory>? _leanWarmupCache = new();

		/// <summary>
		/// Frozen cache for optimal read performance after warmup (PERF-13/PERF-14).
		/// Null until freeze is called.
		/// </summary>
		private static FrozenDictionary<Type, SuccessFactory>? _frozenCache;

		private static FrozenDictionary<Type, LeanSuccessFactory>? _leanFrozenCache;

		/// <summary>
		/// Flag indicating if the cache has been frozen.
		/// </summary>
		private static volatile bool _isFrozen;

		static ResultFactoryCache()
		{
			var methods = typeof(MR).GetMethods(BindingFlags.Public | BindingFlags.Static);

			GenericSuccessMethod5Params = FindGenericSuccessMethod(methods, parameterCount: 5);
			GenericSuccessMethod1Param = FindGenericSuccessMethod(methods, parameterCount: 1);
		}

		/// <summary>
		/// Factory delegate signature using object? to avoid interface type argument issues.
		/// Parameters: result, routing, validation, authorization, disposition
		/// </summary>
		internal delegate IMessageResult SuccessFactory(object? result, object? routing, object? validation, object? authorization,
			MessageDisposition disposition);

		internal delegate IMessageResult LeanSuccessFactory(object? result, MessageDisposition disposition);

		/// <summary>
		/// Gets a value indicating whether the cache has been frozen.
		/// </summary>
		internal static bool IsCacheFrozen => _isFrozen;

		/// <summary>
		/// Gets or creates a factory delegate for the specified result type.
		/// </summary>
		[RequiresUnreferencedCode("Uses reflection to create typed method delegates")]
		[RequiresDynamicCode("Creates generic methods at runtime")]
		internal static SuccessFactory GetOrCreateFactory(Type resultType)
		{
			// PERF-13/PERF-14: Three-phase lazy freeze pattern
			if (_isFrozen)
			{
				// Phase 3 (frozen): Fast path with zero synchronization overhead
				if (_frozenCache!.TryGetValue(resultType, out var frozenFactory))
				{
					return frozenFactory;
				}

				// Cache miss after freeze - build but don't cache (rare case)
				return CreateFactory(resultType);
			}

			// Phase 1 (warmup): Thread-safe population using ConcurrentDictionary
			return _warmupCache!.GetOrAdd(resultType, CreateFactory);
		}

		[RequiresUnreferencedCode("Uses reflection to create typed method delegates")]
		[RequiresDynamicCode("Creates generic methods at runtime")]
		internal static LeanSuccessFactory GetOrCreateLeanFactory(Type resultType)
		{
			if (_isFrozen)
			{
				if (_leanFrozenCache != null && _leanFrozenCache.TryGetValue(resultType, out var frozenFactory))
				{
					return frozenFactory;
				}

				return CreateLeanFactory(resultType);
			}

			return _leanWarmupCache!.GetOrAdd(resultType, CreateLeanFactory);
		}

		/// <summary>
		/// Freezes the factory cache for optimal read performance (PERF-13/PERF-14).
		/// </summary>
		internal static void Freeze()
		{
			if (_isFrozen)
			{
				return;
			}

			var warmup = _warmupCache;
			if (warmup is null)
			{
				return;
			}

			// Phase 2 (freeze transition): Convert to FrozenDictionary
			_frozenCache = warmup.ToFrozenDictionary();
			_leanFrozenCache = _leanWarmupCache!.ToFrozenDictionary();
			_isFrozen = true;
			_warmupCache = null; // Allow GC to collect warmup dictionary
			_leanWarmupCache = null;
		}

		/// <summary>
		/// Clears the internal factory cache. Primarily intended for testing scenarios.
		/// </summary>
		internal static void Clear()
		{
			_isFrozen = false;
			_frozenCache = null;
			_leanFrozenCache = null;
			_warmupCache = new();
			_leanWarmupCache = new();
		}

		private static MethodInfo? FindGenericSuccessMethod(MethodInfo[] methods, int parameterCount)
		{
			for (var i = 0; i < methods.Length; i++)
			{
				var method = methods[i];
				if (!method.IsGenericMethodDefinition ||
					!string.Equals(method.Name, nameof(MR.Success), StringComparison.Ordinal) ||
					method.GetGenericArguments().Length != 1 ||
					method.GetParameters().Length != parameterCount)
				{
					continue;
				}

				return method;
			}

			return null;
		}

		[RequiresUnreferencedCode("Uses reflection to create typed method delegates")]
		[RequiresDynamicCode("Creates generic methods at runtime")]
		private static SuccessFactory CreateFactory(Type resultType)
		{
			if (GenericSuccessMethod5Params != null)
			{
				var typedMethod = GenericSuccessMethod5Params.MakeGenericMethod(resultType);
				var resultParam = Expression.Parameter(typeof(object), "result");
				var routingParam = Expression.Parameter(typeof(object), "routing");
				var validationParam = Expression.Parameter(typeof(object), "validation");
				var authorizationParam = Expression.Parameter(typeof(object), "authorization");
				var dispositionParam = Expression.Parameter(typeof(MessageDisposition), "disposition");

				var call = Expression.Call(
					typedMethod,
					BuildResultValueExpression(resultParam),
					Expression.Convert(routingParam, typeof(RoutingDecision)),
					validationParam,
					authorizationParam,
					dispositionParam);

				var castResult = Expression.Convert(call, typeof(IMessageResult));
				return Expression.Lambda<SuccessFactory>(
					castResult,
					resultParam,
					routingParam,
					validationParam,
					authorizationParam,
					dispositionParam).Compile();
			}

			if (GenericSuccessMethod1Param != null)
			{
				var typedMethod = GenericSuccessMethod1Param.MakeGenericMethod(resultType);
				var resultParam = Expression.Parameter(typeof(object), "result");
				var routingParam = Expression.Parameter(typeof(object), "routing");
				var validationParam = Expression.Parameter(typeof(object), "validation");
				var authorizationParam = Expression.Parameter(typeof(object), "authorization");
				var dispositionParam = Expression.Parameter(typeof(MessageDisposition), "disposition");

				var call = Expression.Call(
					typedMethod,
					BuildResultValueExpression(resultParam));
				var castResult = Expression.Convert(call, typeof(IMessageResult));

				return Expression.Lambda<SuccessFactory>(
					castResult,
					resultParam,
					routingParam,
					validationParam,
					authorizationParam,
					dispositionParam).Compile();
			}

			// Ultimate fallback - shouldn't happen
			return (result, _, _, _, _) => MR.Success(result);

			Expression BuildResultValueExpression(ParameterExpression resultParam)
			{
				// Preserve legacy reflection behavior: null -> default(T) for non-nullable value types.
				if (resultType.IsValueType && Nullable.GetUnderlyingType(resultType) is null)
				{
					return Expression.Condition(
						Expression.Equal(resultParam, Expression.Constant(null, typeof(object))),
						Expression.Default(resultType),
						Expression.Convert(resultParam, resultType));
				}

				return Expression.Convert(resultParam, resultType);
			}
		}

		[RequiresUnreferencedCode("Uses reflection to create typed constructors")]
		[RequiresDynamicCode("Creates generic methods at runtime")]
		private static LeanSuccessFactory CreateLeanFactory(Type resultType)
		{
			var simpleResultType = typeof(SimpleSuccessMessageResultOfT<>).MakeGenericType(resultType);
			var ctor = simpleResultType.GetConstructor([resultType, typeof(MessageDisposition)]);
			if (ctor is null)
			{
				return (result, _) => MR.Success(result);
			}

			var resultParam = Expression.Parameter(typeof(object), "result");
			var dispositionParam = Expression.Parameter(typeof(MessageDisposition), "disposition");
			var newExpr = Expression.New(ctor, BuildResultValueExpression(resultParam), dispositionParam);
			var castExpr = Expression.Convert(newExpr, typeof(IMessageResult));
			return Expression.Lambda<LeanSuccessFactory>(castExpr, resultParam, dispositionParam).Compile();

			Expression BuildResultValueExpression(ParameterExpression resultParam)
			{
				if (resultType.IsValueType && Nullable.GetUnderlyingType(resultType) is null)
				{
					return Expression.Condition(
						Expression.Equal(resultParam, Expression.Constant(null, typeof(object))),
						Expression.Default(resultType),
						Expression.Convert(resultParam, resultType));
				}

				return Expression.Convert(resultParam, resultType);
			}
		}
	}

	#endregion Result Factory Cache (PERF-6, PERF-13/PERF-14)
}
