// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Exceptions;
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
				throw CreateMissingActionHandlerException(action);
			}

			var reply = await SendActionAsync(bus, action, context, cancellationToken).ConfigureAwait(false);
			return reply.Failure ?? CreateActionDispatchResult(context, reply.Response, reply.Registration, reply.Contract);
		}
		if (message is IDispatchEvent dispatchEvent)
		{
			return SuccessOrFailure(await bus.PublishAsync(dispatchEvent, context, cancellationToken).ConfigureAwait(false), context, routingDecision);
		}
		if (message is IDispatchDocument document)
		{
			return DocumentResult(bus, await bus.PublishAsync(document, context, cancellationToken).ConfigureAwait(false), context, routingDecision);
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

	private static IMessageResult CreateActionDispatchResult(
		IMessageContext context, object? response, InvocationRecord? registration, InvocationResultContract? contract) =>
		CreateCapturedResult(response, context, registration?.Results ?? contract
			?? throw new InvalidOperationException("The bus response has no captured result contract."));

	private static InvocationResultContract ResolveResultContract(Type? responseType) =>
		responseType is null ? InvocationResultContract.NoResponse
			: ResultFactoryRegistry.GetContract(responseType) ?? throw new InvalidOperationException(
				$"No compiled result contract is registered for '{responseType.FullName}'. Register " +
				$"ResultFactoryRegistry.RegisterFactory<{responseType.Name}>() or use generated handler registration.");

	// Entry point for tests and result-only consumers. There is ONE path: the compiled contract. This took a
	// dynamicCodeSupported flag while a reflection branch existed, and kept accepting it after that branch
	// was removed -- a parameter callers set and nothing read, which made a theory varying it run the same
	// case twice while appearing to cover two runtime modes.
	internal static IMessageResult CreateTypedResult(object? result, IMessageContext context, Type? actionResultType) =>
		CreateCapturedResult(result, context, ResolveResultContract(actionResultType));

	internal static IMessageResult CreateCapturedResult(object? result, IMessageContext context, InvocationResultContract contract)
	{
		var disposition = ToDisposition(IsCacheHit(context));
		var routing = RoutingDecisionAccessor.GetRoutingDecisionFast(context);
		var validation = GetValidationResultFast(context);
		var authorization = GetAuthorizationResultFast(context);
		return routing is null && validation is null && authorization is null
			? contract.CreateLeanResult(result, disposition)
			: contract.CreateResult(result, routing, validation, authorization as IAuthorizationResult, disposition);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool HasStagedResult(IMessageContext context) => StagedCacheHit.GetResult(context) is not null;

	/// <summary>
	/// The outcome of sending an action to a bus: its response, or the failed result the bus returned.
	/// </summary>
	private readonly record struct BusReply(object? Response, IMessageResult? Failure, InvocationRecord? Registration = null, InvocationResultContract? Contract = null)
	{
		internal static BusReply From(IMessageResult result, InvocationResultContract contract) =>
			result.Succeeded ? new BusReply(result.UntypedReturnValue, null, Contract: contract) : new BusReply(null, result, Contract: contract);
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
			InvocationRecord? registration = null;
			if (bus is LocalMessageBus cachedLocal)
			{
				_ = cachedLocal.TryCaptureActionRegistration(action.GetType(), out registration);
			}
			var cachedContract = registration?.Results ?? ResolveResultContract(GetActionResultType(action.GetType()));
			return new ValueTask<BusReply>(new BusReply(StagedCacheHit.GetResult(context), null, registration, cachedContract));
		}

		if (bus is LocalMessageBus local)
		{
			var execution = local.SendExecution(action, context, cancellationToken);
			return execution.Pending.IsCompletedSuccessfully
				? new ValueTask<BusReply>(new BusReply(execution.Pending.Result, null, execution.Registration))
				: AwaitLocalAsync(execution);
		}

		var contract = ResolveResultContract(GetActionResultType(action.GetType()));
		var publish = bus.PublishAsync(action, context, cancellationToken);
		return publish.IsCompletedSuccessfully
			? new ValueTask<BusReply>(BusReply.From(publish.Result, contract))
			: AwaitPublishAsync(publish, contract);

		static async ValueTask<BusReply> AwaitLocalAsync(InvocationExecution execution) =>
			new(await execution.Pending.ConfigureAwait(false), null, execution.Registration);

		static async ValueTask<BusReply> AwaitPublishAsync(ValueTask<IMessageResult> pending, InvocationResultContract contract) =>
			BusReply.From(await pending.ConfigureAwait(false), contract);
	}

	/// <summary> The dispatch result of a delivered event or document: the bus's failure, or a success. </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static IMessageResult SuccessOrFailure(IMessageResult busResult, IMessageContext context, RoutingDecision? routingDecision) =>
		busResult.Succeeded ? CreateSuccessResult(context, routingDecision) : busResult;

	private static IMessageResult DocumentResult(IMessageBus bus, IMessageResult result,
		IMessageContext context, RoutingDecision? routingDecision) =>
		bus is LocalMessageBus ? result : SuccessOrFailure(result, context, routingDecision);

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

	// The parameter's interface annotation preserves declared response metadata even when the caller
	// obtained the action by narrowing an erased message.
	private static HandlerNotRegisteredException CreateMissingActionHandlerException(IDispatchAction action)
	{
		var actionType = action.GetType();
		return LocalMessageBus.CreateMissingHandlerException(actionType, GetActionResultType(actionType));
	}

	private static Type? GetActionResultType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type actionType)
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

	private static Type? ResolveActionResultType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type actionType)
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
					return CreateActionDispatchResult(context, reply.Response, reply.Registration, reply.Contract);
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
			throw CreateMissingActionHandlerException(action);
		}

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
						routingDecision);
				}

				var reply = send.Result;
				return new ValueTask<IMessageResult>(reply.Failure ?? CreateActionDispatchResult(
					context,
					reply.Response, reply.Registration, reply.Contract));
			}

			return HandleLocalActionFastPathWithRetryAsync(
				localBus,
				action,
				context,
				routingDecision,
				cancellationToken);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return new ValueTask<IMessageResult>(CreateSingleTargetErrorResult(ex, context, routingDecision));
		}
	}

	private async ValueTask<IMessageResult> HandleLocalActionFastPathSlowAsync(
		ValueTask<BusReply> send,
		IMessageBus localBus,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		try
		{
			var reply = await send.ConfigureAwait(false);
			return reply.Failure ?? CreateActionDispatchResult(
				context,
				reply.Response, reply.Registration, reply.Contract);
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleLocalActionFastPathWithRetryAsync(
		IMessageBus localBus,
		IDispatchAction action,
		IMessageContext context,
		RoutingDecision? routingDecision,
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
					reply.Response, reply.Registration, reply.Contract);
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

				return new ValueTask<IMessageResult>(DocumentResult(localBus, publishTask.Result, context, routingDecision));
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
			return DocumentResult(localBus, await publishTask.ConfigureAwait(false), context, routingDecision);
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
				return DocumentResult(localBus, await localBus.PublishAsync(document, context, ct).ConfigureAwait(false), context, routingDecision);
			}
		}
		catch (Exception ex) when (localBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	// PERF: Non-async wrapper avoids state machine allocation when the bus completes synchronously.
	// The async slow path is split into HandleSingleTargetSlowAsync.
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
				if (useNoOpPolicy)
				{
					var send = SendActionAsync(resolvedBus, action, context, cancellationToken);
					if (!send.IsCompletedSuccessfully)
					{
						return HandleSingleTargetActionSlowAsync(
							send, resolvedBus, context, routingDecision);
					}

					var reply = send.Result;
					return new ValueTask<IMessageResult>(reply.Failure ?? CreateActionDispatchResult(
						context,
						reply.Response, reply.Registration, reply.Contract));
				}

				return HandleSingleTargetActionWithRetryAsync(
					resolvedBus, action, context, routingDecision, retryPolicy!, cancellationToken);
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

					return new ValueTask<IMessageResult>(DocumentResult(resolvedBus, publishTask.Result, context, routingDecision));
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
	private async ValueTask<IMessageResult> HandleSingleTargetActionSlowAsync(
		ValueTask<BusReply> send,
		IMessageBus resolvedBus,
		IMessageContext context,
		RoutingDecision? routingDecision)
	{
		try
		{
			var reply = await send.ConfigureAwait(false);
			return reply.Failure ?? CreateActionDispatchResult(context, reply.Response, reply.Registration, reply.Contract);
		}
		catch (Exception ex) when (resolvedBus is not LocalMessageBus)
		{
			return CreateSingleTargetErrorResult(ex, context, routingDecision);
		}
	}

	private async ValueTask<IMessageResult> HandleSingleTargetActionWithRetryAsync(
		IMessageBus resolvedBus,
		IDispatchAction action,
		IMessageContext context,
		RoutingDecision? routingDecision,
		IRetryPolicy policy,
		CancellationToken cancellationToken)
	{
		try
		{
			return await policy.ExecuteAsync(ExecuteActionAsync, cancellationToken).ConfigureAwait(false);

			async Task<IMessageResult> ExecuteActionAsync(CancellationToken ct)
			{
				var reply = await SendActionAsync(resolvedBus, action, context, ct).ConfigureAwait(false);
				return reply.Failure ?? CreateActionDispatchResult(context, reply.Response, reply.Registration, reply.Contract);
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
			return DocumentResult(resolvedBus, await publishTask.ConfigureAwait(false), context, routingDecision);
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
			return DocumentResult(resolvedBus, published!, context, routingDecision);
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

	/// <summary>Checks the already-resolved destination without consulting a bus factory or retry policy.</summary>
	internal bool CanAdmitAgainst(LocalMessageBus localBus) =>
		ReferenceEquals(_cachedLocalBus, localBus) && !_localRetriesEnabled;

	private bool TryGetLocalBus(out IMessageBus? bus)
	{
		bus = _cachedLocalBus;
		return bus is not null || busProvider.TryGet(LocalBusName, out bus);
	}

	/// <summary>Gets whether the compiled result registry has been frozen.</summary>
	public static bool IsResultFactoryCacheFrozen => ResultFactoryRegistry.IsCacheFrozen;

	/// <summary>Freezes the compiled result registry while allowing later registered contracts.</summary>
	public static void FreezeResultFactoryCache() => ResultFactoryRegistry.FreezeCache();

	/// <summary>Resets result registry freeze state for tests.</summary>
	internal static void ClearResultFactoryCache() => ResultFactoryRegistry.ClearCache();
}
