// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Exceptions;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Messaging;

/// <summary>
/// Provides an in-memory message bus implementation for handling commands, events, and documents within the same process.
/// </summary>
/// <param name="provider"> Service provider for dependency resolution and handler instantiation. </param>
/// <param name="registry"> Registry containing information about registered message handlers. </param>
/// <param name="activator"> Service responsible for creating instances of message handlers. </param>
/// <param name="invoker"> Service responsible for invoking handler methods with appropriate parameters. </param>
/// <param name="logger"> Logger for capturing message bus operations and diagnostics. </param>
[SuppressMessage(
	"Design",
	"CA1506:AvoidExcessiveClassCoupling",
	Justification = "The local bus is the single seam every message kind, handler shape and diagnostic surface passes through.")]
internal sealed partial class LocalMessageBus(
	IServiceProvider provider,
	IHandlerRegistry registry,
	IHandlerActivator activator,
	IHandlerInvoker invoker,
	ILogger<LocalMessageBus> logger) : IMessageBus
{

	// Null unless the host registered message upcasting, so a host without it pays one field test per dispatch.
	private readonly IUpcastingPipeline? _upcasting =
		provider.GetService(typeof(IUpcastingPipeline)) as IUpcastingPipeline;

	// Internal concrete-typed access for performance: avoids IHandlerRegistryEntry → HandlerRegistryEntry casts
	private readonly HandlerRegistry? _concreteRegistry = registry as HandlerRegistry;

	private readonly FrozenDictionary<Type, HandlerRegistryEntry> _frozenHandlerEntryMap =
		InitializeFrozenHandlerEntryMap(registry);

	private readonly ConcurrentDictionary<Type, HandlerRegistryEntry> _handlerEntryCache = new();

	// The one dispatch entry per message type: an action's slot or an event's ordered invokers. Built once on first
	// use for every type the registry names; a type it does not name (a derived event with only base-type handlers)
	// gets its slot on first use in the current epoch's late-slot table.
	private SlotTable? _slotTable;
	private readonly Lock _slotTableGate = new();
	private readonly bool _validatedInvocationMetadata = ValidateInvocationMetadata(registry, invoker);

	private static bool ValidateInvocationMetadata(IHandlerRegistry handlers, IHandlerInvoker actualInvoker)
	{
		if (actualInvoker is HandlerInvoker or HandlerInvokerAot)
		{
			foreach (var entry in GetConcreteEntries(handlers))
			{
				_ = HandlerInvokerRegistry.GetRequiredCell(entry);
			}
		}
		return true;
	}

	private sealed class SlotTable(long epoch, FrozenDictionary<Type, DispatchSlot> entries)
	{
		internal long Epoch { get; } = epoch;
		internal FrozenDictionary<Type, DispatchSlot> Entries { get; } = entries;
		internal ConcurrentDictionary<Type, DispatchSlot?> Late { get; } = new();
	}

	// Read once: a container with no dispatch behaviour pays one field test per typed handler call and nothing else.
	private readonly DispatchBehaviorRegistration[] _behaviors =
		(provider.GetService(typeof(IEnumerable<DispatchBehaviorRegistration>)) as IEnumerable<DispatchBehaviorRegistration>)?.ToArray() ?? [];

	private readonly ConcurrentDictionary<Type, bool> _selfRegisteredHandlerCache = new();
	private readonly ConcurrentDictionary<Type, bool> _singletonNoContextEligibilityCache = new();
	private readonly ConcurrentDictionary<Type, object> _singletonNoContextHandlerCache = new();
	private readonly ConcurrentDictionary<Type, bool> _parameterlessStatelessPromotionEligibilityCache = new();
	private readonly ConcurrentDictionary<Type, NoContextActivationPlan> _noContextActivationPlanCache = new();
	private readonly ConcurrentDictionary<Type, ContextActivationPlan> _contextActivationPlanCache = new();
	private readonly ConcurrentDictionary<Type, Func<object>> _noContextResolverCache = new();
	private readonly ConcurrentDictionary<Type, Func<IMessageContext, IServiceProvider, object>> _contextResolverCache = new();

	private readonly IServiceProviderIsService? _serviceProviderIsService =
		provider.GetService(typeof(IServiceProviderIsService)) as IServiceProviderIsService;



	// Scope-correct handler resolution (eliminates the captive-dependency failure where a singleton
	// message bus resolves a scoped handler from the root container). The lifetime decision and scope
	// acquisition live in a dedicated collaborator; the bus keeps only a hot-path verdict cache keyed by
	// message type so the root-resolvable path (transient/singleton handlers) pays no dictionary lookup.
	// Single-handler messages (actions, documents) cache a bool verdict; an event caches the first handler
	// type that requires a scope (the aggregate OR verdict, plus an honest diagnostic anchor) or null.
	private readonly HandlerScopeResolver _scopeResolver = new(provider);
	private readonly ConcurrentDictionary<Type, bool> _messageRequiresScopeCache = new();
	private readonly ConcurrentDictionary<Type, Type?> _eventScopeAnchorCache = new();

	private readonly IValueTaskHandlerInvoker? _valueTaskInvoker = invoker as IValueTaskHandlerInvoker;

	// Event handlers share the dispatch's scope, so they run one after another unless the consumer opts in.
	private readonly bool _runEventHandlersConcurrently =
		(provider.GetService(typeof(IOptions<DispatchOptions>)) as IOptions<DispatchOptions>)?.Value?.Features.RunEventHandlersConcurrently ?? false;

	internal delegate ValueTask DirectActionNoResponseAsyncInvoker(
		LocalMessageBus bus,
		InvocationRecord registration,
		IDispatchAction action,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken);

	internal delegate ValueTask<object?> DirectActionWithResponseAsyncInvoker(
		LocalMessageBus bus,
		InvocationRecord registration,
		IDispatchAction action,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken);

	internal delegate ValueTask EventHandlerAsyncInvoker(
		LocalMessageBus bus,
		InvocationRecord registration,
		IDispatchEvent evt,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken);

	private static readonly IMessageContext NoContextActivationContext = new MessageContext();

	/// <summary>
	/// Proves absence only for the standard registry without transformations or dispatch behaviors.
	/// This query does not construct a slot, resolve a handler, or consult an invoker cache.
	/// </summary>
	internal bool CanProveUnhandled(Type messageType, bool isEvent) =>
		_concreteRegistry is not null && _upcasting is null && _behaviors.Length == 0
		&& !_concreteRegistry.HasHandlerForAdmission(messageType, isEvent);

	/// <summary>
	/// Sends a command or action message to its registered handler for processing.
	/// </summary>
	/// <param name="action"> The action/command message to send for processing. </param>
	/// <param name="context"> The message context containing routing, correlation, and processing information. </param>
	/// <param name="cancellationToken"> Cancellation token to monitor for cancellation requests. </param>
	/// <returns> The handler's response, or <see langword="null" /> for an action with none. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="action" /> or <paramref name="context" /> is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when no handler is registered for the action type. </exception>
	public ValueTask<object?> SendAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);
		if (IsCacheHit(context) && StagedCacheHit.GetResult(context) is { } staged)
		{
			return new(staged);
		}
		return SendExecution(action, context, cancellationToken).Pending;
	}

	internal InvocationExecution SendExecution(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken, Type? expectedResponseType = null)
	{
		if (_upcasting is not null)
		{
			action = (IDispatchAction)UpcastToCurrentVersion(action, context);
		}
		var messageType = action.GetType();
		var slot = GetSlot(messageType) ?? throw CreateMissingHandlerException(messageType);
		var registration = slot.Capture(this);
		if (expectedResponseType is not null)
		{
			ValidateResponse(registration, expectedResponseType);
		}
		if (TryGetCachedDirectResult(context, slot.ExpectsResponse, out var cached))
		{
			return new InvocationExecution(registration, new ValueTask<object?>(cached));
		}
		var pending = RequiresScope(messageType)
			? InvokeScopedObjectAsync(slot, registration, action, context, context, cancellationToken)
			: slot.InvokeObject(this, registration, action, context, context, cancellationToken);
		return new InvocationExecution(registration, pending);
	}

	internal static void ValidateResponse(InvocationRecord registration, Type expectedResponseType)
	{
		if (registration.Results.ResponseType != expectedResponseType)
		{
			throw new InvalidOperationException($"The captured invocation declares {registration.Results.ResponseType}, not {expectedResponseType}.");
		}
	}

	/// <summary>
	/// Publishes an event message to all registered handlers and awaits their completion.
	/// </summary>
	/// <param name="evt"> The event message to publish to registered handlers. </param>
	/// <param name="context"> The message context containing routing, correlation, and processing information. </param>
	/// <param name="cancellationToken"> Cancellation token to monitor for cancellation requests. </param>
	/// <returns> A task that represents the asynchronous publish operation. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="evt" /> or <paramref name="context" /> is null. </exception>
	/// <remarks>
	/// <para>
	/// <strong>Scope sharing.</strong> All handlers for a single published event observe the <em>same</em>
	/// scoped service instances. When at least one handler for the event must be resolved from a
	/// dependency-injection scope, exactly one scope is used for the whole fan-out — the caller's request
	/// scope when the dispatch carries one, otherwise the ambient scope, otherwise one scope created for the
	/// event and disposed once every handler has completed. When no handler needs a scope, none is opened.
	/// </para>
	/// <para>
	/// <strong>Faults are isolated; state is not.</strong> These are different properties and they must not
	/// be conflated. Every handler is started even if an earlier one throws, and the failures are aggregated,
	/// so one handler's fault never abandons the others. The scoped instances, however, are shared: a handler
	/// that faults after leaving a scoped service in a broken state (an aborted transaction, a
	/// change-tracking context poisoned by a failed save) can expose that state to sibling handlers whose
	/// asynchronous work overlaps. A handler that must not inherit a sibling's partial work should either take
	/// its dependency as a factory it resolves per invocation, or be dispatched as its own message.
	/// </para>
	/// </remarks>
	internal Task PublishEventAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(context);

		if (_upcasting is not null)
		{
			evt = (IDispatchEvent)UpcastToCurrentVersion(evt, context);
		}

		var messageType = evt.GetType();
		var plans = GetEventSlot(messageType)?.Plans ?? [];

		if (plans.Length == 0)
		{
			LogNoHandlersRegisteredForEvent(messageType.Name);

			// An event published in-process with no subscriber is a success. One that ARRIVED from a transport
			// and has no handler is not: reporting success lets the receiver acknowledge, and so delete, a
			// message nothing handled. The direction is read only here, so a handled event never pays for it.
			return context.GetMessageDirection() == MessageDirection.Inbound
				? UnhandledReceivedEvent
				: Task.CompletedTask;
		}

		var registrations = ArrayPool<InvocationRecord>.Shared.Rent(plans.Length);
		try
		{
			for (var index = 0; index < plans.Length; index++)
			{
				registrations[index] = CaptureRegistration(plans[index].Entry, plans[index].Cell);
			}
		}
		catch
		{
			ArrayPool<InvocationRecord>.Shared.Return(registrations, clearArray: true);
			throw;
		}
		return PublishCapturedEventAsync(messageType, evt, plans, registrations, context, cancellationToken);
	}

	/// <summary>
	/// Returns <paramref name="message"/> at the latest version an upcaster is registered for, or as it is when
	/// it is not versioned, already current, or has no registered path.
	/// </summary>
	/// <remarks>
	/// Done here, where the handler is chosen, and not where a message is received: everything upstream of the
	/// bus -- the inbox's deduplication key and attempt count among it -- has by then identified the message as
	/// it arrived, so deploying a new version does not change the identity of a message already in flight. An
	/// upcaster that throws fails the dispatch like a handler that throws.
	/// </remarks>
	private IDispatchMessage UpcastToCurrentVersion(IDispatchMessage message, IMessageContext context)
	{
		if (message is not IVersionedMessage versioned)
		{
			return message;
		}

		var latestVersion = _upcasting!.GetLatestVersion(versioned.MessageType);
		if (latestVersion <= 0 || versioned.Version >= latestVersion)
		{
			return message;
		}

		var upcasted = _upcasting.Upcast(message);

		// The same keys the bus decorator records, so observability reads one shape whichever applied.
		context.Items["Dispatch:OriginalMessageType"] = message.GetType();
		context.Items["Dispatch:UpcastedMessageType"] = upcasted.GetType();
		context.Items["Dispatch:OriginalVersion"] = versioned.Version;
		context.Items["Dispatch:UpcastedVersion"] = latestVersion;
		return upcasted;
	}

	/// <summary>
	/// What <see cref="PublishEventAsync"/> returns, by reference, for a received event no handler is registered
	/// for. It is a completed task, so a caller that does not look for it sees what it saw before.
	/// </summary>
	internal static readonly Task UnhandledReceivedEvent = Task.FromResult(MessageDisposition.Unhandled);

	/// <summary>The result reported for <see cref="UnhandledReceivedEvent"/>.</summary>
	internal static readonly IMessageResult UnhandledReceivedEventResult = new BasicMessageResult(
		succeeded: false,
		errorMessage: "No handler is registered for the received event.",
		disposition: MessageDisposition.Unhandled);

	private async Task PublishCapturedEventAsync(Type messageType, IDispatchEvent evt, EventDispatchPlan[] plans,
		InvocationRecord[] registrations, IMessageContext context, CancellationToken cancellationToken)
	{
		try
		{
			await PublishEventCoreAsync(messageType, evt, plans, registrations, context, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			ArrayPool<InvocationRecord>.Shared.Return(registrations, clearArray: true);
		}
	}

	private async Task PublishEventCoreAsync(
		Type messageType,
		IDispatchEvent evt,
		EventDispatchPlan[] plans,
		InvocationRecord[] registrations,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		// ONE scope per published event, opened only when at least one handler requires one and shared by
		// every handler for that event -- not one scope per handler. The resolver's precedence decides where
		// it comes from (caller-supplied scope, then ambient, then freshly created); the first two are
		// borrowed and cannot be subdivided per handler, so a per-handler rule would mean different
		// unit-of-work semantics per host.
		var scopeAnchor = GetEventScopeAnchor(messageType, plans);
		if (scopeAnchor is not null)
		{
			await PublishInScopeAsync(scopeAnchor, messageType, evt, plans, registrations, context, cancellationToken).ConfigureAwait(false);
			return;
		}

		await PublishToPlansAsync(messageType, evt, plans, registrations, context, scopeOpen: false, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Runs the whole fan-out inside a single scope. The scope is acquired once for the event and released
	/// only after every handler has completed: <see cref="PublishToPlansAsync"/> awaits all invocations
	/// before returning, so disposal cannot race a handler that did not complete synchronously.
	/// </summary>
	private async ValueTask PublishInScopeAsync(
		Type scopeAnchor,
		Type messageType,
		IDispatchEvent evt,
		EventDispatchPlan[] plans,
		InvocationRecord[] registrations,
		IMessageContext context,
		CancellationToken cancellationToken)
		=> _ = await _scopeResolver.RunAsync(
			scopeAnchor,
			PreferredScope(context),
			new PublishScopeState(this, messageType, evt, plans, registrations, context, cancellationToken),
			// static: the state above carries everything the body needs, so no closure object and no
			// per-dispatch delegate is allocated on this path.
			static async (scopedProvider, s) =>
			{
				// Rebind the caller's context to the resolved scope for the duration of the fan-out (and
				// restore it after) so every handler resolves from that scope and sees a RequestServices
				// matching where it was resolved -- without discarding the context's correlation, items or
				// features, which a substitute context would lose.
				var previous = s.Context.RequestServices;
				s.Context.RequestServices = scopedProvider;
				try
				{
					await s.Bus.PublishToPlansAsync(
						s.MessageType, s.Event, s.Plans, s.Registrations, s.Context, scopeOpen: true, s.CancellationToken)
						.ConfigureAwait(false);
				}
				finally
				{
					s.Context.RequestServices = previous;
				}

				return (object?)null;
			}).ConfigureAwait(false);

	/// <summary>
	/// State handed to the scoped fan-out body so it can be a non-capturing <see langword="static"/> lambda.
	/// </summary>
	private readonly record struct PublishScopeState(
		LocalMessageBus Bus,
		Type MessageType,
		IDispatchEvent Event,
		EventDispatchPlan[] Plans,
		InvocationRecord[] Registrations,
		IMessageContext Context,
		CancellationToken CancellationToken);

	/// <summary>
	/// Invokes every dispatch plan for the event. When <paramref name="scopeOpen"/> is set, a scope is
	/// already held for this event and the handlers that require one are given the (scope-bound) context so
	/// they resolve from it; handlers that do not require a scope keep their existing no-context resolution
	/// path, so a shared scope never costs them their singleton/no-context bypass.
	/// </summary>
	private async ValueTask PublishToPlansAsync(
		Type messageType,
		IDispatchEvent evt,
		EventDispatchPlan[] plans,
		InvocationRecord[] registrations,
		IMessageContext context,
		bool scopeOpen,
		CancellationToken cancellationToken)
	{
		if (plans.Length == 1)
		{
			var singlePlan = plans[0];
			var singleInvocation = singlePlan.Invoke(
				this,
				registrations[0],
				evt,
				ResolvePlanContext(singlePlan, registrations[0], context, scopeOpen),
				context,
				cancellationToken);
			// A source may complete after the typed adapter observed Pending. Completion does not
			// transfer consumption ownership: consume the returned task even when it is now ready.
			await singleInvocation.ConfigureAwait(false);

			return;
		}

		if (!_runEventHandlersConcurrently)
		{
			await PublishSequentiallyAsync(messageType, evt, plans, registrations, context, scopeOpen, cancellationToken).ConfigureAwait(false);
			return;
		}

		// Fan-out with fault isolation: start EVERY handler, await ALL of them, and aggregate faults.
		// One handler's failure must not abandon the others -- IEventHandler fault-independence is part of
		// the IMessageBus event contract. A single fault is rethrown directly, regardless of handler count;
		// multiple faults surface together as an AggregateException.
		var invocations = ArrayPool<ValueTask>.Shared.Rent(plans.Length);
		List<Exception>? faults = null;
		try
		{
			for (var i = 0; i < plans.Length; i++)
			{
				var plan = plans[i];
				try
				{
					var invocation = plan.Invoke(
						this,
						registrations[i],
						evt,
						ResolvePlanContext(plan, registrations[i], context, scopeOpen),
						context,
						cancellationToken);
					invocations[i] = invocation;
				}
#pragma warning disable CA1031 // Fault-independence: isolate a synchronously-throwing handler; rethrown aggregated below.
				catch (Exception ex)
				{
					// A handler that throws synchronously must not prevent the remaining handlers from running.
					invocations[i] = ValueTask.CompletedTask;
					(faults ??= []).Add(ex);
				}
#pragma warning restore CA1031
			}

			for (var i = 0; i < plans.Length; i++)
			{
				try
				{
					await invocations[i].ConfigureAwait(false);
				}
#pragma warning disable CA1031 // Fault-independence: collect each handler fault; rethrown aggregated below.
				catch (Exception ex)
				{
					(faults ??= []).Add(ex);
				}
#pragma warning restore CA1031
			}
		}
		finally
		{
			Array.Clear(invocations, 0, plans.Length);
			ArrayPool<ValueTask>.Shared.Return(invocations, clearArray: false);
		}

		ThrowFaults(messageType, faults);
	}

	/// <summary>
	/// Runs each handler to completion before starting the next, so handlers sharing the dispatch's scope never
	/// use a scoped service concurrently. Fault handling is the concurrent path's: every handler runs, and the
	/// faults are surfaced by <see cref="ThrowFaults"/>.
	/// </summary>
	private async ValueTask PublishSequentiallyAsync(
		Type messageType,
		IDispatchEvent evt,
		EventDispatchPlan[] plans,
		InvocationRecord[] registrations,
		IMessageContext context,
		bool scopeOpen,
		CancellationToken cancellationToken)
	{
		List<Exception>? faults = null;
		for (var i = 0; i < plans.Length; i++)
		{
			var plan = plans[i];
			try
			{
				var invocation = plan.Invoke(this, registrations[i], evt, ResolvePlanContext(plan, registrations[i], context, scopeOpen), context, cancellationToken);
				await invocation.ConfigureAwait(false);
			}
#pragma warning disable CA1031 // Fault-independence: collect each handler fault; rethrown aggregated below.
			catch (Exception ex)
			{
				(faults ??= []).Add(ex);
			}
#pragma warning restore CA1031
		}

		ThrowFaults(messageType, faults);
	}

	private static void ThrowFaults(Type messageType, List<Exception>? faults)
	{
		if (faults is not null)
		{
			// A single fault surfaces as itself, not wrapped: the number of registered handlers must not
			// change which exception type a consumer sees, or an exception handler / mapper registered for
			// the domain exception stops matching the moment a second handler is registered. Only a genuine
			// multi-fault fan-out aggregates. (Same unwrap rule as Task.GetAwaiter().GetResult().)
			if (faults.Count == 1)
			{
				ExceptionDispatchInfo.Capture(faults[0]).Throw();
			}

			throw new AggregateException(
				$"One or more handlers failed while publishing event '{messageType.Name}'.",
				faults);
		}
	}

	/// <summary>
	/// Sends a document message to its registered handler for processing.
	/// </summary>
	/// <param name="doc"> The document message to send for processing. </param>
	/// <param name="context"> The message context containing routing, correlation, and processing information. </param>
	/// <param name="cancellationToken"> Cancellation token to monitor for cancellation requests. </param>
	/// <returns> A task that represents the asynchronous document sending operation. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="doc" /> or <paramref name="context" /> is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when no handler is registered for the document type. </exception>
	public Task SendDocumentAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken) =>
		AwaitNoResponseAsync(SendDocumentExecution(doc, context, cancellationToken).Pending);

	internal InvocationExecution SendDocumentExecution(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(doc);
		ArgumentNullException.ThrowIfNull(context);
		var messageType = doc.GetType();
		if (!TryGetHandlerEntry(messageType, out var entry))
		{
			throw CreateMissingHandlerException(messageType);
		}
		var registration = CaptureRegistration(entry, GetInvocationCell(entry));
		var pending = RequiresScope(messageType)
			? InvokeInScopeAsync(entry, registration, doc, context, cancellationToken)
			: InvokeRecord(entry.HandlerType, registration, doc, context, context, cancellationToken);
		return new InvocationExecution(registration, pending);
	}

	/// <summary>
	/// Publishes an action message by delegating to the SendAsync method.
	/// </summary>
	/// <param name="action"> The action message to publish. </param>
	/// <param name="context"> The message context containing routing, correlation, and processing information. </param>
	/// <param name="cancellationToken"> Cancellation token to monitor for cancellation requests. </param>
	/// <returns> A success result carrying the handler's response, if it has one. </returns>
	public ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);
		var execution = SendExecution(action, context, cancellationToken);
		return execution.Pending.IsCompletedSuccessfully
			? new(FinalDispatchHandler.CreateCapturedResult(execution.Pending.Result, context, execution.Registration.Results))
			: AwaitResponseResultAsync(execution, context);

		static async ValueTask<IMessageResult> AwaitResponseResultAsync(InvocationExecution execution, IMessageContext context) =>
			FinalDispatchHandler.CreateCapturedResult(await execution.Pending.ConfigureAwait(false), context, execution.Registration.Results);
	}

	/// <summary>
	/// Publishes a document message by delegating to the SendDocumentAsync method.
	/// </summary>
	/// <param name="doc"> The document message to publish. </param>
	/// <param name="context"> The message context containing routing, correlation, and processing information. </param>
	/// <param name="cancellationToken"> Cancellation token to monitor for cancellation requests. </param>
	/// <returns> A success result once the handler has completed. </returns>
	public ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		var execution = SendDocumentExecution(doc, context, cancellationToken);
		return execution.Pending.IsCompletedSuccessfully
			? new(FinalDispatchHandler.CreateCapturedResult(execution.Pending.Result, context, execution.Registration.Results))
			: AwaitDocumentResultAsync(execution, context);

		static async ValueTask<IMessageResult> AwaitDocumentResultAsync(InvocationExecution execution, IMessageContext context) =>
			FinalDispatchHandler.CreateCapturedResult(await execution.Pending.ConfigureAwait(false), context, execution.Registration.Results);
	}

	/// <summary>
	/// Publishes an event message to all registered handlers; see <see cref="PublishEventAsync" />.
	/// </summary>
	/// <param name="evt"> The event message to publish to registered handlers. </param>
	/// <param name="context"> The message context containing routing, correlation, and processing information. </param>
	/// <param name="cancellationToken"> Cancellation token to monitor for cancellation requests. </param>
	/// <returns> A success result once every handler has completed. </returns>
	public ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		var published = PublishEventAsync(evt, context, cancellationToken);
		return ReferenceEquals(published, UnhandledReceivedEvent)
			? new ValueTask<IMessageResult>(UnhandledReceivedEventResult)
			: ToSuccessResult(published);
	}

	private static ValueTask<IMessageResult> ToSuccessResult(Task completion)
	{
		return completion.IsCompletedSuccessfully
			? new ValueTask<IMessageResult>(SimpleMessageResult.SuccessResult)
			: AwaitAsync(completion);

		static async ValueTask<IMessageResult> AwaitAsync(Task pending)
		{
			await pending.ConfigureAwait(false);
			return SimpleMessageResult.SuccessResult;
		}
	}

	/// <summary>
	/// Builds the exception thrown when a message reaches the local bus with no handler registered for it.
	/// </summary>
	/// <param name="messageType"> The message type that has no registered handler. </param>
	/// <returns> An exception naming the message type and the ways to register a handler for it. </returns>
	/// <remarks> Used where the action's result type is not known, so the message names both handler shapes. </remarks>
	internal static HandlerNotRegisteredException CreateMissingHandlerException(Type messageType)
	{
		if (typeof(IDispatchDocument).IsAssignableFrom(messageType))
		{
			return CreateMissingHandlerException("document", messageType, $"IDocumentHandler<{messageType.Name}>");
		}

		return CreateMissingHandlerException(
			"action",
			messageType,
			$"IActionHandler<{messageType.Name}> (IActionHandler<{messageType.Name}, TResult> when it returns a TResult)");
	}

	/// <summary>
	/// Builds the exception thrown when an action whose result type is known has no registered handler.
	/// </summary>
	/// <param name="actionType"> The action type that has no registered handler. </param>
	/// <param name="resultType"> The action's result type, or <see langword="null"/> when it returns none. </param>
	/// <returns> An exception naming the action type and the handler interface with the right arity. </returns>
	internal static HandlerNotRegisteredException CreateMissingHandlerException(Type actionType, Type? resultType) =>
		CreateMissingHandlerException(
			"action",
			actionType,
			resultType is null
				? $"IActionHandler<{actionType.Name}>"
				: $"IActionHandler<{actionType.Name}, {resultType.Name}>");

	// The generated registration leads: a handler missing at run time is most often one trimming removed from
	// under an assembly scan, so suggesting the scan first would point at the cause.
	private static HandlerNotRegisteredException CreateMissingHandlerException(string kind, Type messageType, string handlerInterface) =>
		new(
			$"No handler registered for {kind} '{messageType.FullName}'. " +
			"Register handlers with services.AddDispatch(d => d.AddDiscoveredHandlers()), the source-generated registration " +
			$"that works trimmed and ahead-of-time compiled, or register this one directly as services.AddTransient<{handlerInterface}, YourHandler>(). " +
			$"Assembly scanning, d.AddHandlersFromAssembly(typeof({messageType.Name}).Assembly), finds handlers only in an untrimmed application.");

	/// <summary>
	/// Determines whether a handler is registered for the supplied message type.
	/// </summary>
	/// <param name="messageType"> The message type to look up. </param>
	/// <returns> <see langword="true" /> when a handler is registered; otherwise <see langword="false" />. </returns>
	/// <remarks>
	/// Dispatch paths that convert handler failures into a failed result call this before invoking the bus, so that a missing
	/// registration — a configuration fault rather than a runtime outcome — is raised outside that conversion and reaches the caller.
	/// </remarks>
	internal bool HasHandlerFor(Type messageType) => TryGetHandlerEntry(messageType, out _);

	internal bool TryInvokeDirect(IDispatchAction action, IMessageContext context,
		CancellationToken cancellationToken, out ValueTask<object?> invocation)
	{
		if (!TryGetActionSlot(action.GetType(), out var slot))
		{
			invocation = default;
			return false;
		}
		var registration = slot.Capture(this);
		if (TryGetCachedDirectResult(context, slot.ExpectsResponse, out var cached))
		{
			invocation = new(cached);
			return true;
		}
		invocation = RequiresScope(action.GetType())
			? InvokeScopedObjectAsync(slot, registration, action, context, context, cancellationToken)
			: slot.InvokeObject(this, registration, action, context, context, cancellationToken);
		return true;
	}

	internal bool TryInvokeDirectNoResponse(IDispatchAction action, IMessageContext context,
		CancellationToken cancellationToken, out ValueTask invocation)
	{
		if (TryInvokeDirect(action, context, cancellationToken, out var pending))
		{
			invocation = AwaitNoResponseValueTaskAsync(pending);
			return true;
		}
		invocation = default;
		return false;
	}

	internal bool TryInvokeUltraLocal(IDispatchAction action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask<object?> invocation) =>
		TryInvokeUltraLocal(action, handlerContext, cancellationToken, out invocation, out _);

	internal bool TryInvokeUltraLocalTyped<TMessage, TResponse>(TMessage action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask<TResponse?> invocation, out bool requiresContext)
		where TMessage : IDispatchAction<TResponse>
	{
		if (!TryGetActionSlot(action.GetType(), out var slot))
		{
			requiresContext = false;
			invocation = default;
			return false;
		}
		requiresContext = slot.RequiresContext || RequiresScope(action.GetType());
		if (requiresContext || slot is not HandlerSlot<TResponse> typed)
		{
			invocation = default;
			return false;
		}
		var registration = slot.Capture(this);
		ValidateResponse(registration, typeof(TResponse));
		var pending = typed.Invoke(this, registration, action, null, handlerContext, cancellationToken);
		invocation = pending.IsCompletedSuccessfully ? new(pending.Result) : AwaitTypedResponseAsync(pending);
		return true;
	}

	internal bool TryInvokeUltraLocal(IDispatchAction action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask<object?> invocation, out bool requiresContext)
	{
		if (!TryGetActionSlot(action.GetType(), out var slot))
		{
			requiresContext = false;
			invocation = default;
			return false;
		}
		requiresContext = slot.RequiresContext || RequiresScope(action.GetType());
		if (requiresContext)
		{
			invocation = default;
			return false;
		}
		var registration = slot.Capture(this);
		invocation = slot.InvokeObject(this, registration, action, null, handlerContext, cancellationToken);
		return true;
	}

	internal bool TryInvokeUltraLocalNoResponse(IDispatchAction action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask invocation) =>
		TryInvokeUltraLocalNoResponse(action, handlerContext, cancellationToken, out invocation, out _);

	internal bool TryInvokeUltraLocalNoResponse(IDispatchAction action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask invocation, out bool requiresContext)
	{
		if (TryInvokeUltraLocal(action, handlerContext, cancellationToken, out var pending, out requiresContext))
		{
			invocation = AwaitNoResponseValueTaskAsync(pending);
			return true;
		}
		invocation = default;
		return false;
	}

	internal bool TryInvokeUltraLocalNoResponseFast(Type actionType, IDispatchAction action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask invocation) =>
		TryInvokeUltraLocalNoResponse(action, handlerContext, cancellationToken, out invocation);

	internal bool TryInvokeUltraLocalWithResponseFast(Type actionType, IDispatchAction action, IMessageContext handlerContext,
		CancellationToken cancellationToken, out ValueTask<object?> invocation) =>
		TryInvokeUltraLocal(action, handlerContext, cancellationToken, out invocation);

	/// <summary>
	/// Resolves the slot the direct-local path runs for an action type with no caller context: whether the action
	/// has a response, whether its handler needs a context (a scoped handler always does), and the slot.
	/// </summary>
	internal bool TryGetDirectLocalSlot(
		Type actionType,
		out bool expectsResponse,
		out bool requiresContext,
		out HandlerSlot? slot)
	{
		ArgumentNullException.ThrowIfNull(actionType);

		// A scoped handler resolves from the dispatch context's request scope, so it never takes the no-context path.
		if (RequiresScope(actionType) && TryGetHandlerEntry(actionType, out var scopedEntry))
		{
			expectsResponse = scopedEntry.ExpectsResponse;
			requiresContext = true;
			slot = null;
			return true;
		}

		if (TryGetActionSlot(actionType, out var plan))
		{
			expectsResponse = plan.ExpectsResponse;
			requiresContext = plan.RequiresContext;
			slot = requiresContext ? null : plan;
			return true;
		}

		expectsResponse = false;
		requiresContext = false;
		slot = null;
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryGetDirectActionDispatchMetadata(
		Type actionType,
		out bool expectsResponse,
		out bool requiresContext)
	{
		ArgumentNullException.ThrowIfNull(actionType);

		if (TryGetActionSlot(actionType, out var runtimePlan))
		{
			expectsResponse = runtimePlan.ExpectsResponse;
			requiresContext = runtimePlan.RequiresContext;
			return true;
		}

		expectsResponse = false;
		requiresContext = false;
		return false;
	}

	internal bool RequiresLiveHandlerContext(Type actionType) => ResolveRequiresContext(actionType, false);

	private bool ResolveRequiresContext(Type actionType, bool precompiledRequiresContext)
	{
		if (precompiledRequiresContext)
		{
			return true;
		}

		if (!TryGetHandlerEntry(actionType, out var entry))
		{
			return false;
		}

		return HandlerActivator.RequiresContextInjection(entry.HandlerType);
	}

	/// <summary>
	/// Gets the slot for an action type: from the slot table, or built on first use for a type it does not name.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryGetActionSlot(Type actionType, [NotNullWhen(true)] out HandlerSlot? slot)
	{
		slot = GetSlot(actionType);
		return slot is not null;
	}

	/// <summary>
	/// Every registered event handler whose event type <paramref name="eventType"/> is assignable to: handlers for
	/// the type itself, its base classes and its interfaces. Most-derived event types come first,
	/// then base classes before interfaces, then by full name. Resolved once per event type and cached by the callers.
	/// </summary>
	private static HandlerRegistryEntry[] ResolveEventHandlers(IReadOnlyList<HandlerRegistryEntry> entries, Type eventType)
	{
		List<HandlerRegistryEntry>? matched = null;
		for (var i = 0; i < entries.Count; i++)
		{
			var candidate = entries[i];
			if (candidate.MessageType.IsAssignableFrom(eventType) &&
				typeof(IDispatchEvent).IsAssignableFrom(candidate.MessageType))
			{
				(matched ??= []).Add(candidate);
			}
		}

		if (matched is null)
		{
			return [];
		}

		if (matched.Count == 1)
		{
			return [matched[0]];
		}

		// A type has strictly more matched supertypes than any of its own supertypes, so ordering by that count
		// (descending) puts the most-derived event types first. Ties are broken by base class before interface,
		// then by full name, so the order does not depend on how the registry enumerates. The insertion sort is
		// stable, so handlers for one event type keep the registry's order. Runs once per event type.
		var ordered = matched.ToArray();
		var rank = new int[ordered.Length];
		for (var i = 0; i < ordered.Length; i++)
		{
			for (var j = 0; j < ordered.Length; j++)
			{
				var other = ordered[j].MessageType;
				if (other != ordered[i].MessageType && other.IsAssignableFrom(ordered[i].MessageType))
				{
					rank[i]++;
				}
			}
		}

		for (var i = 1; i < ordered.Length; i++)
		{
			var entry = ordered[i];
			var entryRank = rank[i];
			var k = i - 1;
			while (k >= 0 && CompareEventHandlerOrder(entry.MessageType, entryRank, ordered[k].MessageType, rank[k]) < 0)
			{
				ordered[k + 1] = ordered[k];
				rank[k + 1] = rank[k];
				k--;
			}

			ordered[k + 1] = entry;
			rank[k + 1] = entryRank;
		}

		return ordered;
	}

	private static int CompareEventHandlerOrder(Type left, int leftRank, Type right, int rightRank)
	{
		if (leftRank != rightRank)
		{
			return rightRank.CompareTo(leftRank);
		}

		if (left == right)
		{
			return 0;
		}

		if (left.IsInterface != right.IsInterface)
		{
			return left.IsInterface ? 1 : -1;
		}

		return string.CompareOrdinal(left.FullName, right.FullName);
	}

	private EventDispatchPlan[] CreateEventDispatchPlans(HandlerRegistryEntry[] handlers)
	{
		var plans = new EventDispatchPlan[handlers.Length];
		for (var index = 0; index < handlers.Length; index++)
		{
			var entry = handlers[index];
			plans[index] = new EventDispatchPlan(entry.HandlerType,
				HandlerActivator.RequiresContextInjection(entry.HandlerType),
				CreateEventAsyncInvoker(entry.HandlerType), entry, GetInvocationCell(entry));
		}
		return plans;
	}

	internal InvocationCell GetInvocationCell(HandlerRegistryEntry entry)
	{
		var epoch = HandlerInvokerRegistry.ResetEpoch;
		var key = new InvocationKey(entry.HandlerType, entry.MessageType);
		if (HandlerInvokerRegistry.TryGetCell(key, out _))
		{
			return HandlerInvokerRegistry.GetRequiredCell(entry);
		}
		if (invoker is HandlerInvoker or HandlerInvokerAot || typeof(IInvocableHandler).IsAssignableFrom(entry.HandlerType))
		{
			return HandlerInvokerRegistry.GetRequiredCell(entry);
		}

		// Provider-owned extension metadata never enters the process-wide canonical authority.
		var results = entry.ResponseType is { } responseType
			? ResultFactoryRegistry.GetContract(responseType) ?? throw new InvalidOperationException(
				$"Register ResultFactoryRegistry.RegisterFactory<{responseType.Name}>() before using this custom invoker response.")
			: InvocationResultContract.NoResponse;
		var descriptor = new InvocationDescriptor(InvocationOrigin.Custom, key, null, InvocationAdapterKind.Custom, results.ResponseType);
		return new InvocationCell(new InvocationRecord(key, 0, descriptor, InvokeCustomHandler, results), epoch);
	}

	/// <summary>Captures a local cache-hit contract without activating handlers, behaviors, or transformations.</summary>
	internal bool TryCaptureActionRegistration(Type actionType, [NotNullWhen(true)] out InvocationRecord? registration)
	{
		if (!TryGetHandlerEntry(actionType, out var entry))
		{
			registration = null;
			return false;
		}
		registration = CaptureRegistration(entry, GetInvocationCell(entry));
		return true;
	}

	internal InvocationRecord CaptureRegistration(HandlerRegistryEntry entry, InvocationCell cell)
	{
		var selected = cell.Read();
		if (selected.Descriptor.Origin == InvocationOrigin.Custom &&
			HandlerInvokerRegistry.TryGetCell(new InvocationKey(entry.HandlerType, entry.MessageType), out var canonical))
		{
			selected = canonical.Read();
			// A provider-owned custom slot may predate the first canonical publication. Its closed
			// response contract must match that exact captured record before any user activation.
			if (entry.ResponseType is { } expected && selected.Results.ResponseType != expected)
			{
				throw new InvalidOperationException(
					$"Handler composition for '{entry.HandlerType}' and '{entry.MessageType}' declares '{expected}', " +
					$"but the selected invocation plan declares '{selected.Results.ResponseType?.ToString() ?? "no response"}'.");
			}
		}
		return selected;
	}

	private HandlerSlot CreateActionSlot(HandlerRegistryEntry entry, HashSet<Type>? typed)
	{
		var cell = GetInvocationCell(entry);
		var record = cell.Read();
		if (record.Results.ResponseType is not null)
		{
			_ = typed?.Add(entry.MessageType);
			return record.Results.CreateResponseSlot(cell, entry, BehaviorsFor(entry.MessageType), this, provider);
		}
		return new CommandSlot(CreateDirectActionNoResponseAsyncInvoker(entry.HandlerType)).Bind(entry, cell, cell.Epoch);
	}

	internal HandlerSlot<TResponse> CreateResponseSlot<TResponse>(
		InvocationCell cell, HandlerRegistryEntry entry,
		IReadOnlyList<DispatchBehaviorRegistration> behaviors, IServiceProvider services)
	{
		HandlerSlot slot = new HandlerSlot<TResponse>((bus, registration, action, context, handlerContext, cancellationToken) =>
			registration.TypedPlan is TypedActionInvoker<TResponse> typed
				? typed(bus, registration, action, context, handlerContext, cancellationToken)
				: ConvertResponse<TResponse>(bus.InvokeRecord(entry.HandlerType, registration, action, context, handlerContext, cancellationToken)));
		for (var index = behaviors.Count - 1; index >= 0; index--)
		{
			slot = behaviors[index].WrapSlot(slot, this, services);
		}
		return (HandlerSlot<TResponse>)slot.Bind(entry, cell, cell.Epoch);
	}

	internal static DirectActionNoResponseAsyncInvoker CreateTypedNoResponseAsyncInvokerCore<TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
		where TAction : IDispatchAction
		where THandler : IActionHandler<TAction> =>
		static (bus, registration, action, context, handlerContext, cancellationToken) =>
			bus.InvokeTypedNoResponse<TAction, THandler>(registration, action, context, handlerContext, cancellationToken);

	internal static TypedActionInvoker<TResponse> CreateTypedActionInvokerCore<TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler, TResponse>()
		where TAction : IDispatchAction<TResponse>
		where THandler : IActionHandler<TAction, TResponse> =>
		static (bus, registration, action, context, handlerContext, cancellationToken) =>
			bus.InvokeTypedHandler<TAction, THandler, TResponse>(registration, (TAction)action, context, handlerContext, cancellationToken);

	internal static EventHandlerAsyncInvoker CreateTypedEventAsyncInvokerCore<TEvent,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
		where TEvent : IDispatchEvent
		where THandler : IEventHandler<TEvent> =>
		static (bus, registration, evt, context, handlerContext, cancellationToken) =>
			bus.InvokeTypedEvent<TEvent, THandler>(registration, evt, context, handlerContext, cancellationToken);

	private static DirectActionNoResponseAsyncInvoker CreateDirectActionNoResponseAsyncInvoker(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType) =>
		(bus, registration, action, context, handlerContext, cancellationToken) =>
			registration.TypedPlan is DirectActionNoResponseAsyncInvoker typed
				? typed(bus, registration, action, context, handlerContext, cancellationToken)
				: AwaitNoResponseValueTaskAsync(bus.InvokeRecord(handlerType, registration, action, context, handlerContext, cancellationToken));

	private static EventHandlerAsyncInvoker CreateEventAsyncInvoker(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType) =>
		(bus, registration, evt, context, handlerContext, cancellationToken) =>
			registration.TypedPlan is EventHandlerAsyncInvoker typed
				? typed(bus, registration, evt, context, handlerContext, cancellationToken)
				: AwaitNoResponseValueTaskAsync(bus.InvokeRecord(handlerType, registration, evt, context, handlerContext, cancellationToken));

	internal ValueTask<object?> InvokeRecord(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType,
		InvocationRecord registration, IDispatchMessage message, IMessageContext? context,
		IMessageContext handlerContext, CancellationToken cancellationToken)
	{
		var handler = context is null ? ResolveHandlerWithoutContext(handlerType) : ActivateHandler(handlerType, context);
		return registration.Invoke(handler, message, handlerContext, cancellationToken);
	}

	private ValueTask InvokeTypedNoResponse<TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
		InvocationRecord registration, IDispatchAction action, IMessageContext? context,
		IMessageContext handlerContext, CancellationToken cancellationToken)
		where TAction : IDispatchAction
		where THandler : IActionHandler<TAction>
	{
		var handler = context is null ? ResolveHandlerWithoutContext(typeof(THandler)) : ActivateHandler(typeof(THandler), context);
		return handler is IInvocableHandler capability
			? AwaitNoResponseValueTaskAsync(capability.InvokeAsync(action, handlerContext, cancellationToken))
			: ConsumeIfCompleted(((THandler)handler).HandleAsync((TAction)action, handlerContext, cancellationToken));
	}

	internal ValueTask<TResponse> InvokeTypedHandler<TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler, TResponse>(
		InvocationRecord registration, TAction action, IMessageContext? context,
		IMessageContext handlerContext, CancellationToken cancellationToken)
		where TAction : IDispatchAction<TResponse>
		where THandler : IActionHandler<TAction, TResponse>
	{
		var handler = context is null ? ResolveHandlerWithoutContext(typeof(THandler)) : ActivateHandler(typeof(THandler), context);
		return handler is IInvocableHandler capability
			? ConvertResponse<TResponse>(capability.InvokeAsync(action, handlerContext, cancellationToken))
			: ((THandler)handler).HandleAsync(action, handlerContext, cancellationToken);
	}

	private static ValueTask<TResponse> ConvertResponse<TResponse>(ValueTask<object?> pending) =>
		pending.IsCompletedSuccessfully
			? new(InvocationResultContract<TResponse>.Convert(pending.Result))
			: AwaitResponse<TResponse>(pending);

	private static async ValueTask<TResponse> AwaitResponse<TResponse>(ValueTask<object?> pending) =>
		InvocationResultContract<TResponse>.Convert(await pending.ConfigureAwait(false));

	/// <summary>
	/// Gets the typed dispatch entry for <paramref name="actionType" />, or <see langword="null" /> when its
	/// message has no registered handler. Compiled response contracts supply typed slots on every runtime.
	/// </summary>
	/// <param name="actionType"> The action type. </param>
	/// <returns> The slot, or <see langword="null" />. </returns>
	internal HandlerSlot? GetSlot(Type actionType) => GetDispatchSlot(actionType) as HandlerSlot;

	/// <summary>
	/// The slot to invoke an action through when dispatch behaviours are registered for it, or <see langword="null" />.
	/// A behaviour is composed into its action's slot, so every path that reaches that action's handler has to go
	/// through the slot: invoking the handler directly would run it without its behaviours.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private HandlerSlot? BehaviourSlot(Type actionType) =>
		_behaviors.Length != 0 && GetSlot(actionType) is { HasBehaviors: true } slot ? slot : null;

	private EventSlot? GetEventSlot(Type eventType) => GetDispatchSlot(eventType) as EventSlot;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private DispatchSlot? GetDispatchSlot(Type messageType)
	{
		_ = _validatedInvocationMetadata;
		var table = Volatile.Read(ref _slotTable);
		if (table is null || table.Epoch != HandlerInvokerRegistry.ResetEpoch)
		{
			lock (_slotTableGate)
			{
				table = _slotTable;
				var epoch = HandlerInvokerRegistry.ResetEpoch;
				if (table is null || table.Epoch != epoch)
				{
					table = new SlotTable(epoch, InitializeSlots());
					Volatile.Write(ref _slotTable, table);
				}
			}
		}
		return table.Entries.TryGetValue(messageType, out var slot)
			? slot
			: table.Late.GetOrAdd(messageType, static (type, bus) => bus.CreateLateSlot(type), this);
	}

	private DispatchSlot? CreateLateSlot(Type messageType)
	{
		if (typeof(IDispatchEvent).IsAssignableFrom(messageType))
		{
			var handlers = ResolveEventHandlers(GetConcreteEntries(registry), messageType);
			return handlers.Length == 0 ? null : new EventSlot(CreateEventDispatchPlans(handlers));
		}

		return typeof(IDispatchAction).IsAssignableFrom(messageType) && TryGetHandlerEntry(messageType, out var entry)
			? CreateActionSlot(entry, typed: null)
			: null;
	}

	private DispatchBehaviorRegistration[] BehaviorsFor(Type actionType)
	{
		if (_behaviors.Length == 0)
		{
			return [];
		}

		return Array.FindAll(_behaviors, behavior => behavior.MessageType == actionType);
	}

	private FrozenDictionary<Type, DispatchSlot> InitializeSlots()
	{
		PrecomputeSnapshots(registry);
		var map = new Dictionary<Type, DispatchSlot>();
		var typed = new HashSet<Type>();
		var entries = GetConcreteEntries(registry);
		for (var index = 0; index < entries.Count; index++)
		{
			var entry = entries[index];
			var messageType = entry.MessageType;
			if (map.ContainsKey(messageType))
			{
				continue;
			}

			if (typeof(IDispatchAction).IsAssignableFrom(messageType))
			{
				map.Add(messageType, CreateActionSlot(entry, typed));
			}
			else if (typeof(IDispatchEvent).IsAssignableFrom(messageType))
			{
				// Keyed by every concrete event type a handler names, with its handlers in delivery order.
				map.Add(messageType, new EventSlot(CreateEventDispatchPlans(ResolveEventHandlers(entries, messageType))));
			}
		}

		// A behaviour with no typed slot to compose into would never run. Refuse it instead of skipping it silently.
		foreach (var behavior in _behaviors)
		{
			if (!typed.Contains(behavior.MessageType))
			{
				throw new InvalidOperationException(
					$"A dispatch behaviour is registered for {behavior.MessageType.FullName}, which has no registered handler "
					+ "with a compiled response contract. Register the handler and its compiled invocation metadata.");
			}
		}

		var frozen = map.ToFrozenDictionary();
		return frozen;
	}

	/// <summary> An event type's dispatch entry: its handlers' invokers, in delivery order. </summary>
	private sealed class EventSlot(EventDispatchPlan[] plans) : DispatchSlot
	{
		internal EventDispatchPlan[] Plans { get; } = plans;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueTask InvokeTypedEvent<
		TEvent,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
	THandler>(
		InvocationRecord registration,
		IDispatchEvent evt,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken)
		where TEvent : IDispatchEvent
		where THandler : IEventHandler<TEvent>
	{
		var handlerInstance = context is null
			? ResolveHandlerWithoutContext(typeof(THandler))
			: ActivateHandler(typeof(THandler), context);
		return handlerInstance is IInvocableHandler capability
			? AwaitNoResponseValueTaskAsync(capability.InvokeAsync(evt, handlerContext, cancellationToken))
			: ConsumeIfCompleted(((THandler)handlerInstance).HandleAsync((TEvent)evt, handlerContext, cancellationToken));
	}

	/// <summary>
	/// Returns whether the single handler for <paramref name="messageType"/> (an action or a document) must
	/// be resolved from a dependency-injection scope rather than the root container captured by this
	/// singleton bus. Deterministic and cached per message type.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool RequiresScope(Type messageType) =>
		_messageRequiresScopeCache.GetOrAdd(
			messageType,
			static (type, self) => self.ResolveMessageScopeVerdict(type),
			this);

	private bool ResolveMessageScopeVerdict(Type messageType)
		=> TryGetHandlerEntry(messageType, out var entry) && _scopeResolver.RequiresScope(entry.HandlerType);

	/// <summary>
	/// Returns the first handler for <paramref name="eventType"/> that must be resolved from a
	/// dependency-injection scope, or <see langword="null"/> when no handler for the event needs one. The
	/// verdict is the OR over the event's handlers — one scope is opened for the event if <em>any</em>
	/// handler requires it — and is cached per event type. The returned type is also the diagnostic anchor
	/// naming a handler that genuinely required the scope. Each handler's own verdict is fail-safe: the
	/// resolver biases an unprovable dependency graph to Scope.
	/// </summary>
	private Type? GetEventScopeAnchor(Type eventType, EventDispatchPlan[] plans)
	{
		if (_eventScopeAnchorCache.TryGetValue(eventType, out var cached))
		{
			return cached;
		}

		Type? anchor = null;
		for (var index = 0; index < plans.Length; index++)
		{
			var handlerType = plans[index].HandlerType;
			if (_scopeResolver.RequiresScope(handlerType))
			{
				anchor = handlerType;
				break;
			}
		}

		_ = _eventScopeAnchorCache.TryAdd(eventType, anchor);
		return anchor;
	}

	/// <summary>
	/// Chooses the context a single captured event plan is invoked with. Erased invocation plans retain
	/// caller-context activation; a compiled typed plan can use the no-context path. A handler that requires
	/// context injection always gets it. When a scope is open for the event, a handler that requires a scope also
	/// gets the (scope-bound) context, because that is what routes its activation through the scope's
	/// provider. Every other handler keeps <see langword="null"/> and its existing no-context resolution —
	/// an open scope must not cost a root-safe handler its singleton/no-context bypass.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private IMessageContext? ResolvePlanContext(EventDispatchPlan plan, InvocationRecord registration, IMessageContext context, bool scopeOpen)
		=> registration.TypedPlan is not EventHandlerAsyncInvoker || plan.RequiresContext || (scopeOpen && _scopeResolver.RequiresScope(plan.HandlerType))
			? context
			: null;

	/// <summary>
	/// Invokes a single-handler message (an action or a document) inside the scope the resolver selects,
	/// rebinding the caller's context to that scope for the duration of the invocation so the handler
	/// resolves from it while keeping the context's correlation, items, features and result.
	/// </summary>
	private ValueTask<object?> InvokeInScopeAsync(
		HandlerRegistryEntry entry, InvocationRecord registration, IDispatchMessage message,
		IMessageContext context, CancellationToken cancellationToken) =>
		_scopeResolver.RunAsync(entry.HandlerType, PreferredScope(context),
			new InvokeScopeState(this, entry, registration, message, context, cancellationToken),
			static async (scopedProvider, state) =>
			{
				var previous = state.Context.RequestServices;
				state.Context.RequestServices = scopedProvider;
				try
				{
					return await state.Bus.InvokeRecord(state.Entry.HandlerType, state.Registration,
						state.Message, state.Context, state.Context, state.CancellationToken).ConfigureAwait(false);
				}
				finally
				{
					state.Context.RequestServices = previous;
				}
			});

	private readonly record struct InvokeScopeState(LocalMessageBus Bus, HandlerRegistryEntry Entry,
		InvocationRecord Registration, IDispatchMessage Message, IMessageContext Context, CancellationToken CancellationToken);

	/// <summary>
	/// Returns the caller-supplied request scope to prefer for scoped resolution: the dispatch context's
	/// <see cref="IMessageContext.RequestServices"/> when it is a real scope (not the captured root
	/// provider), otherwise <see langword="null"/> so the resolver falls back to the ambient or a fresh
	/// scope. Using the context's own request scope keeps the handler in the same scope as the caller
	/// (shared request-scoped state and a matching <see cref="IMessageContext.RequestServices"/>).
	/// </summary>
	private IServiceProvider? PreferredScope(IMessageContext? context)
	{
		var requestServices = context?.RequestServices;

		// Two things disqualify a caller-supplied provider from being treated as a scope.
		//
		// The reference check catches the provider this bus was constructed with. On its own it is not
		// enough: that provider is the root ENGINE scope, a different object from the ServiceProvider a
		// consumer gets back from BuildServiceProvider(). A worker or console app that builds a provider
		// and constructs a context from it — new MessageContext(message, provider) — therefore had its
		// root accepted as a request scope, and every scoped dependency resolved from it was captive,
		// shared across every dispatch.
		//
		// The IServiceScope test closes that. Measured against Microsoft.Extensions.DependencyInjection:
		// the object returned by BuildServiceProvider() (ServiceProvider) is NOT an IServiceScope, while
		// a real scope's provider (ServiceProviderEngineScope) is. So a consumer-passed root is rejected
		// and a genuine scope — including the ASP.NET Core request scope — is accepted.
		//
		// The failure direction is deliberate. A container whose scope provider does not implement
		// IServiceScope is rejected here and the resolver falls through to creating a fresh scope: correct,
		// marginally more expensive, and never captive. Being wrong toward an extra scope is the safe way
		// to be wrong; being wrong toward sharing one is the defect this replaces.
		return requestServices is not null
			&& !ReferenceEquals(requestServices, provider)
			&& requestServices is IServiceScope
				? requestServices
				: null;
	}

	private ValueTask<object?> InvokeScopedObjectAsync(
		HandlerSlot slot, InvocationRecord registration, IDispatchAction action,
		IMessageContext? context, IMessageContext handlerContext, CancellationToken cancellationToken) =>
		_scopeResolver.RunAsync(slot.HandlerType, PreferredScope(context),
			new ScopedActionState(this, slot, registration, action, context, handlerContext, cancellationToken),
			static async (scopedProvider, state) =>
			{
				var scopedContext = state.Context ?? new MessageContext(state.Action, scopedProvider);
				var previous = scopedContext.RequestServices;
				scopedContext.RequestServices = scopedProvider;
				try
				{
					return await state.Slot.InvokeObject(state.Bus, state.Registration, state.Action,
						scopedContext, state.HandlerContext, state.CancellationToken).ConfigureAwait(false);
				}
				finally
				{
					scopedContext.RequestServices = previous;
				}
			});

	private readonly record struct ScopedActionState(LocalMessageBus Bus, HandlerSlot Slot,
		InvocationRecord Registration, IDispatchAction Action, IMessageContext? Context,
		IMessageContext HandlerContext, CancellationToken CancellationToken);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private object ResolveHandlerWithoutContext(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (!_noContextResolverCache.TryGetValue(handlerType, out var resolver))
		{
			resolver = BuildNoContextResolver(handlerType);
			_ = _noContextResolverCache.TryAdd(handlerType, resolver);
		}

		return resolver();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryGetCachedDirectResult(IMessageContext context, bool expectsResponse, out object? result)
	{
		if (!IsCacheHit(context))
		{
			result = null;
			return false;
		}

		result = StagedCacheHit.GetResult(context);
		if (expectsResponse)
		{
			return result is not null;
		}

		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsCacheHit(IMessageContext context) => StagedCacheHit.IsCacheHit(context);


	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private object ActivateHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		IMessageContext context)
	{
		var requestProvider = context.RequestServices;
		if (!_contextResolverCache.TryGetValue(handlerType, out var resolver))
		{
			resolver = BuildContextResolver(handlerType);
			_ = _contextResolverCache.TryAdd(handlerType, resolver);
		}

		// The root activates the handler in exactly three cases, each decided by a reference comparison: the
		// context carries no provider, it carries the root, or it carries the placeholder a MessageContext
		// built without a provider is given. The placeholder resolves nothing by construction, and it is the
		// default context's provider, so attempting it first would throw and catch on every message.
		//
		// The placeholder is recognised by IDENTITY, never by asking the provider about itself. What a
		// provider answers to IServiceProviderIsService is that container's own business: one that answers
		// false for IServiceProvider can still hold the handler and its scoped dependencies, and sending it to
		// the root would activate them from the wrong lifetime with no error.
		if (requestProvider is null
			|| ReferenceEquals(requestProvider, provider)
			|| ReferenceEquals(requestProvider, MessageContext.SharedEmptyServiceProvider))
		{
			return resolver(context, provider);
		}

		// Every other provider is attempted first, with the root as the fallback. This is the only activation
		// path that can throw, and it is reached only when the context carries a provider that might hold the
		// handler.
		try
		{
			return resolver(context, requestProvider);
		}
		catch (InvalidOperationException ex) when (LooksLikeMissingServiceResolution(ex))
		{
			return resolver(context, provider);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool LooksLikeMissingServiceResolution(InvalidOperationException exception)
	{
		var message = exception.Message;
		return message.Contains("No service for type", StringComparison.Ordinal) ||
			   message.Contains("Unable to resolve service for type", StringComparison.Ordinal);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Func<object> BuildNoContextResolver(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_concreteRegistry?.TryGetRegisteredService(handlerType, out var registered) == true)
		{
			return () => registered.Instance ?? provider.GetRequiredService(registered.ServiceType);
		}

		var activationPlan = GetNoContextActivationPlan(handlerType);
		return activationPlan.Mode switch
		{
			NoContextActivationMode.SingletonCached => () => activationPlan.SingletonHandler!,
			NoContextActivationMode.SelfRegistered => () => provider.GetRequiredService(handlerType),
			NoContextActivationMode.FactoryActivator => () => ((HandlerActivator)activator)
				.ActivateFactoryHandler(handlerType, NoContextActivationContext, provider),
			_ => () => activator.ActivateHandler(handlerType, NoContextActivationContext, provider),
		};
	}

	private static object ApplyContext(object handler, IMessageContext context)
	{
		if (handler is IMessageContextAware aware)
		{
			aware.SetContext(context);
		}
		else if (HandlerActivatorRegistry.TryGetContextSetter(handler.GetType(), out var setter))
		{
			setter!(handler, context);
		}

		return handler;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Func<IMessageContext, IServiceProvider, object> BuildContextResolver(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		// A handler registered as an instance or by a factory is the registered service itself; constructing the
		// concrete type here would run a different object than the one the consumer registered.
		if (_concreteRegistry?.TryGetRegisteredService(handlerType, out var registered) == true)
		{
			return (messageContext, activationProvider) => ApplyContext(
				registered.Instance ?? activationProvider.GetRequiredService(registered.ServiceType),
				messageContext);
		}

		var activationPlan = GetContextActivationPlan(handlerType);
		return activationPlan.Mode switch
		{
			ContextActivationMode.SingletonCached => (messageContext, activationProvider) =>
				HandlerActivatorRegistry.HasContextSetter(handlerType)
					? activator.ActivateHandler(handlerType, messageContext, activationProvider)
					: activationPlan.SingletonHandler!,
			ContextActivationMode.RegisteredOptimized => (messageContext, activationProvider) => ((HandlerActivator)activator)
				.ActivateRegisteredHandler(handlerType, messageContext, activationProvider),
			ContextActivationMode.FactoryOptimized => (messageContext, activationProvider) => ((HandlerActivator)activator)
				.ActivateFactoryHandler(handlerType, messageContext, activationProvider),
			_ => (messageContext, activationProvider) => activator.ActivateHandler(handlerType, messageContext, activationProvider),
		};
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private NoContextActivationPlan GetNoContextActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_noContextActivationPlanCache.TryGetValue(handlerType, out var cached))
		{
			return cached;
		}

		var created = BuildNoContextActivationPlan(handlerType);
		_ = _noContextActivationPlanCache.TryAdd(handlerType, created);
		return created;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ContextActivationPlan GetContextActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (_contextActivationPlanCache.TryGetValue(handlerType, out var cached))
		{
			return cached;
		}

		var created = BuildContextActivationPlan(handlerType);
		_ = _contextActivationPlanCache.TryAdd(handlerType, created);
		return created;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private NoContextActivationPlan BuildNoContextActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (TryGetSingletonNoContextHandler(handlerType, out var singleton))
		{
			return new NoContextActivationPlan(NoContextActivationMode.SingletonCached, singleton);
		}

		if (IsSelfRegisteredHandler(handlerType))
		{
			return new NoContextActivationPlan(NoContextActivationMode.SelfRegistered, SingletonHandler: null);
		}

		return activator is HandlerActivator
			? new NoContextActivationPlan(NoContextActivationMode.FactoryActivator, SingletonHandler: null)
			: new NoContextActivationPlan(NoContextActivationMode.GenericActivator, SingletonHandler: null);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ContextActivationPlan BuildContextActivationPlan(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (TryGetSingletonNoContextHandler(handlerType, out var singleton))
		{
			return new ContextActivationPlan(ContextActivationMode.SingletonCached, singleton);
		}

		if (activator is HandlerActivator)
		{
			return IsSelfRegisteredHandler(handlerType)
				? new ContextActivationPlan(ContextActivationMode.RegisteredOptimized, SingletonHandler: null)
				: new ContextActivationPlan(ContextActivationMode.FactoryOptimized, SingletonHandler: null);
		}

		return new ContextActivationPlan(ContextActivationMode.GenericActivator, SingletonHandler: null);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool IsSelfRegisteredHandler(Type handlerType)
	{
		if (_serviceProviderIsService is null)
		{
			return false;
		}

		return _selfRegisteredHandlerCache.GetOrAdd(handlerType, static (type, isService) => isService.IsService(type),
			_serviceProviderIsService);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool CanUseSingletonNoContextBypass(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (HandlerActivatorRegistry.HasContextSetter(handlerType))
		{
			return false;
		}

		if (_singletonNoContextEligibilityCache.TryGetValue(handlerType, out var cached))
		{
			return cached;
		}

		var eligible = ComputeSingletonNoContextEligibility(handlerType);
		_ = _singletonNoContextEligibilityCache.TryAdd(handlerType, eligible);
		return eligible;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool ComputeSingletonNoContextEligibility(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		// A scoped handler must never be cached as a process-lifetime singleton, nor resolved from the
		// root container — exclude it from the singleton/no-context bypass so it flows through the
		// scope-aware resolution paths.
		return IsSelfRegisteredHandler(handlerType)
			&& !HandlerActivator.RequiresContextInjection(handlerType)
			&& !_scopeResolver.RequiresScope(handlerType);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryGetSingletonNoContextHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		out object handler)
	{
		if (!HandlerActivatorRegistry.HasContextSetter(handlerType) &&
			_singletonNoContextHandlerCache.TryGetValue(handlerType, out handler!))
		{
			return true;
		}

		if (!CanUseSingletonNoContextBypass(handlerType))
		{
			if (TryPromoteTransientStatelessNoContextHandler(handlerType, out handler))
			{
				return true;
			}

			handler = default!;
			return false;
		}

		try
		{
			var first = provider.GetRequiredService(handlerType);
			var second = provider.GetRequiredService(handlerType);
			if (!ReferenceEquals(first, second))
			{
				if (TryPromoteTransientStatelessNoContextHandler(handlerType, out handler))
				{
					return true;
				}

				_ = _singletonNoContextEligibilityCache.TryUpdate(handlerType, false, true);
				handler = default!;
				return false;
			}

			_ = _singletonNoContextHandlerCache.TryAdd(handlerType, first);
			handler = first;
			return true;
		}
		catch (InvalidOperationException)
		{
			_ = _singletonNoContextEligibilityCache.TryUpdate(handlerType, false, true);
			handler = default!;
			return false;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryPromoteTransientStatelessNoContextHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		out object handler)
	{
		if (!CanPromoteTransientStatelessNoContextHandler(handlerType))
		{
			handler = default!;
			return false;
		}

		try
		{
			// GetService, not GetRequiredService, and an activation fallback behind it. A handler
			// registered the documented way -- AddTransient<IActionHandler<TAction>, THandler>() -- is not
			// resolvable by its concrete type at all, so asking the container for one returns null. That is
			// not a reason to decline the promotion: eligibility above has already established a public
			// parameterless constructor, no instance fields and no context injection.
			//
			// The fallback is the container's own activation algorithm called directly. ActivatorUtilities
			// performs the same constructor selection and argument resolution the provider would have
			// performed had the concrete type been registered, so the promoted instance is
			// framework-constructed -- it does not round-trip through DI -- but for a handler of this shape
			// it is not a different object from the one a registration would have produced. handlerType
			// arrives annotated with the constructor members the activation needs, so the trimming and
			// ahead-of-time contracts are satisfied at the call site and nothing propagates onto the
			// dispatch path. A constructor that cannot be satisfied throws InvalidOperationException, which
			// is caught below to decline the promotion rather than fail the dispatch.
			var resolved = provider.GetService(handlerType) ?? ActivatorUtilities.CreateInstance(provider, handlerType);

			if (resolved is null)
			{
				handler = default!;
				return false;
			}

			_ = _singletonNoContextHandlerCache.TryAdd(handlerType, resolved);
			handler = resolved;
			return true;
		}
		catch (InvalidOperationException)
		{
			handler = default!;
			return false;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool CanPromoteTransientStatelessNoContextHandler(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType)
	{
		if (HandlerActivatorRegistry.HasContextSetter(handlerType))
		{
			return false;
		}

		if (_parameterlessStatelessPromotionEligibilityCache.TryGetValue(handlerType, out var cached))
		{
			return cached;
		}

		// Split the shape test from the lifetime test so a handler that is stateless but registered with a
		// more expensive lifetime can be told apart from one that simply is not promotable. Only the first
		// deserves the advisory below.
		// Deliberately NOT gated on IsSelfRegisteredHandler. That check asked whether the container can
		// resolve the concrete handler type, which is true only when the consumer ALSO wrote
		// AddTransient<THandler>() alongside the interface mapping -- an extra registration no
		// documentation asks for. Gating the shared instance on it made the leaner dispatch path reachable
		// only by accident, and left the documented registration paying for a fresh handler on every
		// dispatch. The properties that actually make sharing safe are the three below, and none of them
		// depends on how the handler was registered; the lifetime check that follows is what keeps a
		// Scoped or Singleton registration honoured.
		var shapeAllowsSharing = !HandlerActivator.RequiresContextInjection(handlerType) &&
								 HasParameterlessConstructor(handlerType) &&
								 !HasInstanceFields(handlerType);

		var eligible = shapeAllowsSharing && _scopeResolver.MayPromoteToSharedInstance(handlerType);

		// Advisory, emitted here because this block runs once per handler type — the cache check above
		// returns before it on every later dispatch. It must never move onto the per-dispatch path.
		if (shapeAllowsSharing &&
			!eligible &&
			_scopeResolver.TryGetRegisteredLifetime(handlerType, out var registeredLifetime) &&
			registeredLifetime != ServiceLifetime.Transient)
		{
			LogHandlerLifetimeMoreExpensiveThanNeeded(handlerType.Name, registeredLifetime.ToString());
		}

		_ = _parameterlessStatelessPromotionEligibilityCache.TryAdd(handlerType, eligible);
		return eligible;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool HasParameterlessConstructor(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType)
	{
		var constructors = handlerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
		for (var i = 0; i < constructors.Length; i++)
		{
			if (constructors[i].GetParameters().Length == 0)
			{
				return true;
			}
		}

		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[UnconditionalSuppressMessage(
		"Trimming",
		"IL2070:'this' argument does not satisfy 'DynamicallyAccessedMemberTypes' in call to 'System.Type.GetFields'",
		Justification =
			"A shape probe whose only effect is to decline an optimisation. The IL trimmer removes a field only "
			+ "when no instruction reads or writes it, and such a field cannot hold per-message state, so a "
			+ "trimmed handler that carries state still reports the field that carries it; a published trimmed "
			+ "application confirms that. Under Native AOT a field the handler uses can be absent from "
			+ "reflection, and there the scope resolver refuses to share before this result is acted on. "
			+ "Requiring the fields be preserved would push a trim contract through every caller in the "
			+ "handler-type flow.")]
	private static bool HasInstanceFields(Type handlerType)
	{
		var fields = handlerType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		for (var i = 0; i < fields.Length; i++)
		{
			if (!fields[i].IsStatic)
			{
				return true;
			}
		}

		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryGetHandlerEntry(Type messageType, out HandlerRegistryEntry entry)
	{
		if (_frozenHandlerEntryMap.TryGetValue(messageType, out var frozenEntry))
		{
			entry = frozenEntry;
			return true;
		}

		if (_handlerEntryCache.TryGetValue(messageType, out var cachedEntry))
		{
			entry = cachedEntry;
			return true;
		}

		if (_concreteRegistry is not null)
		{
			if (!_concreteRegistry.TryGetHandler(messageType, out var concreteEntry))
			{
				entry = default!;
				return false;
			}

			entry = concreteEntry;
			_ = _handlerEntryCache.TryAdd(messageType, concreteEntry);
			return true;
		}

		if (!registry.TryGetHandler(messageType, out var ifaceEntry) || ifaceEntry is not HandlerRegistryEntry resolved)
		{
			entry = default!;
			return false;
		}

		entry = resolved;
		_ = _handlerEntryCache.TryAdd(messageType, resolved);
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueTask<object?> InvokeCustomHandler(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		if (_valueTaskInvoker is not null)
		{
			return _valueTaskInvoker.InvokeValueTaskAsync(handler, message, context, cancellationToken);
		}

		return new ValueTask<object?>(invoker.InvokeAsync(handler, message, context, cancellationToken));
	}

	private static FrozenDictionary<Type, HandlerRegistryEntry> InitializeFrozenHandlerEntryMap(IHandlerRegistry registry)
	{
		var concreteEntries = GetConcreteEntries(registry);
		if (concreteEntries.Count == 0)
		{
			return FrozenDictionary<Type, HandlerRegistryEntry>.Empty;
		}

		var map = new Dictionary<Type, HandlerRegistryEntry>(concreteEntries.Count);
		for (var index = 0; index < concreteEntries.Count; index++)
		{
			var entry = concreteEntries[index];
			if (typeof(IDispatchEvent).IsAssignableFrom(entry.MessageType))
			{
				continue;
			}

			// Keep first registration for deterministic action/document dispatch lookup.
			map.TryAdd(entry.MessageType, entry);
		}

		return map.Count == 0
			? FrozenDictionary<Type, HandlerRegistryEntry>.Empty
			: map.ToFrozenDictionary();
	}

	private static void PrecomputeSnapshots(IHandlerRegistry registry)
	{
		if (registry is HandlerRegistry concreteRegistry)
		{
			concreteRegistry.PrecomputeSnapshots();
		}
	}

	/// <summary>
	/// Returns the concrete-typed entry list from the registry, avoiding interface casts.
	/// Uses <see cref="HandlerRegistry.GetAll"/> directly when the registry is the default implementation.
	/// </summary>
	private static IReadOnlyList<HandlerRegistryEntry> GetConcreteEntries(IHandlerRegistry registry)
	{
		if (registry is HandlerRegistry concrete)
		{
			return concrete.GetAll();
		}

		// Fallback: a registry this assembly did not build. It answers with IHandlerRegistryEntry, which is
		// what the interface promises, so COPY each entry into the native shape rather than requiring it to
		// already be one.
		//
		// This branch used to cast: (HandlerRegistryEntry)iface[i]. HandlerRegistryEntry is internal sealed,
		// so no implementation outside this assembly could ever produce one -- which made IHandlerRegistry a
		// PUBLIC, SHIPPED extension point that threw InvalidCastException at dispatch for every consumer who
		// implemented it. The branch written to serve foreign registries rejected everything a foreign
		// registry can produce, and its own comment stated that requirement as though it were satisfiable.
		//
		// The copy costs four field reads on a path only a foreign registry reaches; the native path above
		// returns the stored list untouched, so the default composition is unchanged and the hot path keeps
		// its sealed-type access.
		var iface = registry.GetAll();
		var result = new List<HandlerRegistryEntry>(iface.Count);
		for (var i = 0; i < iface.Count; i++)
		{
			var entry = iface[i];
			result.Add(entry as HandlerRegistryEntry
				?? new HandlerRegistryEntry(
					entry.MessageType,
					entry.HandlerType,
					entry.ExpectsResponse,
					entry.ResponseType));
		}

		return result;
	}

	private static Task AwaitNoResponseAsync(ValueTask<object?> invocation)
	{
		if (invocation.IsCompletedSuccessfully)
		{
			// Reading a successful source-backed result is required for cleanup/recycling.
			_ = invocation.Result;
			return Task.CompletedTask;
		}

		return AwaitPendingAsync(invocation);

		static async Task AwaitPendingAsync(ValueTask<object?> pending) =>
			_ = await pending.ConfigureAwait(false);
	}

	private static ValueTask AwaitNoResponseValueTaskAsync(ValueTask<object?> invocation)
	{
		if (invocation.IsCompletedSuccessfully)
		{
			_ = invocation.Result;
			return ValueTask.CompletedTask;
		}

		return AwaitPendingAsync(invocation);

		static async ValueTask AwaitPendingAsync(ValueTask<object?> pending) =>
			_ = await pending.ConfigureAwait(false);
	}

	private static async ValueTask<object?> AwaitTypedResponseAsObjectAsync<TResponse>(ValueTask<TResponse> invocation)
	{
		return await invocation.ConfigureAwait(false);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static TResponse GetCompletedTaskResult<TResponse>(ValueTask<TResponse> task)
	{
		// CA1849/RS0030: Safe synchronous access — only called when task.IsCompletedSuccessfully
		// is true (see callers), so .Result never blocks or throws AggregateException.
#pragma warning disable CA1849, RS0030
		return task.Result;
#pragma warning restore CA1849, RS0030
	}

	/// <summary>
	/// A handler's <see cref="ValueTask"/> may be backed by a pooled source that must be consumed exactly once.
	/// A completed source is consumed here and replaced by the default (sourceless) value. Callers must
	/// still consume the returned task: a pending source can complete between their status observations.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ValueTask ConsumeIfCompleted(ValueTask invocation)
	{
		if (!invocation.IsCompletedSuccessfully)
		{
			return invocation;
		}

#pragma warning disable CA1849, RS0030 // Guarded by IsCompletedSuccessfully: a result read that consumes the source, never a wait.
		invocation.GetAwaiter().GetResult();
#pragma warning restore CA1849, RS0030
		return ValueTask.CompletedTask;
	}

	private static async ValueTask<object?> AwaitNoResponseAsObjectAsync(ValueTask invocation)
	{
		await invocation.ConfigureAwait(false);
		return null;
	}

	private static async ValueTask<TResponse?> AwaitTypedResponseAsync<TResponse>(ValueTask<TResponse> invocation)
	{
		return await invocation.ConfigureAwait(false);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static TResponse? CastTypedResponse<TResponse>(object? value) => value switch
	{
		null => default,
		TResponse typed => typed,
		_ => throw ResponseTypeMismatch.Create(value, typeof(TResponse)),
	};

	private static async ValueTask<TResponse?> AwaitObjectAsTypedResponseAsync<TResponse>(ValueTask<object?> invocation)
	{
		var result = await invocation.ConfigureAwait(false);
		return CastTypedResponse<TResponse>(result);
	}

	private static ValueTask<object?> DiscardResponse(ValueTask<object?> invocation)
	{
		if (invocation.IsCompletedSuccessfully)
		{
			// Reading a successful source-backed result is required for cleanup/recycling.
			_ = invocation.Result;
			return default;
		}

		return AwaitAsync(invocation);

		static async ValueTask<object?> AwaitAsync(ValueTask<object?> pending)
		{
			_ = await pending.ConfigureAwait(false);
			return null;
		}
	}

	private enum NoContextActivationMode : byte
	{
		SingletonCached = 0,
		SelfRegistered = 1,
		FactoryActivator = 2,
		GenericActivator = 3,
	}

	private enum ContextActivationMode : byte
	{
		SingletonCached = 0,
		RegisteredOptimized = 1,
		FactoryOptimized = 2,
		GenericActivator = 3,
	}

	private readonly record struct NoContextActivationPlan(
		NoContextActivationMode Mode,
		object? SingletonHandler);

	private readonly record struct ContextActivationPlan(
		ContextActivationMode Mode,
		object? SingletonHandler);

	[UnconditionalSuppressMessage("Trimming", "IL2069",
		Justification = "Handler types are registered at startup and preserved by the DI container.")]
	private readonly record struct EventDispatchPlan(
		// param and field as well as property. Annotating only the generated property leaves the
		// constructor parameter and its backing field unannotated, so the caller's annotated Type is
		// stored somewhere trimming believes carries no requirement -- which is what IL2069 reports.
		[param: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		[property: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		[field: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type HandlerType,
		bool RequiresStructuralContext,
		EventHandlerAsyncInvoker Invoke, HandlerRegistryEntry Entry, InvocationCell Cell)
	{
		private readonly bool _structuralRequiresContext = RequiresStructuralContext;
		private readonly HandlerActivatorRegistry.ContextSetterSlot _setterSlot = HandlerActivatorRegistry.GetContextSetterSlot(HandlerType);
		public bool RequiresContext => _structuralRequiresContext || _setterSlot?.HasSetter == true;
	}

	// Source-generated logging methods
	[LoggerMessage(DeliveryEventId.NoHandlersForEvent, LogLevel.Warning,
		"No handlers registered for event {EventType}")]
	private partial void LogNoHandlersRegisteredForEvent(string eventType);

	// Information rather than Warning: an explicit Scoped or Singleton registration is a legitimate choice
	// and is honoured, so warning on it would train consumers to filter this category — and then the
	// messages that do matter get filtered with it. The wording says what we DO (honour the registration)
	// before what they COULD do, because the previous behaviour silently overrode them and a consumer
	// reading this needs to know that is no longer the case.
	[LoggerMessage(DeliveryEventId.HandlerLifetimeMoreExpensiveThanNeeded, LogLevel.Information,
		"Handler {HandlerType} is registered {Lifetime} and is being resolved that way. It has no " +
		"constructor dependencies and no instance state, so registering it Transient would let Dispatch " +
		"reuse a single instance and skip a per-dispatch activation. Registering it Transient is optional; " +
		"if the {Lifetime} lifetime is deliberate, nothing needs to change.")]
	private partial void LogHandlerLifetimeMoreExpensiveThanNeeded(string handlerType, string lifetime);

}
