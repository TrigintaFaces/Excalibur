// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Resilience;

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Diagnostics;
using Excalibur.Saga.Handlers;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Polly;
using Polly.Retry;
using Polly.Timeout;

using AtomicAttemptScope = Excalibur.Saga.Orchestration.SagaAtomicAttemptExecutor.AtomicAttemptScope;

namespace Excalibur.Saga.Orchestration;

/// <summary>
/// Coordinates saga execution by processing saga events and managing saga state transitions. This component serves as the main orchestrator
/// for long-running business processes implemented as sagas, handling event routing, saga instantiation, state management, and completion tracking.
/// </summary>
/// <param name="serviceProvider"> Service provider for dependency injection and saga instantiation. </param>
/// <param name="sagaStore"> Persistent store for saga state management and retrieval. </param>
/// <param name="options"> Saga runtime options (concurrency, timeout, and retry policy) applied to event processing. </param>
/// <param name="logger"> Logger for saga coordination activities, errors, and performance metrics. </param>
public sealed partial class SagaCoordinator(IServiceProvider serviceProvider, ISagaStore sagaStore, IOptions<SagaOptions> options, ILogger<SagaCoordinator> logger)
	: ISagaCoordinator, IDisposable
{
	private const int MaxCacheEntries = 1024;

	private static readonly IMessageFailureClassifier DefaultFailureClassifier = new DefaultMessageFailureClassifier();
	private readonly IMessageFailureClassifier _failureClassifier =
		serviceProvider.GetService<IMessageFailureClassifier>() ?? DefaultFailureClassifier;

	// Prefix on every replay key this coordinator writes, so a key written by this scheme can never be
	// confused with one written by the superseded scheme. The superseded keys began with a
	// namespace-qualified CLR type name, and '#' is not a legal leading character for a C# namespace or
	// type identifier — so no key already sitting in a saved saga's set can begin with this, and a
	// consumer's message id cannot accidentally match one.
	private const string ReplayKeyPrefix = "#msg:";

	// Process-lifetime instrument (a fixed name, so it is created statically rather than through
	// IMeterFactory). The counter increments once PER undeduplicable DELIVERY, which is the signal the
	// warning below cannot carry: the warning fires once per event type per process, so a producer that
	// sends no message id on every message is visible in metrics rather than only in the first log line.
	private static readonly Meter SagaMeter = new(TelemetrySagaStoreDecorator.MeterName);

	private static readonly Counter<long> UndeduplicableDeliveries = SagaMeter.CreateCounter<long>(
		"excalibur.saga.undeduplicable_deliveries",
		description: "Saga event deliveries that carried no message identity and were therefore not deduplicated.");

	// One warning per event type per process. The coordinator is a singleton, so this instance field is
	// per-process in a host; a test that constructs its own coordinator gets its own tally, which is what
	// makes the once-per-type property testable at all.
	private readonly ConcurrentDictionary<Type, byte> _warnedUndeduplicableTypes = new();
	// The non-keyed ISagaStore is a forwarding alias to the keyed "default" store, and it answers null
	// when nothing backs it — the DI contract for a service that is not registered. Injection is where
	// that absence has to become loud, because from here on the store is dereferenced. Hosts that run
	// hosted services are already stopped at startup by the saga prerequisite validator; this covers the
	// ones that resolve the coordinator without ever starting a host.
    private readonly SagaOrdinaryTimerRecovery _ordinaryTimerRecovery = new(serviceProvider, sagaStore, logger);

	private readonly ISagaStore _sagaStore = sagaStore ?? throw new InvalidOperationException(
		"Sagas are configured but no ISagaStore is registered. Register a persistent saga store (for "
		+ "example a provider's UseSqlServer(...) extension) or opt into the in-memory store via "
		+ "AddInMemorySagaStore().");


	// Runtime policy from SagaOptions: concurrency gate + per-event timeout + bounded retry,
	// applied uniformly in ProcessEventAsync. Singleton coordinator → the semaphore is a process-wide gate.
	private readonly SagaOptions _options = options.Value;
	private readonly SemaphoreSlim _concurrencyGate = new(options.Value.MaxConcurrency, options.Value.MaxConcurrency);

	// Resolved on first use by the path that needs it, and never from the type initializer: an
	// initializer runs on every host, including one published ahead of time that dispatches through the
	// generated registry and has no use for reflection, and there the lookup is reported against this type.
	private static MethodInfo? _handleEventInternalMethodInfo;

	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflects only over this type's own member, for the path that closes it with MakeGenericMethod when dynamic code is supported. A host without dynamic code dispatches through ISagaDispatchRegistry and does not call this.")]
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Called only where RuntimeFeature.IsDynamicCodeSupported is true. A host without dynamic code dispatches through ISagaDispatchRegistry and does not call this.")]
	private static MethodInfo HandleEventInternalMethod() =>
		_handleEventInternalMethodInfo ??= typeof(SagaCoordinator).GetMethod(
			nameof(HandleEventInternalAsync),
			BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

	private static readonly ConcurrentDictionary<(Type SagaType, Type StateType), MethodInfo> GenericMethodCache = new();

	private static readonly ConcurrentDictionary<(Type SagaType, Type EventType), MethodInfo?> TimeoutHandlerCache = new();

	/// <summary>
	/// Processes a saga event by routing it to the appropriate saga instance and managing state transitions. This method handles saga
	/// discovery, instantiation, event processing, and state persistence for long-running business processes. Supports both saga initiation
	/// events and continuation events with proper error handling and logging.
	/// </summary>
	/// <param name="messageContext"> Message context containing routing, tracing, and correlation information. </param>
	/// <param name="evt"> Saga event to process, containing business data and saga correlation identifier. </param>
	/// <param name="cancellationToken"> Cancellation token to support graceful shutdown and timeout scenarios. </param>
	/// <returns> Task representing the asynchronous saga event processing operation. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when messageContext or evt is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when saga configuration is invalid or saga cannot be instantiated. </exception>
	/// <inheritdoc />
	[RequiresUnreferencedCode("This method uses reflection to invoke generic HandleEventAsyncInternal method with runtime types")]
	[RequiresDynamicCode("This method uses MakeGenericMethod with runtime types")]
	public Task ProcessEventAsync(IMessageContext messageContext, ISagaEvent evt, CancellationToken cancellationToken)
		=> ProcessEventCoreAsync(messageContext, evt, manualTimeout: false, cancellationToken);


	[RequiresUnreferencedCode("Runtime saga dispatch selects registered generic types reflectively.")]
	[RequiresDynamicCode("Runtime saga dispatch constructs closed generic types.")]
	private async Task ProcessEventCoreAsync(
		IMessageContext messageContext, ISagaEvent evt, bool manualTimeout, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messageContext);
		ArgumentNullException.ThrowIfNull(evt);

		var sagaType = SagaRegistry.GetSagaTypeForEvent(evt.GetType());
		if (sagaType is null)
		{
			if (manualTimeout || SagaTimeoutDeliveryMetadata.HasAny(messageContext))
			{
				throw new InvalidOperationException("Timeout admission requires an exact registered saga handler.");
			}
			LogNoSagaRegistered(evt.GetType().Name);

			return;
		}

		var sagaInfo = SagaRegistry.GetSagaInfo(sagaType);
		if (sagaInfo is null)
		{
			if (manualTimeout || SagaTimeoutDeliveryMetadata.HasAny(messageContext))
			{
				throw new InvalidOperationException("Timeout admission requires exact saga routing metadata.");
			}
			LogNoSagaMetadata(sagaType.Name);

			return;
		}

		var sagaStateType = sagaInfo.StateType;

		// Apply the SagaOptions runtime policy: bound global concurrency, a per-event timeout,
		// and bounded retry around the actual saga dispatch. Resolution above (registry lookups) is not
		// gated/retried — only the handler execution is.
		await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		var previousAtomicAttempt = _atomicAttemptScope.Value;
		try
		{
			var atomicPolicy = serviceProvider.GetService<SagaAtomicPreparationPolicy>();
			if (manualTimeout && atomicPolicy is null)
			{
				throw new InvalidOperationException("Explicit manual timeout requires selected atomic preparation.");
			}
			_atomicAttemptScope.Value = atomicPolicy is null ? null : new AtomicAttemptScope { ManualTimeout = manualTimeout };
			await RunWithTimeoutAndRetryAsync(DispatchCoreAsync, evt.GetType().Name, cancellationToken).ConfigureAwait(false);
		}
        catch (Exception error) when (!Excalibur.Saga.Telemetry.SagaHandlerTelemetry.IsCallerCancellation(error, cancellationToken))
        {
            Excalibur.Saga.Telemetry.SagaHandlerTelemetry.RecordDispatchFailure(sagaType.Name);
            throw;
        }
		finally
		{
			_atomicAttemptScope.Value = previousAtomicAttempt;
			_ = _concurrencyGate.Release();
		}

		return;

		async Task DispatchCoreAsync(CancellationToken ct)
		{
			// AOT path: use pre-registered typed dispatch delegate
			if (!RuntimeFeature.IsDynamicCodeSupported)
			{
				var registry = serviceProvider.GetService<ISagaDispatchRegistry>();
				var dispatcher = registry?.GetDispatcher(sagaType, sagaStateType)
					?? throw new PlatformNotSupportedException(
						$"Saga dispatch for {sagaType.Name}/{sagaStateType.Name} requires a typed dispatch registration " +
						"in AOT mode. Register via ISagaDispatchRegistry at DI time or use the SagaRegistrationGenerator source generator.");

				await dispatcher(this, messageContext, evt, sagaInfo, ct).ConfigureAwait(false);
				return;
			}

			// JIT path: use cached MakeGenericMethod
			var cacheKey = (sagaType, sagaStateType);

			MethodInfo method;
			if (GenericMethodCache.TryGetValue(cacheKey, out var cached))
			{
				method = cached;
			}
			else
			{
				method = HandleEventInternalMethod().MakeGenericMethod(sagaType, sagaStateType);

				// Cache the method if under the limit; TryAdd is a no-op if another thread added it first
				if (GenericMethodCache.Count < MaxCacheEntries)
				{
					GenericMethodCache.TryAdd(cacheKey, method);
				}
			}

			var result = method.Invoke(this, [messageContext, evt, sagaInfo, ct]);
			if (result is not Task task)
			{
				throw new InvalidOperationException(
					$"Expected Task from {method.DeclaringType?.Name}.{method.Name} but got {result?.GetType().Name ?? "null"}");
			}

			await task.ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Executes the saga dispatch under the configured <see cref="SagaOptions.DefaultTimeout"/> and bounded
	/// retry (<see cref="SagaOptions.MaxAttempts"/> / <see cref="SagaOptions.RetryDelay"/>). A per-attempt
	/// timeout cancels a cooperative hung handler and is retried when the shared classifier permits it;
	/// unknown, poison and permanent faults are not retried. Caller-driven cancellation is never retried.
	/// </summary>
	/// <exception cref="Polly.Timeout.TimeoutRejectedException">
	/// Every attempt hit <see cref="SagaOptions.DefaultTimeout"/> and the retry budget is exhausted. Distinct
	/// from ambient cancellation, which throws <see cref="OperationCanceledException"/> instead -- "this
	/// operation timed out" and "you cancelled it" are different events and are no longer conflated.
	/// </exception>
	private async Task RunWithTimeoutAndRetryAsync(
		Func<CancellationToken, Task> action,
		string eventType,
		CancellationToken cancellationToken)
	{
		var maxAttempts = Math.Max(1, _options.MaxAttempts);
		var ownTimeoutFired = 0;

		var builder = new ResiliencePipelineBuilder();

		// Retry OUTER, Timeout INNER (strategies run outer->inner in the order added): each retry gets a
		// fresh per-attempt timeout, matching the prior per-attempt CancellationTokenSource.CreateLinkedTokenSource
		// + CancelAfter. Polly's own cancellation handling propagates an OperationCanceledException tied to
		// the AMBIENT cancellationToken (passed to ExecuteAsync below) without invoking ShouldHandle or
		// retrying it -- the same "caller-driven shutdown is not a retryable saga failure" distinction the
		// prior explicit catch made, for free. A per-attempt TIMEOUT is a DIFFERENT exception
		// (TimeoutRejectedException, not OperationCanceledException) precisely because it is tied to the
		// Timeout strategy's own inner token, not the ambient one. Its actual OnTimeout event below
		// provides typed transient evidence before applying the shared/custom classifier.
		if (maxAttempts > 1)
		{
			_ = builder.AddRetry(new RetryStrategyOptions
			{
				ShouldHandle = args =>
				{
					var exception = args.Outcome.Exception;
					if (exception is null || args.Context.CancellationToken.IsCancellationRequested)
					{ return ValueTask.FromResult(false); }
					// The framework's canonical version-conflict signal permits reload/retry.
					// Other application conflicts still require their own classification.
					if (exception is ConcurrencyException)
					{ KnownTransientFailureEvidence.Record(exception); }
					// Only this inner strategy's actual timeout event supplies timeout evidence.
					// A handler-thrown TimeoutRejectedException alone stays unknown.
					else if (exception is TimeoutRejectedException && Volatile.Read(ref ownTimeoutFired) != 0)
					{ KnownTransientFailureEvidence.Record(exception); }
					// Trusted default evidence never overrides an explicit custom classification.
					return ValueTask.FromResult(_failureClassifier.Classify(exception)
						is MessageFailureKind.Transient or MessageFailureKind.Uncertain);
				},
				MaxRetryAttempts = maxAttempts - 1,
				Delay = _options.RetryDelay,
				BackoffType = DelayBackoffType.Constant,
				OnRetry = args =>
				{
					logger.LogWarning(
						args.Outcome.Exception,
						"Saga event {EventType} processing attempt {Attempt}/{MaxAttempts} failed; retrying after {RetryDelay}.",
						eventType,
						args.AttemptNumber + 1,
						maxAttempts,
						_options.RetryDelay);
					return default;
				},
			});
		}

		if (_options.DefaultTimeout > TimeSpan.Zero)
		{
			_ = builder.AddTimeout(new TimeoutStrategyOptions
			{
				Timeout = _options.DefaultTimeout,
				OnTimeout = _ =>
				{
					Volatile.Write(ref ownTimeoutFired, 1);
					return default;
				},
			});
		}

		await builder.Build()
			.ExecuteAsync((act, ct) =>
			{
				Volatile.Write(ref ownTimeoutFired, 0);
				return new ValueTask(act(ct));
			}, action, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public void Dispose() => _concurrencyGate.Dispose();

	/// <summary>
	/// Internal generic method that handles saga event processing with strongly-typed saga and state types. This method manages the
	/// complete saga lifecycle including state loading, event processing, and persistence. Handles both saga initiation (creating new
	/// state) and continuation (loading existing state) scenarios.
	/// </summary>
	/// <typeparam name="TSaga"> Specific saga type that will process the event. </typeparam>
	/// <typeparam name="TSagaState"> State type associated with the saga for persistence. </typeparam>
	/// <param name="messageContext"> Message context providing correlation and routing information. </param>
	/// <param name="evt"> Saga event containing business data and correlation identifiers. </param>
	/// <param name="sagaInfo"> Metadata about the saga including event handling capabilities. </param>
	/// <param name="cancellationToken"> Cancellation token for operation timeout and shutdown support. </param>
	/// <returns> Task representing the asynchronous saga event processing operation. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when any required parameter is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when saga cannot be instantiated or state cannot be managed. </exception>
	[RequiresUnreferencedCode("Uses reflection to instantiate saga types")]
	[RequiresDynamicCode("Configuration binding and options validation use reflection, which requires runtime code generation. Use source-generated registration when targeting Native AOT.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with RequiresUnreferencedCode may break with trimming",
		Justification = "Saga types are preserved through configuration and DI registration")]
	[UnconditionalSuppressMessage("AOT", "IL3050:Calling members annotated with RequiresDynamicCodeAttribute may break when trimming",
		Justification = "Saga types are preserved through configuration")]
	public async Task HandleEventInternalAsync<TSaga, TSagaState>(
		IMessageContext messageContext,
		ISagaEvent evt,
		SagaInfo sagaInfo,
		CancellationToken cancellationToken)
		where TSaga : SagaBase<TSagaState>
		where TSagaState : SagaState, new()
	{
		ArgumentNullException.ThrowIfNull(messageContext);
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(sagaInfo);

		if (serviceProvider.GetService<SagaAtomicPreparationPolicy>() is { } atomicPolicy)
		{
			await HandleAtomicEventRuntimeAsync<TSaga, TSagaState>(atomicPolicy,
				messageContext, evt, sagaInfo, cancellationToken).ConfigureAwait(false);
			return;
		}

		TSagaState? sagaState;
        var started = false;

		var isStartEvent = sagaInfo.IsStartEvent(evt.GetType());

		// A DECLARED CORRELATION DECIDES THE IDENTIFIER; the one on the message is the fallback.
		//
		// That precedence is the point of declaring one. Honouring the message's identifier first would let
		// a publisher that sets it out of habit create one saga per message while the correlation sat there
		// looking configured, which is the exact failure correlation exists to prevent and is invisible
		// until somebody counts instances. Nothing is lost: derivation is deterministic, so a correct
		// explicit identifier is the same value the correlation produces.
		//
		// With nothing declared the registry returns false and this is Guid.Parse(evt.SagaId) -- the
		// behaviour every saga had before correlation existed.
		var sagaId = ResolveSagaId(typeof(TSaga), evt);



		if (isStartEvent)
		{
			// A start event for an ALREADY-EXISTING saga is a replayed/duplicate delivery, not a new
			// instance. Load the existing state first so the persisted idempotent-replay guard
			// (ProcessedEventIds) and the optimistic-concurrency version token both apply; only create a
			// fresh state when no saga exists yet. Without this, a replayed start event news up a
			// version-0 state that then collides on save with the already-persisted saga
			// (ConcurrencyException: expected version 0, actual version 1).
            sagaState = await _sagaStore.LoadAsync<TSagaState>(sagaId, cancellationToken).ConfigureAwait(false);
            started = sagaState is null;
            sagaState ??= _ordinaryTimerRecovery.CreateState<TSagaState>(sagaId);
		}
		else
		{
			sagaState = await _sagaStore.LoadAsync<TSagaState>(sagaId, cancellationToken).ConfigureAwait(false);
			if (sagaState is null)
			{
				// The continuation was not processed: the registered ISagaNotFoundHandler<TSaga> runs, and the
				// saga middleware reports the dispatch as unsuccessful so that one which arrived before its start
				// event is offered again instead of acknowledged. With no handler, fall back to the warning log.
				if (!await SagaNotFound.HandleAsync<TSaga>(serviceProvider, messageContext, evt, cancellationToken).ConfigureAwait(false))
				{
					LogSagaNotFound(evt.SagaId, evt.GetType().Name);
				}

				return;
			}
		}

        // Activate without invoking the handler so recovery uses the SAME constructor-selected store.
        var saga = ActivatorUtilities.CreateInstance<TSaga>(serviceProvider, sagaState);
        saga.AttachTimerServices(serviceProvider);
        var timerRecovery = await _ordinaryTimerRecovery.PairAsync(sagaState, saga.TimeoutStore, cancellationToken).ConfigureAwait(false);
        var recoveredTimerJournal = sagaState.PendingTimerRecovery is not null;
        if (!await _ordinaryTimerRecovery.RecoverAsync(sagaState, timerRecovery, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        // Recovery may rotate the first-incarnation receiver token and acknowledge the state.
        // Pair again before handler/new intent capture, never rebase an already persisted journal.
        if (recoveredTimerJournal)
        {
            timerRecovery = await _ordinaryTimerRecovery.PairAsync(sagaState, saga.TimeoutStore, cancellationToken).ConfigureAwait(false);
        }
        if (!await _ordinaryTimerRecovery.ValidateDeliveryAsync(messageContext, sagaState, timerRecovery, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

		// A saga that was ALREADY completed before this event does not process further events
		// (SagaState.Completed contract). Skip without re-persisting, which also avoids a spurious version
		// bump/overwrite on a finished workflow. This is checked at load time, so the event that itself
		// completes the saga still proceeds and persists its completion below.
		if (sagaState.Completed)
		{
			LogSagaAlreadyCompleted(evt.SagaId, evt.GetType().Name);
			return;
		}

		// THE SAGA IS STOPPED AT A STEP NOBODY HAS ESTABLISHED THE EFFECT OF, so it cannot advance and no
		// handler can make it. The delivery is DECLINED rather than handled: nothing is recorded, nothing
		// is saved, the event stays deliverable, and the saga middleware reports the dispatch unsuccessful
		// so the consumer's own retry policy carries it to their dead-letter path.
		//
		// This is here rather than left to the handler because the step runner's outcome is a value a
		// handler can ignore -- a switch written before this outcome existed falls through to its default,
		// which is the expected consequence of widening the set and not a consumer mistake. A handler that
		// ignores it would otherwise report the event handled, the coordinator would mark it processed and
		// retire the message identity, and a permanently stuck saga would be indistinguishable from a
		// healthy one. Declining is loud and bounded by the consumer's retry policy; the alternative is
		// unbounded and invisible.
		if (sagaState.UnresumableStep is { } stopped && sagaState.UnresumableStepEffectEstablishedBy is null)
		{
			LogSagaStoppedAtUnresumableStep(evt.SagaId, stopped);
			saga.MarkEventDeclined();

			return;
		}


		// Hand the saga the context it is handling under, so the commands and events it emits can be
		// correlated as children of this one. Previously read from a flow-local static inside the saga.
		saga.HandlingContext = messageContext;

		// The save the step runner asks for before each declared step, and a compensation pass before its
		// first undo. It is the same sequence as the save after the handler: state, then buffered timers,
		// then buffered messages. The event is not marked processed by it, so a delivery that ends here is
		// offered again and continues from what this stored.
		saga.StateCheckpoint = async ct =>
		{
			var appliedBatch = sagaState.LastTimerRecoveryBatchId;

			if (!await _ordinaryTimerRecovery.SaveAndApplyAsync(sagaState, saga, timerRecovery, false,
				ct, started, false).ConfigureAwait(false))
			{
				throw new InvalidOperationException(
					$"Saga '{sagaState.SagaId}' could not store its progress: its timer journal was "
					+ "superseded. Nothing further has run.");
			}

			started = false;

			// This save applied a timer journal, which moves the receiver's fence. A later save in this
			// handler that carries new timer intents must present the fence as it is now, exactly as the
			// load path pairs again after recovering a journal.
			if (sagaState.LastTimerRecoveryBatchId != appliedBatch)
			{
				timerRecovery = await _ordinaryTimerRecovery.PairAsync(sagaState, saga.TimeoutStore, ct).ConfigureAwait(false);
			}

			await saga.FlushPendingTimerIntentsAsync(ct).ConfigureAwait(false);
			await saga.FlushPendingDispatchesAsync(ct).ConfigureAwait(false);
		};

		// DEDUP: ask whether this event was ALREADY processed, but do not record it yet.
		//
		// The mark used to be taken here, before the handler ran, and persisted by the SaveAsync below
		// regardless of what the handler did. A handler guarded by a condition returns without acting
		// when that condition is false, and the coordinator could not tell that from a handler that
		// ran -- so a message arriving BEFORE its guard was satisfiable was recorded as processed and
		// permanently retired. It was never redelivered, no error was raised, and nothing downstream
		// could detect it.
		//
		// An event is now marked processed IF AND ONLY IF a handler acted on it.
		//
		// REPLAY IDENTITY IS A PROPERTY OF THE DELIVERY, NOT OF THE PAYLOAD. It is the envelope message
		// id, which every send stamps. It is NOT derived from the event type, the saga id and the step id:
		// that derivation collapsed two distinct deliveries onto one key whenever they shared those three
		// terms — which every event of one type reaching one saga does when no step id is set — and the
		// second was then discarded as a duplicate and never executed.
		//
		// A delivery with NO message id is UNDEDUPLICABLE. That is a third state, not a duplicate and not
		// a first delivery, and it is not collapsed into either: the event is processed, nothing is
		// recorded, and the refusal to deduplicate is reported rather than passed off as an all-clear.
		var eventId = messageContext.MessageId is { Length: > 0 } messageId ? ReplayKeyPrefix + messageId : null;

		if (eventId is null)
		{
			RecordUndeduplicableDelivery(evt.GetType());
		}
		else if (sagaState.HasProcessedEvent(eventId))
		{
			LogDuplicateEventSkipped(evt.SagaId, eventId);

			return;
		}

		// Check for ISagaTimeout<TEvent> strongly-typed handler first.
		// If the saga implements ISagaTimeout<T> for this event type, use the timeout handler.
		// Otherwise, fall through to the general HandleAsync path.
		SagaEventOutcome outcome;
		try
		{
			if (TryInvokeTimeoutHandler(saga, evt, cancellationToken, out var timeoutTask, out var timeoutMeasurement))
			{
				using (timeoutMeasurement)
				{
					await timeoutTask.ConfigureAwait(false);
				}

				// A timeout handler that ran to completion acted, by construction: there is no guard on
				// that path for it to decline under.
				outcome = SagaEventOutcome.Handled;
			}
			else
			{
				if (!saga.HandlesEvent(evt))
				{
					LogSagaNotHandled(evt.SagaId, evt.GetType().Name);

					return;
				}

				using (Excalibur.Saga.Telemetry.SagaHandlerTelemetry.MeasureHandler(typeof(TSaga).Name))
				{
					outcome = await saga.HandleAsync(evt, cancellationToken).ConfigureAwait(false);
				}
			}
		}
		catch (Exception) when (saga.CompensationUnsettled)
		{
			// A COMPENSATION PASS RAN AND ENDED IN FAILURE. The undos that succeeded have left the state
			// and the ones that did not are still on it, and that is only true of the stored saga if this
			// state is saved. Letting the failure escape first would discard it: the redelivery would
			// reload every obligation and re-run the undos that already succeeded.
			//
			// So the state is saved and what the pass buffered is flushed, in the same order as for a
			// handled event below, and THEN the failure propagates. The event is deliberately not marked
			// processed: it failed, and the redelivery is what retries the undos still owed.
			//
			// NOT UNDER THE HANDLER'S TOKEN. A pass that ends because that token was cancelled arrives
			// here with it already cancelled, and a save issued under it is refused before it starts: the
			// undos that succeeded would stay recorded as owed, and the refusal would replace the failure
			// being reported.
			if (await _ordinaryTimerRecovery.SaveAndApplyAsync(sagaState, saga, timerRecovery, false,
				CancellationToken.None, started, sagaState.Completed).ConfigureAwait(false))
			{
				await saga.FlushPendingTimerIntentsAsync(CancellationToken.None).ConfigureAwait(false);
				await saga.FlushPendingDispatchesAsync(CancellationToken.None).ConfigureAwait(false);
			}

			throw;
		}

		if (outcome != SagaEventOutcome.Handled)
		{
			// The saga declined under its own guard. Nothing was done, so nothing is recorded and
			// nothing is saved: the event stays deliverable. Deferred, not discarded -- and it is only
			// deferred if the delivery is NOT acknowledged, so the decline is left on the context for
			// the saga middleware, which reports the dispatch as unsuccessful.
			LogEventDeclinedBySaga(evt.SagaId, evt.GetType().Name);
			saga.MarkEventDeclined();

			return;
		}

		// The handler acted, so the event is now genuinely processed. Recorded here and persisted by
		// the SaveAsync below, together with the state the handler produced. An undeduplicable delivery
		// records nothing: a set entry it could not key correctly would guard the wrong deliveries.
        var dedupEntryEvicted = eventId is not null
            && SagaDeduplicationDiagnostics.MarkProcessed(sagaState, eventId);

		// A delivered owned timer that a handler acted on is CONSUMED, in the same commit as that state: the
		// receiver then reports any redelivery of it obsolete (so it cannot run again once the dedup entry
		// above is evicted), and it can drop the timer's authority instead of keeping it forever.
		if (SagaOrdinaryTimerRecovery.DeliveredTimeoutId(messageContext, timerRecovery) is { } consumedTimeout)
		{
			saga.ConsumeDeliveredTimeout(consumedTimeout);
		}

		// Store-owns-increment (optimistic concurrency,): SagaState.Version is the loaded token; the
		// store compares it and persists the bump (writing the new version back), throwing ConcurrencyException if
		// another handler advanced the saga since we loaded it. No caller version arithmetic.
        if (!await _ordinaryTimerRecovery.SaveAndApplyAsync(sagaState, saga, timerRecovery, dedupEntryEvicted,
            cancellationToken, started, sagaState.Completed).ConfigureAwait(false))
        {
            return;
        }

		// Save-then-apply, and timers BEFORE messages. A timer row is durable state the saga's own
		// committed state references; a dispatched message is an external effect that can come back as a
		// new delivery. Applying a schedule after the dispatch would let a reply-driven cancel run against
		// a row that does not exist yet -- the cancel finds nothing, and the schedule then lands as an
		// orphan nothing can ever retire.
		await saga.FlushPendingTimerIntentsAsync(cancellationToken).ConfigureAwait(false);

		// Save-then-dispatch: the saga buffered the commands/events it emitted during HandleAsync;
		// now that its state is durably persisted, flush them in emit order. A SaveAsync failure above throws
		// before reaching here -> nothing was dispatched, and the messages re-buffer on the next delivery.
		await saga.FlushPendingDispatchesAsync(cancellationToken).ConfigureAwait(false);

		if (saga.IsCompleted)
		{
			LogSagaCompleted(evt.SagaId);
		}
	}

	/// <summary>
	/// Decides which saga instance a message belongs to: the declared correlation when there is one, the
	/// identifier the message carries otherwise.
	/// </summary>
	/// <param name="sagaType">The saga type being routed to.</param>
	/// <param name="evt">The incoming saga event.</param>
	/// <returns>The saga identifier to load.</returns>
	/// <exception cref="FormatException">
	/// Thrown when no correlation is declared and the identifier on the message is not a GUID.
	/// </exception>
	/// <remarks>
	/// The registry is resolved per call rather than cached in a field, matching how this coordinator
	/// already reaches its other optional collaborators. It is a dictionary lookup over a singleton, so
	/// the cost is a service resolution on a path that is about to do a store round trip.
	/// </remarks>
	private Guid ResolveSagaId(Type sagaType, ISagaEvent evt)
	{
		var registry = serviceProvider.GetService<ISagaCorrelationRegistry>();

		if (registry is not null && registry.TryResolveSagaId(sagaType, evt, out var correlated))
		{
			return correlated;
		}

		// No correlation declared for this saga and message type. The identifier on the message is the
		// only thing that can locate the instance, exactly as before correlation existed -- and a
		// malformed one still throws here rather than being coerced into something loadable.
		return Guid.Parse(evt.SagaId);
	}

	/// <summary>
	/// Attempts to invoke a strongly-typed timeout handler (<see cref="ISagaTimeout{TMessage}"/>)
	/// on the saga for the given event. Returns true if the saga implements the timeout handler
	/// interface for this event type.
	/// </summary>
	/// <param name="saga">The saga instance.</param>
	/// <param name="evt">The event that may be a timeout message.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <param name="task">The task from the timeout handler invocation, or null if not handled.</param>
    /// <param name="measurement">The measurement to dispose after the returned task completes.</param>
	/// <returns>True if a timeout handler was found and invoked; false otherwise.</returns>
	[RequiresUnreferencedCode("Uses reflection to resolve ISagaTimeout<T> interface and invoke HandleTimeoutAsync")]
	[RequiresDynamicCode("Uses MakeGenericType with runtime event types")]
	private static bool TryInvokeTimeoutHandler(
		object saga,
		ISagaEvent evt,
		CancellationToken cancellationToken,
		[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Task? task,
        out Excalibur.Saga.Telemetry.SagaHandlerTelemetry.HandlerMeasurement measurement)
	{
		var sagaType = saga.GetType();
		var evtType = evt.GetType();
		var cacheKey = (sagaType, evtType);

		// Check cache for the HandleTimeoutAsync method (null = not a timeout handler)
		if (!TimeoutHandlerCache.TryGetValue(cacheKey, out var method))
		{
			var timeoutInterfaceType = typeof(ISagaTimeout<>).MakeGenericType(evtType);

			if (timeoutInterfaceType.IsAssignableFrom(sagaType))
			{
				method = timeoutInterfaceType.GetMethod(nameof(ISagaTimeout<>.HandleTimeoutAsync));
			}

			// Cache the result (null means "not a timeout handler for this event type")
			if (TimeoutHandlerCache.Count < MaxCacheEntries)
			{
				TimeoutHandlerCache.TryAdd(cacheKey, method);
			}
		}

		if (method is null)
		{
			measurement = default;
			task = null;
			return false;
		}

        measurement = Excalibur.Saga.Telemetry.SagaHandlerTelemetry.MeasureHandler(sagaType.Name);
        try
        {
            task = (Task)method.Invoke(saga, [evt, cancellationToken])!;
        }
        catch
        {
            measurement.Dispose();
            throw;
        }
		return true;
	}

	/// <summary>
	/// Reports that a delivery carried no message identity and was therefore processed WITHOUT replay
	/// protection: the counter increments per delivery, the warning is emitted once per event type.
	/// </summary>
	/// <remarks>
	/// The split is deliberate. A warning per delivery would be unreadable for a producer that never
	/// sends an id, and a warning only on the first would leave a persistent source invisible after
	/// startup — so the log names the type once and the counter carries the volume.
	/// </remarks>
	/// <param name="eventType">The runtime type of the event that arrived without an identity.</param>
	private void RecordUndeduplicableDelivery(Type eventType)
	{
		// FullName is null only for open generic parameters, which an event instance's type is never.
		var eventTypeName = eventType.FullName ?? eventType.Name;

		UndeduplicableDeliveries.Add(1, new KeyValuePair<string, object?>("event_type", eventTypeName));

		if (_warnedUndeduplicableTypes.TryAdd(eventType, 0))
		{
			LogUndeduplicableDelivery(eventTypeName);
		}
	}

	// Source-generated logging methods
	// A not-found continuation is NOT a compensation event. This carried
	// SagaStepFailedStartingCompensation, so an operator alerting on the compensation identifier
	// received not-found events instead, and one alerting on the not-found identifier never saw the
	// coordinator's own fallback. The identifier below is the one the registered not-found handler
	// already uses for the same occurrence.
	[LoggerMessage(SagaEventId.SagaStateNotFound, LogLevel.Warning,
		"Saga {SagaId} not found for event {EventType}.")]
	private partial void LogSagaNotFound(string sagaId, string eventType);

	[LoggerMessage(SagaEventId.SagaStepExecuting, LogLevel.Warning,
		"Saga {SagaId} does not handle event {EventType}.")]
	private partial void LogSagaNotHandled(string sagaId, string eventType);

	/// <summary>Records that the saga declined an event under its own guard.</summary>
	/// <remarks>
	/// Information, not Warning: declining is a NORMAL outcome for a message that arrived before the
	/// saga was ready for it, and warning on it would train an operator to ignore the line. It is not
	/// Debug either, because the default minimum level is Information and this is the only signal that
	/// the event was deferred rather than handled.
	/// </remarks>
	/// <param name="sagaId">The saga that declined.</param>
	/// <param name="eventType">The event type it declined.</param>
	[LoggerMessage(SagaEventId.SagaEventDeclined, LogLevel.Information,
		"Saga {SagaId} declined event {EventType} under its handler guard. The event was NOT recorded as "
		+ "processed and remains deliverable.")]
	private partial void LogEventDeclinedBySaga(string sagaId, string eventType);

	[LoggerMessage(SagaEventId.SagaCompensationCompleted, LogLevel.Information,
		"Saga {SagaId} completed and persisted.")]
	private partial void LogSagaCompleted(string sagaId);

	[LoggerMessage(SagaEventId.SagaExecutionStarting, LogLevel.Warning,
		"No saga registered for event type {EventType}")]
	private partial void LogNoSagaRegistered(string eventType);

	[LoggerMessage(SagaEventId.SagaExecutionFailed, LogLevel.Error,
		"No saga metadata configured for saga type {SagaType}")]
	private partial void LogNoSagaMetadata(string sagaType);

	[LoggerMessage(SagaEventId.SagaDuplicateEventSkipped, LogLevel.Information,
		"Saga {SagaId} skipped duplicate event {EventId} (idempotent replay protection)")]
	private partial void LogDuplicateEventSkipped(string sagaId, string eventId);

	[LoggerMessage(SagaEventId.SagaAlreadyCompletedEventSkipped, LogLevel.Information,
		"Saga {SagaId} already completed; skipping event {EventType}.")]
	private partial void LogSagaAlreadyCompleted(string sagaId, string eventType);

	[LoggerMessage(SagaEventId.SagaStepUnresumable, LogLevel.Error,
		"Saga {SagaId} is stopped at step {StepName}, which can be neither resumed nor undone, and no one "
		+ "has established what that step did. The delivery is declined rather than handled, so it stays "
		+ "deliverable and reaches the dead-letter path. The saga needs an operator")]
	private partial void LogSagaStoppedAtUnresumableStep(string sagaId, string stepName);

	/// <summary>Records that replay protection could not be applied to a delivery, once per event type.</summary>
	/// <remarks>
	/// Warning, not Information: the saga is running without the replay protection it normally has, and
	/// the remedy is on the producer's side. It is not an error either — processing the event is the ruled
	/// behaviour, because refusing it would make the framework unusable with producers a consumer does not
	/// control, and inventing an identity is the defect this replaced.
	/// </remarks>
	/// <param name="eventType">The event type whose deliveries carry no message identity.</param>
	[LoggerMessage(SagaEventId.SagaEventUndeduplicable, LogLevel.Warning,
		"Saga events of type {EventType} arrive with no message identity, so replay protection cannot be "
		+ "applied to them: they are processed and NOT deduplicated, and a redelivery WILL run the step "
		+ "again. Saga handlers for this type must be idempotent. This is logged once per event type; see "
		+ "the excalibur.saga.undeduplicable_deliveries counter for the volume.")]
	private partial void LogUndeduplicableDelivery(string eventType);
}
