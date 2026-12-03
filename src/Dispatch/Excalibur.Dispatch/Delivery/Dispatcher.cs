// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using MR = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Dispatcher tuned for low per-message overhead. Uses cached type metadata, direct field
/// access, and minimizes heap allocations in hot paths.
/// </summary>
/// <remarks>
/// <para>
/// The dispatcher resolves transport context <em>before</em> middleware invocation to ensure
/// transport-specific pipeline profiles can be selected correctly. This ordering is critical:
/// </para>
/// <list type="number">
/// <item><description>Resolve transport binding from context (via <see cref="ITransportContextProvider"/>)</description></item>
/// <item><description>Make binding available for pipeline profile resolution</description></item>
/// <item><description>Execute middleware chain with resolved context</description></item>
/// </list>
/// </remarks>
internal sealed class Dispatcher(
	IDispatchMiddlewareInvoker middlewareInvoker,
	FinalDispatchHandler finalHandler,
	ITransportContextProvider? transportContextProvider = null,
	IServiceProvider? serviceProvider = null,
	LocalMessageBus? localMessageBus = null,
	IDictionary<string, MessageBusOptions>? busOptionsMap = null,
	IDispatchRouter? dispatchRouter = null,
	IOptions<DispatchOptions>? dispatchOptions = null) : IDispatcher, IStreamingDispatcher, IProgressDispatcher
{
	/// <inheritdoc />
	public IServiceProvider? ServiceProvider => serviceProvider;

	/// <summary>
	/// Context property key for storing the resolved transport binding.
	/// </summary>
	/// <remarks>
	/// Middleware and pipeline profile resolvers can access this property to
	/// obtain the transport binding that received the message.
	/// </remarks>
	internal const string TransportBindingContextKey = "Excalibur.Dispatch.TransportBinding";

	internal const string ReturnCancelledResultContextKey = "Dispatch:ReturnCancelledResult";
	internal const string LocalBusName = "local";

	private static readonly ValueTask<IMessageResult> CancelledResultTask =
		new(MR.Cancelled());

	private static readonly ValueTask<IMessageResult> DirectLocalSuccessResultTask =
		new(SimpleMessageResult.SuccessResult);

	private static readonly ValueTask<IMessageResult> DirectLocalSuccessCacheHitResultTask =
		new(SimpleMessageResult.SuccessFromCacheResult);

	/// <summary>
	/// Combined per-type dispatch info cache used across dispatch paths to avoid repeated type checks
	/// and per-dispatch applicability lookups.
	/// </summary>
	private readonly ConcurrentDictionary<Type, MessageDispatchInfo> _messageDispatchInfoCache = new();
	private readonly DispatchMiddlewareInvoker? _concreteMiddlewareInvoker =
		(middlewareInvoker ?? throw new ArgumentNullException(nameof(middlewareInvoker))) as DispatchMiddlewareInvoker;
	private readonly bool _canBypassAllMiddleware = middlewareInvoker is DispatchMiddlewareInvoker { HasMiddleware: false };
	private readonly bool _directLocalActionPathEnabled = IsDirectLocalActionPathEnabled(middlewareInvoker, busOptionsMap);

	// PERF: Pre-computed combined check for the most common fast path (direct local, no router).
	// Combines 3 invariant checks into 1, reducing branch evaluations on every dispatch.
	private readonly bool _directLocalNoRouterFastPath =
		IsDirectLocalActionPathEnabled(middlewareInvoker, busOptionsMap) && localMessageBus is not null && dispatchRouter is null;
	// PERF: When UseLightMode is true, correlation is disabled to eliminate
	// 2 volatile writes (MarkForLazyCorrelation/MarkForLazyCausation) per dispatch.
	private readonly bool _correlationEnabled = ResolveCorrelationEnabled(dispatchOptions);

	// The ambient context is published only on a host that registered IMessageContextAccessor, decided once
	// here. A handler is handed its context as a parameter, so a host that has not asked for the ambient value
	// pays nothing for it: publishing is an AsyncLocal write, which copies the execution context per dispatch.
	private readonly bool _publishAmbientContext =
		serviceProvider?.GetService(typeof(IMessageContextAccessor)) is not null;

	private readonly bool _emitDirectLocalResultMetadata =
		dispatchOptions?.Value.CrossCutting.Performance.EmitDirectLocalResultMetadata ?? false;

	// PERF: Cache terminal handler delegate once to avoid method-group conversion on every dispatch.
	private readonly Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>> _finalHandlerDelegate =
		(finalHandler ?? throw new ArgumentNullException(nameof(finalHandler))).HandleAsync;

	// lazily-computed guard that surfaces (loudly, once) any pipeline middleware the streaming
	// dispatch paths bypass. The bypassed set is invariant for the container, so it is computed on first use.
	private StreamingPipelineBypassGuard? _streamingBypassGuard;

	private StreamingPipelineBypassGuard StreamingBypassGuard
		=> _streamingBypassGuard ??= new StreamingPipelineBypassGuard(serviceProvider!);

	/// <summary>
	/// Dispatches a message through the pipeline with high-performance optimizations.
	/// </summary>
	/// <typeparam name="TMessage"> The type of message to dispatch. </typeparam>
	/// <param name="message"> The message to dispatch. </param>
	/// <param name="context"> The message context. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task representing the dispatch result. </returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Dispatch uses reflection-based handler resolution and typed invoker construction.")]
	[RequiresDynamicCode("Dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	[UnconditionalSuppressMessage("Trimming", "IL2046",
		Justification = "Dispatcher is internal and has no public constructor, so a consumer reaches dispatch only through registration; the registration surface carries the annotation. The reflective invoker is selected by ConfigureHandlerInvoker, which registers the source-generated HandlerInvokerAot when RuntimeFeature.IsDynamicCodeSupported is false.")]
	[UnconditionalSuppressMessage("AOT", "IL3051",
		Justification = "Dispatcher is internal and has no public constructor, so a consumer reaches dispatch only through registration; the registration surface carries the annotation. The reflective invoker is selected by ConfigureHandlerInvoker, which registers the source-generated HandlerInvokerAot when RuntimeFeature.IsDynamicCodeSupported is false.")]
	public ValueTask<IMessageResult> DispatchAsync<TMessage>(
		TMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ThrowIfContextIsInUse(context);

		// PERF: Delegate to concrete MessageContext overload for JIT devirtualization.
		// This branch applies when the supplied context is a MessageContext.
		if (context is MessageContext mc)
		{
			return DispatchAsync(message, mc, cancellationToken);
		}

		if (cancellationToken.IsCancellationRequested && ShouldReturnCancelledResult(context))
		{
			return CancelledResultTask;
		}

		// PERF: Use typeof(TMessage) when the generic type parameter is sealed or a value type.
		// The JIT evaluates typeof(TMessage).IsSealed at JIT-time for each instantiation, making
		// this a zero-cost branch that avoids the virtual GetType() call for sealed message types.
		var messageType = typeof(TMessage).IsSealed || typeof(TMessage).IsValueType
			? typeof(TMessage)
			: message.GetType();

		// PERF: Single combined cache lookup replaces separate CanBypassMiddleware + ExpectsResponse +
		// type-check calls. Saves ~15-20ns by avoiding two ConcurrentDictionary accesses.
		var dispatchInfo = GetMessageDispatchInfo(messageType);

		if (_directLocalNoRouterFastPath &&
			dispatchInfo.CanBypassMiddleware &&
			RoutingDecisionAccessor.GetRoutingDecisionFast(context) is null)
		{
			if (TryDispatchFastPath(message, context, in dispatchInfo, cancellationToken, out var fastPathTask))
			{
				return fastPathTask;
			}
		}

		var routingTask = EnsureRoutingDecisionAsync(message, context, cancellationToken);
		if (!routingTask.IsCompletedSuccessfully)
		{
			return DispatchWithPreRoutingAsync(message, context, routingTask, dispatchInfo, cancellationToken);
		}

		var routingDecision = routingTask.Result;
		if (routingDecision is { IsSuccess: false } failedDecision)
		{
			return new(CreateRoutingFailureResult(context, failedDecision));
		}

		if (_directLocalActionPathEnabled &&
			localMessageBus is not null &&
			dispatchInfo.CanBypassMiddleware &&
			IsLocalRoute(context) &&
			TryDispatchFastPath(message, context, in dispatchInfo, cancellationToken, out var localTask))
		{
			return localTask;
		}

		return DispatchOptimizedAsync(message, context, dispatchInfo.CanBypassMiddleware, cancellationToken);
	}

	/// <summary>
	/// Internal overload accepting concrete <see cref="MessageContext"/> to permit
	/// JIT specialization of context accesses during dispatch.
	/// </summary>
	/// <remarks>
	/// <para>
	/// When the JIT sees <c>MessageContext</c> instead of <c>IMessageContext</c>, it can
	/// devirtualize property reads (MessageId, CorrelationId, CausationId, etc.) and
	/// inline the property getters. The resulting code and performance depend on the runtime and workload.
	/// </para>
	/// <para>
	/// The public <see cref="DispatchAsync{TMessage}(TMessage, IMessageContext, CancellationToken)"/>
	/// checks <c>context is MessageContext mc</c> and delegates here when that check succeeds.
	/// </para>
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Dispatch uses reflection-based handler resolution and typed invoker construction.")]
	[RequiresDynamicCode("Dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	internal ValueTask<IMessageResult> DispatchAsync<TMessage>(
		TMessage message,
		MessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		// Same logic as public DispatchAsync but with concrete MessageContext type,
		// permitting JIT specialization of context property accesses.
		ArgumentNullException.ThrowIfNull(message);

		// Cancellation is honoured BEFORE the fast path: a consumer opted in via
		// Dispatch:ReturnCancelledResult must not have its handler executed on an
		// already-cancelled token when this overload is used.
		if (cancellationToken.IsCancellationRequested && ShouldReturnCancelledResult(context))
		{
			return CancelledResultTask;
		}

		// PERF: Check the fast path next, before the null checks.
		// _directLocalNoRouterFastPath is a pre-computed invariant that implies middlewareInvoker
		// and finalHandler are non-null (requires DispatchMiddlewareInvoker + localMessageBus + no router).
		if (_directLocalNoRouterFastPath)
		{
			var messageType = typeof(TMessage).IsSealed || typeof(TMessage).IsValueType
				? typeof(TMessage)
				: message.GetType();

			var dispatchInfo = GetMessageDispatchInfo(messageType);

			if (dispatchInfo.CanBypassMiddleware &&
				RoutingDecisionAccessor.GetRoutingDecisionFast(context) is null)
			{
				if (TryDispatchFastPath(message, context, in dispatchInfo, cancellationToken, out var fastPathTask))
				{
					return fastPathTask;
				}
			}
		}

		var routingMessageType = typeof(TMessage).IsSealed || typeof(TMessage).IsValueType
			? typeof(TMessage)
			: message.GetType();

		var routingDispatchInfo = GetMessageDispatchInfo(routingMessageType);

		var routingTask = EnsureRoutingDecisionAsync(message, context, cancellationToken);
		if (!routingTask.IsCompletedSuccessfully)
		{
			return DispatchWithPreRoutingAsync(message, context, routingTask, routingDispatchInfo, cancellationToken);
		}

		var routingDecision = routingTask.Result;
		if (routingDecision is { IsSuccess: false } failedDecision)
		{
			return new(CreateRoutingFailureResult(context, failedDecision));
		}

		if (_directLocalActionPathEnabled &&
			localMessageBus is not null &&
			routingDispatchInfo.CanBypassMiddleware &&
			IsLocalRoute(context))
		{
			if (TryDispatchFastPath(message, context, in routingDispatchInfo, cancellationToken, out var fastPathTask))
			{
				return fastPathTask;
			}
		}

		return DispatchOptimizedAsync(message, context, routingDispatchInfo.CanBypassMiddleware, cancellationToken);
	}

	/// <summary>
	/// Dispatches an action through the pipeline and returns the response with high-performance optimizations.
	/// </summary>
	/// <typeparam name="TMessage"> The type of action to dispatch. </typeparam>
	/// <typeparam name="TResponse"> The type of response expected. </typeparam>
	/// <param name="message"> The action to dispatch. </param>
	/// <param name="context"> The message context. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task representing the dispatch result with response. </returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Dispatch uses reflection-based handler resolution and typed invoker construction.")]
	[RequiresDynamicCode("Dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	[UnconditionalSuppressMessage("Trimming", "IL2046",
		Justification = "Dispatcher is internal and has no public constructor, so a consumer reaches dispatch only through registration; the registration surface carries the annotation. The reflective invoker is selected by ConfigureHandlerInvoker, which registers the source-generated HandlerInvokerAot when RuntimeFeature.IsDynamicCodeSupported is false.")]
	[UnconditionalSuppressMessage("AOT", "IL3051",
		Justification = "Dispatcher is internal and has no public constructor, so a consumer reaches dispatch only through registration; the registration surface carries the annotation. The reflective invoker is selected by ConfigureHandlerInvoker, which registers the source-generated HandlerInvokerAot when RuntimeFeature.IsDynamicCodeSupported is false.")]
	public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ThrowIfContextIsInUse(context);

		if (cancellationToken.IsCancellationRequested && ShouldReturnCancelledResult(context))
		{
			return CancelledResultTaskCache<TResponse>.Task;
		}

		var messageType = typeof(TMessage).IsSealed || typeof(TMessage).IsValueType
			? typeof(TMessage)
			: message.GetType();
		var dispatchInfo = GetMessageDispatchInfo(messageType);
		var canBypass = dispatchInfo.CanBypassMiddleware;

		if (_directLocalNoRouterFastPath &&
			canBypass &&
			RoutingDecisionAccessor.GetRoutingDecisionFast(context) is null)
		{
			return DispatchTypedDirectLocalAsync<TMessage, TResponse>(message, context, in dispatchInfo, cancellationToken);
		}

		var routingTask = EnsureRoutingDecisionAsync(message, context, cancellationToken);
		if (!routingTask.IsCompletedSuccessfully)
		{
			return DispatchWithPreRoutingAsync<TMessage, TResponse>(message, context, routingTask, dispatchInfo, cancellationToken);
		}

		var routingDecision = routingTask.Result;
		if (routingDecision is { IsSuccess: false } failedDecision)
		{
			return new(CreateRoutingFailureResult<TResponse>(context, failedDecision));
		}

		if (_directLocalActionPathEnabled && localMessageBus is not null && IsLocalRoute(context))
		{
			if (!canBypass)
			{
				return DispatchOptimizedWithResponseAsync<TMessage, TResponse>(message, context, canBypassMiddleware: false, cancellationToken);
			}

			return DispatchTypedDirectLocalAsync<TMessage, TResponse>(message, context, in dispatchInfo, cancellationToken);
		}

		return DispatchOptimizedWithResponseAsync<TMessage, TResponse>(message, context, canBypass, cancellationToken);
	}

	[RequiresUnreferencedCode("Dispatch uses reflection-based handler resolution and typed invoker construction.")]
	[RequiresDynamicCode("Dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private async ValueTask<IMessageResult> DispatchWithPreRoutingAsync<TMessage>(
		TMessage message,
		IMessageContext context,
		ValueTask<RoutingDecision?> routingTask,
		MessageDispatchInfo dispatchInfo,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		var routingDecision = await routingTask.ConfigureAwait(false);
		if (routingDecision is { IsSuccess: false } failedDecision)
		{
			return CreateRoutingFailureResult(context, failedDecision);
		}

		// PERF: Reuse dispatch metadata resolved by the caller.
		var canBypass = dispatchInfo.CanBypassMiddleware;

		if (_directLocalActionPathEnabled &&
			localMessageBus is not null &&
			canBypass &&
			IsLocalRoute(context) &&
			TryDispatchFastPath(message, context, in dispatchInfo, cancellationToken, out var localTask))
		{
			return await localTask.ConfigureAwait(false);
		}

		return await DispatchOptimizedAsync(message, context, canBypass, cancellationToken).ConfigureAwait(false);
	}

	[RequiresUnreferencedCode("Dispatch uses reflection-based handler resolution and typed invoker construction.")]
	[RequiresDynamicCode("Dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private async ValueTask<MessageResult<TResponse>> DispatchWithPreRoutingAsync<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		ValueTask<RoutingDecision?> routingTask,
		MessageDispatchInfo dispatchInfo,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		var routingDecision = await routingTask.ConfigureAwait(false);
		if (routingDecision is { IsSuccess: false } failedDecision)
		{
			return CreateRoutingFailureResult<TResponse>(context, failedDecision);
		}

		if (_directLocalActionPathEnabled && localMessageBus is not null && IsLocalRoute(context))
		{
			if (!dispatchInfo.CanBypassMiddleware)
			{
				return await DispatchOptimizedWithResponseAsync<TMessage, TResponse>(message, context, canBypassMiddleware: false, cancellationToken)
					.ConfigureAwait(false);
			}

			return await DispatchTypedDirectLocalAsync<TMessage, TResponse>(message, context, in dispatchInfo, cancellationToken)
				.ConfigureAwait(false);
		}

		return await DispatchOptimizedWithResponseAsync<TMessage, TResponse>(
				message,
				context,
				dispatchInfo.CanBypassMiddleware,
				cancellationToken)
			.ConfigureAwait(false);
	}
	private static TResponse? CastUltraLocalResponse<TResponse>(object? value)
	{
		if (value is null)
		{
			return default;
		}

		if (value is TResponse typed)
		{
			return typed;
		}

		throw ResponseTypeMismatch.Create(value, typeof(TResponse));
	}
	/// <summary>
	/// Selects and runs the direct-local fast path for a bypass-eligible message. Callers gate this on
	/// their own eligibility guard; this method owns only the action/event selection.
	/// </summary>
	/// <remarks>
	/// Aggressively inlined and generic over <typeparamref name="TMessage"/> so each call site keeps the
	/// shape it had when the block was written out by hand: no delegate, no closure, no allocation and no
	/// virtual dispatch. It exists because the block was duplicated across three entry points and drifted.
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Direct local dispatch uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Direct local dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private bool TryDispatchFastPath<TMessage>(
		TMessage message,
		IMessageContext context,
		in MessageDispatchInfo dispatchInfo,
		CancellationToken cancellationToken,
		out ValueTask<IMessageResult> task)
		where TMessage : IDispatchMessage
	{
		if (dispatchInfo.IsAction)
		{
			var action = (IDispatchAction)message;
			if (dispatchInfo.DirectLocalNoResponseEligible &&
				TryDispatchUltraLocalNoResponseFast(
					message,
					action,
					context,
					(CommandSlot)dispatchInfo.Slot!,
					out task,
					cancellationToken))
			{
				return true;
			}

			if (dispatchInfo.DirectLocalTypedEligible &&
				TryDispatchUltraLocalUntypedResponseFast(
					message,
					action,
					context,
					dispatchInfo.Slot!,
					out task,
					cancellationToken))
			{
				return true;
			}

			// The task is handed to the caller, which awaits it exactly once.
#pragma warning disable CA2012
			task = dispatchInfo.ExpectsResponse
				? DispatchDirectLocalActionUntypedWithResponseAsync(message, action, context, cancellationToken)
				: DispatchDirectLocalActionAsync(message, action, context, cancellationToken);
#pragma warning restore CA2012
			return true;
		}

		if (dispatchInfo.IsEvent)
		{
#pragma warning disable CA2012
			task = DispatchDirectLocalEventAsync(message, (IDispatchEvent)message, context, cancellationToken);
#pragma warning restore CA2012
			return true;
		}

		task = default;
		return false;
	}

	/// <summary>
	/// Runs the direct-local path for a typed action: the prevalidated invoker when the message type is
	/// eligible for it, otherwise the resolving direct-local path. Callers gate this on their own
	/// eligibility guard; this method owns only the invoker selection.
	/// </summary>
	/// <remarks>
	/// Aggressively inlined and generic over <typeparamref name="TMessage"/> and
	/// <typeparamref name="TResponse"/> so each call site keeps the shape it had when the block was
	/// written out by hand: no delegate, no closure, no allocation and no virtual dispatch. It exists
	/// because the block was duplicated across the typed entry point and its pre-routing continuation.
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Direct local dispatch uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Direct local dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private ValueTask<MessageResult<TResponse>> DispatchTypedDirectLocalAsync<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		in MessageDispatchInfo dispatchInfo,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		if (dispatchInfo.Slot is HandlerSlot<TResponse> slot && dispatchInfo.DirectLocalTypedEligible)
		{
			return DispatchThroughSlot(message, context, slot, cancellationToken);
		}

		if (dispatchInfo.DirectLocalTypedEligible &&
			TryDispatchUltraLocalTypedFast<TMessage, TResponse>(
				message,
				context,
				dispatchInfo.Slot!,
				out var promotedTask,
				cancellationToken))
		{
			return promotedTask;
		}

		return DispatchDirectLocalActionWithResponseAsync<TMessage, TResponse>(message, context, cancellationToken);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryDispatchUltraLocalNoResponseFast<TMessage>(
		TMessage message,
		IDispatchAction action,
		IMessageContext context,
		CommandSlot slot,
		out ValueTask<IMessageResult> task,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		// PERF: Cancellation check removed — caller (DispatchAsync) already checks
		// cancellationToken.IsCancellationRequested before calling this method.
		// If the token becomes cancelled between the caller's check and handler invocation,
		// the handler will throw OperationCanceledException which is caught below.

		// Publishes the context as the ambient one around the handler, on a host that registered the accessor
		// (PushAmbientContext does nothing otherwise). With it published, a DispatchAsync(message, token) the
		// handler makes is a child of this dispatch and IMessageContextAccessor returns this context. Without
		// it that call starts a new root, and the handler dispatches a child by passing
		// context.CreateChildContext(). Publishing is an AsyncLocal write pair, which copies the execution
		// context: that is the per-dispatch allocation a default host no longer pays.
		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				InitializeDirectLocalContext(message, context);

				var invocation = slot.Invoke(localMessageBus!, action, null, context, cancellationToken);

				if (invocation.IsCompletedSuccessfully)
				{
					task = DirectLocalSuccessResultTask;
					return true;
				}

				task = AwaitDirectLocalNoResponseAsync(invocation, context);

				return true;
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				task = CancelledResultTask;
				return true;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryDispatchUltraLocalUntypedResponseFast<TMessage>(
		TMessage message,
		IDispatchAction action,
		IMessageContext context,
		HandlerSlot slot,
		out ValueTask<IMessageResult> task,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		// PERF: Cancellation check removed — caller (DispatchAsync) already checks
		// cancellationToken.IsCancellationRequested before calling this method.

		// Publishes the context as the ambient one around the handler, on a host that registered the accessor
		// (PushAmbientContext does nothing otherwise). With it published, a DispatchAsync(message, token) the
		// handler makes is a child of this dispatch and IMessageContextAccessor returns this context. Without
		// it that call starts a new root, and the handler dispatches a child by passing
		// context.CreateChildContext(). Publishing is an AsyncLocal write pair, which copies the execution
		// context: that is the per-dispatch allocation a default host no longer pays.
		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				InitializeDirectLocalContext(message, context);

				var invocation = slot.InvokeObject(localMessageBus!, action, null, context, cancellationToken);

				if (invocation.IsCompletedSuccessfully)
				{
					task = new(SimpleMessageResult.FromResponse(invocation.Result));
					return true;
				}

				task = AwaitDirectLocalUntypedWithResponseAsync(invocation, context);

				return true;
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				task = CancelledResultTask;
				return true;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	/// <summary>
	/// Runs the message's handler through its typed slot: the response travels typed from the handler to the
	/// result, so a synchronously completing handler is dispatched without boxing or a result object.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueTask<MessageResult<TResponse>> DispatchThroughSlot<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		HandlerSlot<TResponse> slot,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		// Same ambient-context contract as the other direct-local paths; see TryDispatchUltraLocalNoResponseFast.
		// It applies to a handler that returns a value exactly as to one that does not: on a host that
		// registered the accessor a nested DispatchAsync(message, token) is a child of this dispatch on
		// both paths, and on a default host it is a new root on both.
		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				InitializeDirectLocalContext(message, context);

				// The context is PASSED as well as the activation context: a behaviour wrapped around the handler
				// receives it directly, whether or not the host publishes an ambient value.
				var invocation = slot.Invoke(localMessageBus!, message, context, context, cancellationToken);
				if (invocation.IsCompletedSuccessfully)
				{
					return new(CreateDirectLocalTypedSuccessResult(invocation.Result, context));
				}

				return AwaitSlotResponseAsync(invocation, context);
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTaskCache<TResponse>.Task;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	private async ValueTask<MessageResult<TResponse>> AwaitSlotResponseAsync<TResponse>(
		ValueTask<TResponse> invocation,
		IMessageContext context)
	{
		try
		{
			return CreateDirectLocalTypedSuccessResult(await invocation.ConfigureAwait(false), context);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return CancelledResultTaskCache<TResponse>.Value;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryDispatchUltraLocalTypedFast<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		HandlerSlot slot,
		out ValueTask<MessageResult<TResponse>> task,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		// PERF: Cancellation check removed — caller (DispatchAsync<TMessage, TResponse>) already
		// checks cancellationToken.IsCancellationRequested before calling this method.
		// Saves one branch + ShouldReturnCancelledResult per dispatch.

		// Publishes the context as the ambient one around the handler, on a host that registered the accessor
		// (PushAmbientContext does nothing otherwise). With it published, a DispatchAsync(message, token) the
		// handler makes is a child of this dispatch and IMessageContextAccessor returns this context. Without
		// it that call starts a new root, and the handler dispatches a child by passing
		// context.CreateChildContext(). Publishing is an AsyncLocal write pair, which copies the execution
		// context: that is the per-dispatch allocation a default host no longer pays.
		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				InitializeDirectLocalContext(message, context);

				var invocation = slot.InvokeObject(localMessageBus!, message, null, context, cancellationToken);

				if (invocation.IsCompletedSuccessfully)
				{
					task = new(CreateDirectLocalTypedSuccessResult<TResponse>(invocation.Result, context));
					return true;
				}

				task = AwaitDirectLocalWithResponseAsync<TResponse>(invocation, context);

				return true;
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				task = CancelledResultTaskCache<TResponse>.Task;
				return true;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	/// <summary>
	/// Optimized dispatch path using cached type metadata and minimal allocations.
	/// On a host that registered the message context accessor, publishes the ambient context at the dispatcher
	/// level, so it is available regardless of middleware configuration. A default host publishes nothing.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Transport binding resolution happens FIRST, before any middleware execution.
	/// This ensures pipeline profile resolution can consider the transport source.
	/// </para>
	/// <para>
	/// <strong>Performance note:</strong> This method avoids the <c>async</c> keyword to
	/// prevent state machine allocation on synchronous completion paths. When the middleware
	/// chain and handler complete synchronously (the common case for in-process handlers),
	/// no <see cref="Task"/> allocation occurs beyond the cached result.
	/// </para>
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueTask<IMessageResult> DispatchOptimizedAsync<TMessage>(
		TMessage message,
		IMessageContext context,
		bool canBypassMiddleware,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		if (cancellationToken.IsCancellationRequested)
		{
			if (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}

			cancellationToken.ThrowIfCancellationRequested();
		}

		var previous = PushAmbientContext(context);

		try
		{
			InitializeDispatchContext(message, context);
			var finalHandlerDelegate = _finalHandlerDelegate;
			var invocation = canBypassMiddleware
				? finalHandlerDelegate(message, context, cancellationToken)
				: middlewareInvoker!.InvokeAsync(message, context, finalHandlerDelegate, cancellationToken);

			if (invocation.IsCompletedSuccessfully)
			{
				PopAmbientContext(previous);
				return GetCachedResultTask(invocation.Result);
			}

			// IMPORTANT: Pop ambient context HERE (same execution context where Push happened)
			// before entering the async continuation. AsyncLocal writes in async methods only
			// affect the child EC copy — they don't propagate back to the caller's EC.
			PopAmbientContext(previous);
			return AwaitDispatchOptimizedAsync(invocation, context);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			PopAmbientContext(previous);
			return CancelledResultTask;
		}
		catch
		{
			PopAmbientContext(previous);
			throw;
		}
	}

	/// <summary>
	/// Async continuation for <see cref="DispatchOptimizedAsync{TMessage}"/> when the invocation
	/// does not complete synchronously. Separated to avoid state machine allocation on the fast path.
	/// </summary>
	/// <remarks>
	/// The ambient context is already popped by the caller (non-async method) before this method
	/// is entered. The middleware continuation still has the correct ambient context in its captured
	/// <see cref="System.Threading.ExecutionContext"/>.
	/// </remarks>
	private async ValueTask<IMessageResult> AwaitDispatchOptimizedAsync(
		ValueTask<IMessageResult> invocation,
		IMessageContext context)
	{
		try
		{
			return await invocation.ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return MR.Cancelled();
		}
	}

	/// <summary>
	/// Optimized dispatch path for messages with responses.
	/// On a host that registered the message context accessor, publishes the ambient context at the dispatcher
	/// level, so it is available regardless of middleware configuration. A default host publishes nothing.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Transport binding resolution happens FIRST, before any middleware execution.
	/// This ensures pipeline profile resolution can consider the transport source.
	/// </para>
	/// <para>
	/// <strong>Performance note:</strong> This method avoids the <c>async</c> keyword to
	/// prevent state machine allocation on synchronous completion paths.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException"> </exception>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueTask<MessageResult<TResponse>> DispatchOptimizedWithResponseAsync<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		bool canBypassMiddleware,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		if (cancellationToken.IsCancellationRequested)
		{
			if (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTaskCache<TResponse>.Task;
			}

			cancellationToken.ThrowIfCancellationRequested();
		}

		var previous = PushAmbientContext(context);

		try
		{
			InitializeDispatchContext(message, context);
			var finalHandlerDelegate = _finalHandlerDelegate;
			var invocation = canBypassMiddleware
				? finalHandlerDelegate(message, context, cancellationToken)
				: middlewareInvoker!.InvokeAsync(message, context, finalHandlerDelegate, cancellationToken);

			if (invocation.IsCompletedSuccessfully)
			{
				PopAmbientContext(previous);
				return new(ConvertResult<TResponse>(invocation.Result));
			}

			// IMPORTANT: Pop ambient context HERE (same EC where Push happened).
			PopAmbientContext(previous);
			return AwaitDispatchOptimizedWithResponseAsync<TResponse>(invocation, context);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			PopAmbientContext(previous);
			return CancelledResultTaskCache<TResponse>.Task;
		}
		catch
		{
			PopAmbientContext(previous);
			throw;
		}
	}

	/// <summary>
	/// Async continuation for <see cref="DispatchOptimizedWithResponseAsync{TMessage,TResponse}"/> when the invocation
	/// does not complete synchronously.
	/// </summary>
	private async ValueTask<MessageResult<TResponse>> AwaitDispatchOptimizedWithResponseAsync<TResponse>(
		ValueTask<IMessageResult> invocation,
		IMessageContext context)
	{
		try
		{
			var result = await invocation.ConfigureAwait(false);
			return ConvertResult<TResponse>(result);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return CancelledResultTaskCache<TResponse>.Value;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void InitializeDispatchContext<TMessage>(TMessage message, IMessageContext context)
		where TMessage : IDispatchMessage
	{
		// PERF-T2: Skip GetTransportBinding for outbound dispatches (no transport origin).
		// Transport adapters set TransportBindingNameProperty on inbound messages. For outbound
		// dispatches (the common case), the context has no items set, so the binding call would
		// always return null after triggering a dictionary allocation (~80B wasted).
		// For MessageContext, use TryGetItemFast to check without allocating the Items dictionary.
		if (transportContextProvider != null && HasTransportOrigin(context))
		{
			var transportBinding = transportContextProvider.GetTransportBinding(context);
			if (transportBinding != null)
			{
				context.Items[TransportBindingContextKey] = transportBinding;
			}
		}

		// PERF-6: Use lazy generation for CorrelationId and CausationId.
		if (_correlationEnabled)
		{
			if (context is MessageContext mc)
			{
				mc.MarkForLazyCorrelation();
				mc.MarkForLazyCausation();
			}
			else
			{
				context.CorrelationId ??= Uuid7Extensions.GenerateGuid().ToString();
				if (context.CausationId is null && context.CorrelationId is not null)
				{
					context.CausationId = context.CorrelationId;
				}
			}
		}

		context.Message = message;

		if (context.GetMessageType() is null)
		{
			var messageType = message.GetType();
			context.SetMessageType(MessageTypeCache.GetTypeName(messageType));
			context.MarkMessageTypeAsRoutingDefault();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void InitializeDirectLocalContext<TMessage>(TMessage message, IMessageContext context)
		where TMessage : IDispatchMessage
	{
		context.Message = message;

		if (_correlationEnabled)
		{
			if (context is MessageContext messageContext)
			{
				messageContext.MarkForLazyCorrelation();
				messageContext.MarkForLazyCausation();
			}
			else
			{
				context.CorrelationId ??= Uuid7Extensions.GenerateGuid().ToString();
				if (context.CausationId is null && context.CorrelationId is not null)
				{
					context.CausationId = context.CorrelationId;
				}
			}
		}

		if (context.GetMessageType() is null)
		{
			context.SetMessageType(MessageTypeCache.GetTypeName(message.GetType()));
			context.MarkMessageTypeAsRoutingDefault();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueTask<RoutingDecision?> EnsureRoutingDecisionAsync<TMessage>(
		TMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		if (TryGetUsableRoutingDecision(context, out var existingDecision))
		{
			return ValueTask.FromResult<RoutingDecision?>(existingDecision);
		}

		if (dispatchRouter is null)
		{
			return ValueTask.FromResult<RoutingDecision?>(null);
		}

		// The router may depend on message values or request identity. Only the selectors
		// know whether an individual rule is safe to cache by message type.
		return ResolveRoutingDecisionAsync(dispatchRouter, message, context, cancellationToken);
	}

	private async ValueTask<RoutingDecision?> ResolveRoutingDecisionAsync<TMessage>(
		IDispatchRouter router,
		TMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		var routeTask = router.RouteAsync(message, context, cancellationToken);
		var decision = routeTask.IsCompletedSuccessfully
			? routeTask.Result
			: await routeTask.ConfigureAwait(false);

		RoutingDecisionAccessor.SetRoutingDecision(context, decision);

		return decision;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool TryGetUsableRoutingDecision(IMessageContext context, out RoutingDecision decision)
	{
		decision = RoutingDecisionAccessor.GetRoutingDecisionFast(context)!;
		if (decision is null)
		{
			return false;
		}

		// Fake IMessageContext instances may return a dummy RoutingDecision with null/empty fields.
		// Only treat decisions as precomputed when they are semantically valid.
		return !string.IsNullOrEmpty(decision.Transport) || !string.IsNullOrEmpty(decision.FailureReason);
	}

	private static IMessageResult CreateRoutingFailureResult(IMessageContext context, RoutingDecision decision)
	{
		var problem = new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.Routing,
			Title = "Routing failed",
			Status = 404,
			Detail = $"Routing failed: {decision.FailureReason ?? "unspecified"}",
			Instance = Guid.NewGuid().ToString(),
		};

		return MR.Failed(problem);
	}

	private static MessageResult<TResponse> CreateRoutingFailureResult<TResponse>(
		IMessageContext context,
		RoutingDecision decision)
	{
		var problem = new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.Routing,
			Title = "Routing failed",
			Status = 404,
			Detail = $"Routing failed: {decision.FailureReason ?? "unspecified"}",
			Instance = Guid.NewGuid().ToString(),
		};

		return new MessageResult<TResponse>(MR.Failed<TResponse>(problem?.Detail, problem));
	}

	/// <summary>
	/// Gets a value indicating whether dispatching <paramref name="messageType"/> may skip the middleware
	/// pipeline without changing observable behaviour.
	/// </summary>
	/// <param name="messageType">The message type about to be dispatched.</param>
	/// <returns><see langword="true"/> only when no configured middleware applies to that type.</returns>
	/// <remarks>
	/// Reports the decision the standard fast path already makes for itself, so a test can assert which
	/// arm a dispatch took. Cached per message type, so asking is not a per-dispatch cost.
	/// </remarks>
	[UnconditionalSuppressMessage(
		"Trimming", "IL2026:RequiresUnreferencedCode",
		Justification = "Reads a bool cached per message type; no member is resolved by this call.")]
	[UnconditionalSuppressMessage(
		"AOT", "IL3050:RequiresDynamicCode",
		Justification = "Reads a bool cached per message type; no type is constructed by this call.")]
	internal bool CanBypassMiddlewareFor(Type messageType)
	{
		ArgumentNullException.ThrowIfNull(messageType);

		return GetMessageDispatchInfo(messageType).CanBypassMiddleware;
	}

	[RequiresUnreferencedCode("Direct local action dispatch uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Direct local action dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private ValueTask<IMessageResult> DispatchDirectLocalActionAsync<TMessage>(
		TMessage message,
		IDispatchAction action,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		// PERF: Null checks removed — already validated by DispatchAsync caller.

		if (cancellationToken.IsCancellationRequested)
		{
			if (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}

			cancellationToken.ThrowIfCancellationRequested();
		}

		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				var hasUltraLocal = localMessageBus!.TryInvokeUltraLocalNoResponse(
					action,
					context,
					cancellationToken,
					out var ultraLocalInvocation,
					out var requiresContext);

				if (hasUltraLocal && !requiresContext)
				{
					InitializeDirectLocalContext(message, context);

					if (ultraLocalInvocation.IsCompletedSuccessfully)
					{
						return DirectLocalSuccessResultTask;
					}

					return AwaitDirectLocalNoResponseAsync(ultraLocalInvocation, context);
				}

				if (requiresContext)
				{
					InitializeDirectLocalContext(message, context);
					if (localMessageBus.TryInvokeDirectNoResponse(action, context, cancellationToken, out var invocation))
					{
						if (invocation.IsCompletedSuccessfully)
						{
							return DirectLocalSuccessResultTask;
						}

						return AwaitDirectLocalNoResponseAsync(invocation, context);
					}

					var sendTaskWithContext = localMessageBus.SendAsync(action, context, cancellationToken);
					if (sendTaskWithContext.IsCompletedSuccessfully)
					{
						_ = sendTaskWithContext.Result;
						return DirectLocalSuccessResultTask;
					}

					return AwaitDirectLocalSendNoResponseAsync(sendTaskWithContext, context);
				}

				InitializeDirectLocalContext(message, context);
				var sendTask = localMessageBus.SendAsync(action, context, cancellationToken);
				if (sendTask.IsCompletedSuccessfully)
				{
					_ = sendTask.Result;
					return DirectLocalSuccessResultTask;
				}

				return AwaitDirectLocalSendNoResponseAsync(sendTask, context);
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	[RequiresUnreferencedCode("Direct local action dispatch uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Direct local action dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private ValueTask<MessageResult<TResponse>> DispatchDirectLocalActionWithResponseAsync<TMessage, TResponse>(
		TMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		// PERF: Null checks removed — already validated by DispatchAsync caller.

		if (cancellationToken.IsCancellationRequested)
		{
			if (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTaskCache<TResponse>.Task;
			}

			cancellationToken.ThrowIfCancellationRequested();
		}

		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				var hasTypedUltraLocal = localMessageBus!.TryInvokeUltraLocalTyped<TMessage, TResponse>(
					message,
					context,
					cancellationToken,
					out var typedUltraLocalInvocation,
					out var requiresContext);

				if (hasTypedUltraLocal && !requiresContext)
				{
					InitializeDirectLocalContext(message, context);

					if (typedUltraLocalInvocation.IsCompletedSuccessfully)
					{
						return new(CreateDirectLocalTypedSuccessResult<TResponse>(typedUltraLocalInvocation.Result, context));
					}

					return AwaitDirectLocalTypedWithResponseAsync<TResponse>(typedUltraLocalInvocation, context);
				}

				var hasUltraLocal = localMessageBus.TryInvokeUltraLocal(
					message,
					context,
					cancellationToken,
					out var ultraLocalInvocation,
					out requiresContext);

				if (hasUltraLocal && !requiresContext)
				{
					InitializeDirectLocalContext(message, context);

					if (ultraLocalInvocation.IsCompletedSuccessfully)
					{
						return new(
							CreateDirectLocalTypedSuccessResult<TResponse>(CastUltraLocalResponse<TResponse>(ultraLocalInvocation.Result),
								context));
					}

					return AwaitDirectLocalWithResponseAsync<TResponse>(ultraLocalInvocation, context);
				}

				if (requiresContext)
				{
					InitializeDirectLocalContext(message, context);
					if (localMessageBus.TryInvokeDirect(message, context, cancellationToken, out var invocation))
					{
						if (invocation.IsCompletedSuccessfully)
						{
							return new(CreateDirectLocalTypedSuccessResult<TResponse>(invocation.Result, context));
						}

						return AwaitDirectLocalWithResponseAsync<TResponse>(invocation, context);
					}

					var sendTaskWithContext = localMessageBus.SendAsync(message, context, cancellationToken);
					if (sendTaskWithContext.IsCompletedSuccessfully)
					{
						return new(CreateDirectLocalTypedSuccessResult<TResponse>(sendTaskWithContext.Result, context));
					}

					return AwaitDirectLocalSendWithResponseAsync<TResponse>(sendTaskWithContext, context);
				}

				InitializeDirectLocalContext(message, context);
				var sendTask = localMessageBus.SendAsync(message, context, cancellationToken);
				if (sendTask.IsCompletedSuccessfully)
				{
					return new(CreateDirectLocalTypedSuccessResult<TResponse>(sendTask.Result, context));
				}

				return AwaitDirectLocalSendWithResponseAsync<TResponse>(sendTask, context);
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTaskCache<TResponse>.Task;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	[RequiresUnreferencedCode("Direct local action dispatch uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Direct local action dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private ValueTask<IMessageResult> DispatchDirectLocalActionUntypedWithResponseAsync<TMessage>(
		TMessage message,
		IDispatchAction action,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		// PERF: Null checks removed — already validated by DispatchAsync caller.

		if (cancellationToken.IsCancellationRequested)
		{
			if (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}

			cancellationToken.ThrowIfCancellationRequested();
		}

		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				var hasUltraLocal = localMessageBus!.TryInvokeUltraLocal(
					action,
					context,
					cancellationToken,
					out var ultraLocalInvocation,
					out var requiresContext);

				if (hasUltraLocal && !requiresContext)
				{
					InitializeDirectLocalContext(message, context);

					if (ultraLocalInvocation.IsCompletedSuccessfully)
					{
						return new(SimpleMessageResult.FromResponse(ultraLocalInvocation.Result));
					}

					return AwaitDirectLocalUntypedWithResponseAsync(ultraLocalInvocation, context);
				}

				if (requiresContext)
				{
					InitializeDirectLocalContext(message, context);
					if (localMessageBus.TryInvokeDirect(action, context, cancellationToken, out var invocation))
					{
						if (invocation.IsCompletedSuccessfully)
						{
							return new(SimpleMessageResult.FromResponse(invocation.Result));
						}

						return AwaitDirectLocalUntypedWithResponseAsync(invocation, context);
					}

					var sendTaskWithContext = localMessageBus.SendAsync(action, context, cancellationToken);
					if (sendTaskWithContext.IsCompletedSuccessfully)
					{
						return new(SimpleMessageResult.FromResponse(sendTaskWithContext.Result));
					}

					return AwaitDirectLocalSendUntypedWithResponseAsync(sendTaskWithContext, context);
				}

				InitializeDirectLocalContext(message, context);
				var sendTask = localMessageBus.SendAsync(action, context, cancellationToken);
				if (sendTask.IsCompletedSuccessfully)
				{
					return new(SimpleMessageResult.FromResponse(sendTask.Result));
				}

				return AwaitDirectLocalSendUntypedWithResponseAsync(sendTask, context);
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	[RequiresUnreferencedCode("Direct local event dispatch uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Direct local event dispatch uses MakeGenericType/MakeGenericMethod for typed handler invocation.")]
	private ValueTask<IMessageResult> DispatchDirectLocalEventAsync<TMessage>(
		TMessage message,
		IDispatchEvent evt,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		// PERF: Null checks removed — already validated by DispatchAsync caller.

		if (cancellationToken.IsCancellationRequested)
		{
			if (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}

			cancellationToken.ThrowIfCancellationRequested();
		}

		var previous = PushAmbientContext(context);
		try
		{
			try
			{
				InitializeDirectLocalContext(message, context);
				var invocation = localMessageBus!.PublishEventAsync(evt, context, cancellationToken);
				if (ReferenceEquals(invocation, LocalMessageBus.UnhandledReceivedEvent))
				{
					// A received event nothing handles is a failure the receiver must not acknowledge.
					return new ValueTask<IMessageResult>(LocalMessageBus.UnhandledReceivedEventResult);
				}

				if (invocation.IsCompletedSuccessfully)
				{
					return DirectLocalSuccessResultTask;
				}

				return AwaitDirectLocalEventAsync(invocation, context);
			}
			catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
			{
				return CancelledResultTask;
			}
		}
		finally
		{
			PopAmbientContext(previous);
		}
	}

	private async ValueTask<IMessageResult> AwaitDirectLocalNoResponseAsync(ValueTask invocation, IMessageContext context)
	{
		try
		{
			await invocation.ConfigureAwait(false);
			return SimpleMessageResult.SuccessResult;
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return MR.Cancelled();
		}
	}

	private async ValueTask<IMessageResult> AwaitDirectLocalSendNoResponseAsync(ValueTask<object?> sendTask, IMessageContext context)
	{
		try
		{
			_ = await sendTask.ConfigureAwait(false);
			return SimpleMessageResult.SuccessResult;
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return MR.Cancelled();
		}
	}

	private async ValueTask<MessageResult<TResponse>> AwaitDirectLocalWithResponseAsync<TResponse>(
		ValueTask<object?> invocation,
		IMessageContext context)
	{
		try
		{
			var result = await invocation.ConfigureAwait(false);
			return CreateDirectLocalTypedSuccessResult<TResponse>(result, context);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return CancelledResultTaskCache<TResponse>.Value;
		}
	}

	private async ValueTask<MessageResult<TResponse>> AwaitDirectLocalTypedWithResponseAsync<TResponse>(
		ValueTask<TResponse?> invocation,
		IMessageContext context)
	{
		try
		{
			var result = await invocation.ConfigureAwait(false);
			return CreateDirectLocalTypedSuccessResult(result, context);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return CancelledResultTaskCache<TResponse>.Value;
		}
	}

	private async ValueTask<MessageResult<TResponse>> AwaitDirectLocalSendWithResponseAsync<TResponse>(
		ValueTask<object?> sendTask,
		IMessageContext context)
	{
		try
		{
			return CreateDirectLocalTypedSuccessResult<TResponse>(await sendTask.ConfigureAwait(false), context);
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return CancelledResultTaskCache<TResponse>.Value;
		}
	}

	private async ValueTask<IMessageResult> AwaitDirectLocalUntypedWithResponseAsync(
		ValueTask<object?> invocation,
		IMessageContext context)
	{
		try
		{
			return SimpleMessageResult.FromResponse(await invocation.ConfigureAwait(false));
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return MR.Cancelled();
		}
	}

	private async ValueTask<IMessageResult> AwaitDirectLocalSendUntypedWithResponseAsync(
		ValueTask<object?> sendTask,
		IMessageContext context)
	{
		try
		{
			return SimpleMessageResult.FromResponse(await sendTask.ConfigureAwait(false));
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return MR.Cancelled();
		}
	}

	private async ValueTask<IMessageResult> AwaitDirectLocalEventAsync(Task invocation, IMessageContext context)
	{
		try
		{
			await invocation.ConfigureAwait(false);
			return SimpleMessageResult.SuccessResult;
		}
		catch (OperationCanceledException) when (ShouldReturnCancelledResult(context))
		{
			return MR.Cancelled();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ValueTask<IMessageResult> GetCachedResultTask(IMessageResult result)
	{
		if (ReferenceEquals(result, SimpleMessageResult.SuccessResult))
		{
			return DirectLocalSuccessResultTask;
		}

		if (ReferenceEquals(result, SimpleMessageResult.SuccessFromCacheResult))
		{
			return DirectLocalSuccessCacheHitResultTask;
		}

		return new(result);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private MessageResult<TResponse> CreateDirectLocalTypedSuccessResult<TResponse>(TResponse? directResult, IMessageContext context)
	{
		// The response travels typed in the result; it is not boxed.
		if (!_emitDirectLocalResultMetadata)
		{
			return new MessageResult<TResponse>(directResult);
		}

		return new MessageResult<TResponse>(new SimpleMessageResultOfT<TResponse>(
			value: directResult,
			succeeded: true,
			disposition: MessageDisposition.Handled,
			routingDecision: RoutingDecisionAccessor.GetRoutingDecisionFast(context),
			validationResult: context.ValidationResult(),
			authorizationResult: context.AuthorizationResult()));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private MessageResult<TResponse> CreateDirectLocalTypedSuccessResult<TResponse>(object? directResult, IMessageContext context)
	{
		if (directResult is TResponse typed)
		{
			return CreateDirectLocalTypedSuccessResult(typed, context);
		}

		if (directResult is null)
		{
			return CreateDirectLocalTypedSuccessResult<TResponse>(default, context);
		}

		return CreateDirectLocalTypedSuccessResult(CastUltraLocalResponse<TResponse>(directResult), context);
	}

	private static MessageResult<TResponse> ConvertResult<TResponse>(IMessageResult result)
	{
		if (result is MessageResult<TResponse> boxedStruct)
		{
			return boxedStruct;
		}

		if (result is IMessageResult<TResponse> typedResult)
		{
			return new MessageResult<TResponse>(typedResult);
		}

		// Common path: non-generic success singleton from final handler.
		if (ReferenceEquals(result, SimpleMessageResult.SuccessResult))
		{
			return new MessageResult<TResponse>(default(TResponse));
		}

		if (ReferenceEquals(result, SimpleMessageResult.SuccessFromCacheResult))
		{
			return new MessageResult<TResponse>(new SimpleSuccessMessageResultOfT<TResponse>(
				default,
				MessageDisposition.ServedFromCache));
		}

		// Every result carries its own response; the singletons above carry none.
		var value = CastUltraLocalResponse<TResponse>(result.UntypedReturnValue);
		if (result.Succeeded &&
			result.ErrorMessage is null &&
			result.ProblemDetails is null &&
			result.ValidationResult is null &&
			result.AuthorizationResult is null)
		{
			return result.Disposition == MessageDisposition.Handled
				? new MessageResult<TResponse>(value)
				: new MessageResult<TResponse>(new SimpleSuccessMessageResultOfT<TResponse>(value, result.Disposition));
		}

		return new MessageResult<TResponse>(new SimpleMessageResultOfT<TResponse>(
			value: value,
			succeeded: result.Succeeded,
			errorMessage: result.ErrorMessage,
			disposition: result.Disposition,
			validationResult: result.ValidationResult,
			authorizationResult: result.AuthorizationResult,
			problemDetails: result.ProblemDetails));
	}

	private static class CancelledResultTaskCache<TResponse>
	{
		internal static readonly MessageResult<TResponse> Value = new(MR.Cancelled<TResponse>());

		internal static readonly ValueTask<MessageResult<TResponse>> Task = new(Value);
	}

	private static class ResponseTypeTraits<TResponse>
	{
		internal static readonly bool AlwaysHasValue =
			typeof(TResponse).IsValueType && Nullable.GetUnderlyingType(typeof(TResponse)) is null;
	}

	private static bool IsDirectLocalActionPathEnabled(
		IDispatchMiddlewareInvoker? middlewareInvoker,
		IDictionary<string, MessageBusOptions>? busOptionsMap)
	{
		if (middlewareInvoker is not DispatchMiddlewareInvoker)
		{
			return false;
		}

		return !(busOptionsMap?.TryGetValue(LocalBusName, out var localOptions) == true && localOptions?.EnableRetries == true);
	}

	/// <summary>
	/// Resolves whether correlation tracking is enabled, accounting for <c>UseLightMode</c>.
	/// When <c>UseLightMode</c> is true, correlation is disabled to eliminate
	/// 2 volatile writes (MarkForLazyCorrelation + MarkForLazyCausation) per dispatch.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool ResolveCorrelationEnabled(IOptions<DispatchOptions>? options)
	{
		if (options?.Value is not { } opts)
		{
			return true;
		}

		if (opts.UseLightMode)
		{
			return false;
		}

		return opts.Features.EnableCorrelation;
	}

	/// <summary>
	/// Gets combined dispatch info for a message type in a single cache lookup, replacing
	/// repeated type checks and middleware applicability queries with one
	/// <see cref="ConcurrentDictionary{TKey,TValue}"/> access.
	/// </summary>
	private bool RequiresLiveHandlerContext(Type messageType) => localMessageBus?.RequiresLiveHandlerContext(messageType) ?? false;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Dispatch info resolution uses reflection for type analysis and fast-path invoker construction.")]
	[RequiresDynamicCode("Dispatch info resolution uses MakeGenericType/MakeGenericMethod for typed invoker construction.")]
	private MessageDispatchInfo GetMessageDispatchInfo(Type messageType)
	{
		return _messageDispatchInfoCache.GetOrAdd(
			messageType,
			static (type, state) =>
			{
				var canBypass = state._canBypassAllMiddleware ||
								(state._concreteMiddlewareInvoker?.CanBypassFor(type) ?? false);

				var isAction = typeof(IDispatchAction).IsAssignableFrom(type);
				var isEvent = typeof(IDispatchEvent).IsAssignableFrom(type);
				var expectsResponse = false;
				var directLocalNoResponseEligible = false;
				var directLocalTypedEligible = false;
				HandlerSlot? slot = null;

				if (isAction &&
					state._directLocalActionPathEnabled &&
					state.TryGetDirectLocalSlot(type, out var directExpectsResponse, out var directRequiresContext, out var resolvedSlot))
				{
					expectsResponse = directExpectsResponse;
					if (!directRequiresContext && resolvedSlot is not null)
					{
						slot = resolvedSlot;
						directLocalTypedEligible = directExpectsResponse;
						directLocalNoResponseEligible = !directExpectsResponse && resolvedSlot is CommandSlot;
					}
				}
				else
				{
					foreach (var iface in type.GetInterfaces())
					{
						if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IDispatchAction<>))
						{
							expectsResponse = true;
							break;
						}
					}
				}

				return new MessageDispatchInfo(
					canBypass,
					expectsResponse,
					isAction,
					isEvent,
					directLocalNoResponseEligible,
					directLocalTypedEligible,
					slot,
					() => state.RequiresLiveHandlerContext(type));
			},
			this);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[RequiresUnreferencedCode("Slot resolution uses reflection-based dispatch plan resolution.")]
	[RequiresDynamicCode("Slot resolution uses reflection-based dispatch plan resolution.")]
	private bool TryGetDirectLocalSlot(Type messageType, out bool expectsResponse, out bool requiresContext, out HandlerSlot? slot)
	{
		if (localMessageBus is null)
		{
			expectsResponse = false;
			requiresContext = false;
			slot = null;
			return false;
		}

		return localMessageBus.TryGetDirectLocalSlot(messageType, out expectsResponse, out requiresContext, out slot);
	}

	/// <summary>
	/// Cached per-type dispatch metadata computed once and reused for all subsequent dispatches.
	/// Eliminates multiple dictionary lookups and type checks on the hot path.
	/// </summary>
	private readonly struct MessageDispatchInfo(
		bool canBypassMiddleware,
		bool expectsResponse,
		bool isAction,
		bool isEvent,
		bool directLocalNoResponseEligible,
		bool directLocalTypedEligible,
		HandlerSlot? slot,
		Func<bool> requiresLiveContext)
	{
		/// <summary>
		/// Gets the slot the direct-local path runs for the action, or <see langword="null" /> when the action is not
		/// eligible for the direct-local path with no caller context.
		/// </summary>
		public HandlerSlot? Slot { get; } = slot;

		/// <summary>Gets a value indicating whether middleware can be bypassed for this message type.</summary>
		public bool CanBypassMiddleware { get; } = canBypassMiddleware;

		/// <summary>Gets a value indicating whether this message type expects a typed response.</summary>
		public bool ExpectsResponse { get; } = expectsResponse;

		/// <summary>Gets a value indicating whether this message type implements <see cref="IDispatchAction"/>.</summary>
		public bool IsAction { get; } = isAction;

		/// <summary>Gets a value indicating whether this message type implements <see cref="IDispatchEvent"/>.</summary>
		public bool IsEvent { get; } = isEvent;

		/// <summary>
		/// Gets a value indicating whether the message type can use the pre-validated direct-local no-response path.
		/// </summary>
		public bool DirectLocalNoResponseEligible => directLocalNoResponseEligible && !requiresLiveContext();

		/// <summary>
		/// Gets a value indicating whether the message type can use the pre-validated direct-local typed path.
		/// </summary>
		public bool DirectLocalTypedEligible => directLocalTypedEligible && !requiresLiveContext();
	}

	/// <summary>
	/// Checks whether the context originates from a transport adapter (inbound message).
	/// For MessageContext, uses TryGetItemFast to avoid allocating the Items dictionary.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool HasTransportOrigin(IMessageContext context)
	{
		// PERF-T2: For MessageContext, TryGetItemFast checks _items directly without allocation.
		// Fresh outbound contexts have _items == null, so this returns false in ~1ns.
		if (context is MessageContext mc)
		{
			return mc.TryGetItemFast(Transport.TransportContextProvider.TransportBindingNameProperty, out _);
		}

		// For non-MessageContext implementations, fall back to property check.
		// This triggers Items dictionary allocation, but non-MessageContext is rare.
		return context.Items.ContainsKey(Transport.TransportContextProvider.TransportBindingNameProperty);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsLocalRoute(IMessageContext context)
	{
		var endpoints = RoutingDecisionAccessor.GetRoutingDecisionFast(context)?.Endpoints;
		if (endpoints is not { Count: > 0 })
		{
			return true;
		}

		return endpoints.Count == 1 && string.Equals(endpoints[0], LocalBusName, StringComparison.OrdinalIgnoreCase);
	}

	private static bool ShouldReturnCancelledResult(IMessageContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		if (context is MessageContext messageContext)
		{
			if (messageContext.TryGetItemFast(ReturnCancelledResultContextKey, out var value))
			{
				return value is bool fastFlag
					? fastFlag
					: context.GetItem(ReturnCancelledResultContextKey, false);
			}

			return false;
		}

		return context.GetItem(ReturnCancelledResultContextKey, false);
	}

	/// <summary>
	/// Refuses a dispatch on the context the calling flow is already being dispatched with. A context carries
	/// one dispatch at a time: running a second one on it would overwrite the message the first is handling.
	/// The calling flow's dispatch is known only through the ambient context, so this refusal is in force only
	/// on a host that registered the accessor; elsewhere one dispatch per context is the caller's obligation.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void ThrowIfContextIsInUse(IMessageContext context)
	{
		if (ReferenceEquals(MessageContextHolder.Current, context))
		{
			ThrowContextIsInUse();
		}
	}

	[System.Diagnostics.CodeAnalysis.DoesNotReturn]
	private static void ThrowContextIsInUse() =>
		throw new InvalidOperationException(
			"A dispatch is already running on this message context. To dispatch a follow-up message from a handler, " +
			"pass context.CreateChildContext(), which makes the new message a child of the current one.");

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private object? PushAmbientContext(IMessageContext context) =>
		_publishAmbientContext ? MessageContextHolder.Publish(context) : null;

	// Restores the value the flow held, never a context turned back into a value: see MessageContextHolder.Publish.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void PopAmbientContext(object? previous)
	{
		if (_publishAmbientContext)
		{
			MessageContextHolder.Restore(previous);
		}
	}


	/// <summary>
	/// Dispatches a document to a streaming handler and returns the output stream.
	/// </summary>
	/// <typeparam name="TDocument">Type of document being dispatched.</typeparam>
	/// <typeparam name="TOutput">Type of output items produced by the handler.</typeparam>
	/// <param name="document">The document to process.</param>
	/// <param name="context">Context for the dispatch operation.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>An asynchronous stream of output items.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the dispatcher is not configured or when no handler is registered.
	/// </exception>
	public async IAsyncEnumerable<TOutput> DispatchStreamingAsync<TDocument, TOutput>(
		TDocument document,
		IMessageContext context,
		[EnumeratorCancellation] CancellationToken cancellationToken)
		where TDocument : IDispatchDocument
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(context);
		ThrowIfContextIsInUse(context);

		if (serviceProvider == null)
		{
			throw new InvalidOperationException(Resources.Dispatcher_NotConfigured);
		}

		// surface (loudly, once) any pipeline middleware this streaming path bypasses.
		StreamingBypassGuard.CheckBypass(nameof(DispatchStreamingAsync));

		// Resolve the streaming handler from DI
		var handler = serviceProvider.GetService<IStreamingDocumentHandler<TDocument, TOutput>>()
					  ?? throw new InvalidOperationException(
						  string.Format(
							  CultureInfo.CurrentCulture,
							  Resources.Dispatcher_HandlerNotFoundFormat,
							  typeof(IStreamingDocumentHandler<TDocument, TOutput>).Name));

		// Set ambient context
		var previous = PushAmbientContext(context);

		try
		{
			// PERF-6: Use lazy generation for CorrelationId and CausationId.
			if (context is MessageContext streamMc)
			{
				streamMc.MarkForLazyCorrelation();
				streamMc.MarkForLazyCausation();
			}
			else
			{
				context.CorrelationId ??= Uuid7Extensions.GenerateGuid().ToString();
				context.CausationId ??= context.CorrelationId;
			}

			// Use cached type name
			var documentType = document.GetType();
			context.SetMessageType(MessageTypeCache.GetTypeName(documentType));

			// Stream results from handler
			await foreach (var item in handler.HandleAsync(document, context, cancellationToken)
							   .WithCancellation(cancellationToken)
							   .ConfigureAwait(false))
			{
				yield return item;

				// The runtime restores the caller's execution context each time an iterator hands back an
				// item, so the publication made before the loop is gone when the handler resumes. Publish
				// again, or a context-free dispatch the handler makes after its first item starts a root.
				_ = PushAmbientContext(context);
			}
		}
		finally
		{
			// Restore previous context
			PopAmbientContext(previous);
		}
	}

	/// <summary>
	/// Dispatches a stream of documents to a consumer handler.
	/// </summary>
	/// <typeparam name="TDocument">Type of documents in the stream.</typeparam>
	/// <param name="documents">The stream of documents to process.</param>
	/// <param name="context">Context for the dispatch operation.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>A task that completes when the stream has been fully processed.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the dispatcher is not configured or when no handler is registered.
	/// </exception>
	public async Task DispatchStreamAsync<TDocument>(
		IAsyncEnumerable<TDocument> documents,
		IMessageContext context,
		CancellationToken cancellationToken)
		where TDocument : IDispatchDocument
	{
		ArgumentNullException.ThrowIfNull(documents);
		ArgumentNullException.ThrowIfNull(context);
		ThrowIfContextIsInUse(context);

		if (serviceProvider == null)
		{
			throw new InvalidOperationException(Resources.Dispatcher_NotConfigured);
		}

		// surface (loudly, once) any pipeline middleware this streaming path bypasses.
		StreamingBypassGuard.CheckBypass(nameof(DispatchStreamAsync));

		// Resolve the stream consumer handler from DI
		var handler = serviceProvider.GetService<IStreamConsumerHandler<TDocument>>()
					  ?? throw new InvalidOperationException(
						  string.Format(
							  CultureInfo.CurrentCulture,
							  Resources.Dispatcher_HandlerNotFoundFormat,
							  typeof(IStreamConsumerHandler<TDocument>).Name));

		// Set ambient context
		var previous = PushAmbientContext(context);

		try
		{
			// PERF-6: Use lazy generation for CorrelationId and CausationId.
			if (context is MessageContext streamMc)
			{
				streamMc.MarkForLazyCorrelation();
				streamMc.MarkForLazyCausation();
			}
			else
			{
				context.CorrelationId ??= Uuid7Extensions.GenerateGuid().ToString();
				context.CausationId ??= context.CorrelationId;
			}

			// Delegate to handler - it controls consumption rate
			await handler.HandleAsync(documents, context, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// Restore previous context
			PopAmbientContext(previous);
		}
	}

	/// <summary>
	/// Dispatches an input stream through a transform handler and returns the output stream.
	/// </summary>
	/// <typeparam name="TInput">Type of input documents in the stream.</typeparam>
	/// <typeparam name="TOutput">Type of output items produced by the transformation.</typeparam>
	/// <param name="input">The input stream of documents to transform.</param>
	/// <param name="context">Context for the dispatch operation.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>An asynchronous stream of transformed output items.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the dispatcher is not configured or when no handler is registered.
	/// </exception>
	public async IAsyncEnumerable<TOutput> DispatchTransformStreamAsync<TInput, TOutput>(
		IAsyncEnumerable<TInput> input,
		IMessageContext context,
		[EnumeratorCancellation] CancellationToken cancellationToken)
		where TInput : IDispatchDocument
	{
		ArgumentNullException.ThrowIfNull(input);
		ArgumentNullException.ThrowIfNull(context);
		ThrowIfContextIsInUse(context);

		if (serviceProvider == null)
		{
			throw new InvalidOperationException(Resources.Dispatcher_NotConfigured);
		}

		// surface (loudly, once) any pipeline middleware this streaming path bypasses.
		StreamingBypassGuard.CheckBypass(nameof(DispatchTransformStreamAsync));

		// Resolve the transform handler from DI
		var handler = serviceProvider.GetService<IStreamTransformHandler<TInput, TOutput>>()
					  ?? throw new InvalidOperationException(
						  string.Format(
							  CultureInfo.CurrentCulture,
							  Resources.Dispatcher_HandlerNotFoundFormat,
							  typeof(IStreamTransformHandler<TInput, TOutput>).Name));

		// Set ambient context
		var previous = PushAmbientContext(context);

		try
		{
			// PERF-6: Use lazy generation for CorrelationId and CausationId.
			if (context is MessageContext streamMc)
			{
				streamMc.MarkForLazyCorrelation();
				streamMc.MarkForLazyCausation();
			}
			else
			{
				context.CorrelationId ??= Uuid7Extensions.GenerateGuid().ToString();
				context.CausationId ??= context.CorrelationId;
			}

			// Stream transformed results from handler
			await foreach (var item in handler.HandleAsync(input, context, cancellationToken)
							   .WithCancellation(cancellationToken)
							   .ConfigureAwait(false))
			{
				yield return item;

				// The runtime restores the caller's execution context each time an iterator hands back an
				// item, so the publication made before the loop is gone when the handler resumes. Publish
				// again, or a context-free dispatch the handler makes after its first item starts a root.
				_ = PushAmbientContext(context);
			}
		}
		finally
		{
			// Restore previous context
			PopAmbientContext(previous);
		}
	}

	/// <summary>
	/// Dispatches a document to a progress-reporting handler.
	/// </summary>
	/// <typeparam name="TDocument">Type of document being dispatched.</typeparam>
	/// <param name="document">The document to process.</param>
	/// <param name="context">Context for the dispatch operation.</param>
	/// <param name="progress">The progress reporter for status updates.</param>
	/// <param name="cancellationToken">Token used to cancel the operation.</param>
	/// <returns>A task that completes when the document has been fully processed.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the dispatcher is not configured or when no handler is registered.
	/// </exception>
	public async Task DispatchWithProgressAsync<TDocument>(
		TDocument document,
		IMessageContext context,
		IProgress<DocumentProgress> progress,
		CancellationToken cancellationToken)
		where TDocument : IDispatchDocument
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(context);
		ThrowIfContextIsInUse(context);
		ArgumentNullException.ThrowIfNull(progress);

		if (serviceProvider == null)
		{
			throw new InvalidOperationException(Resources.Dispatcher_NotConfigured);
		}

		// surface (loudly, once) any pipeline middleware this streaming path bypasses.
		StreamingBypassGuard.CheckBypass(nameof(DispatchWithProgressAsync));

		// Resolve the progress handler from DI
		var handler = serviceProvider.GetService<IProgressDocumentHandler<TDocument>>()
					  ?? throw new InvalidOperationException(
						  string.Format(
							  CultureInfo.CurrentCulture,
							  Resources.Dispatcher_HandlerNotFoundFormat,
							  typeof(IProgressDocumentHandler<TDocument>).Name));

		// Set ambient context
		var previous = PushAmbientContext(context);

		try
		{
			// PERF-6: Use lazy generation for CorrelationId and CausationId.
			if (context is MessageContext streamMc)
			{
				streamMc.MarkForLazyCorrelation();
				streamMc.MarkForLazyCausation();
			}
			else
			{
				context.CorrelationId ??= Uuid7Extensions.GenerateGuid().ToString();
				context.CausationId ??= context.CorrelationId;
			}

			// Use cached type name
			var documentType = document.GetType();
			context.SetMessageType(MessageTypeCache.GetTypeName(documentType));

			// Delegate to handler with progress reporter
			await handler.HandleAsync(document, progress, context, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// Restore previous context
			PopAmbientContext(previous);
		}
	}
}

// Simple implementation of IMessageResult
