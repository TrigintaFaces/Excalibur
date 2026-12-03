// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Globalization;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace Excalibur.Workflows;

/// <summary>
/// The deterministic replay boundary for one episode of one workflow instance. It journals each operation
/// on first execution, returns the recorded result on replay, and PARKS the body when an operation must
/// wait: the wait is journaled, the suspension is signalled to the executor, and the operation returns a
/// task that never completes. Nothing is thrown, so a body cannot catch a suspension.
/// </summary>
internal sealed class WorkflowReplayContext : IWorkflowContext
{
    private readonly string _instanceId;
    private readonly string _tenantId;
    private readonly IEventStore _eventStore;
    private readonly EventDataEncoder _encoder;
    private readonly ActivityRegistry _activityRegistry;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private readonly System.Text.Json.JsonSerializerOptions _payloadOptions;
    private readonly bool _captureActivityFailureDetails;
    private readonly IWorkflowSignalInbox _signalInbox;
    private readonly long _fencingToken;
    private readonly DateTimeOffset _storeNow;
    private readonly TaskCompletionSource _suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _readOnly;
    private readonly IChildWorkflowHost _children;
    private readonly Dictionary<int, ChildWorkflowScheduled> _childScheduledByStep = [];
    private readonly Dictionary<int, ChildWorkflowCompleted> _childCompletedByStep = [];
    private readonly Dictionary<string, Func<object?>> _queryHandlers = new(StringComparer.Ordinal);

    // Stored in place of a failed activity's exception message when detail capture is opted out, so
    // PII/secret-bearing exception text is never durably journaled.
    private const string RedactedActivityFailure = "[redacted]";

    // Journal indexed by step ordinal once in the constructor (O(n)), so each replayed step is an O(1)
    // lookup rather than a full-history scan per step.
    private readonly Dictionary<int, ActivityCompleted> _completedByStep = [];
    private readonly Dictionary<int, ActivityFailed> _failedByStep = [];
    private readonly Dictionary<int, TimerCreated> _timerCreatedByStep = [];
    private readonly Dictionary<int, WorkflowTimeRead> _timeReadByStep = [];
    private readonly Dictionary<int, WorkflowGuidCreated> _guidByStep = [];
    private readonly Dictionary<int, SignalReceived> _signalByStep = [];
    private readonly HashSet<int> _awaitedSteps = [];
    private readonly HashSet<int> _scheduledSteps = [];
    private readonly Dictionary<int, int> _attemptsByStep = [];
    private readonly Dictionary<int, int> _failuresByStep = [];
    private readonly Dictionary<int, ActivityAttemptFailed> _lastFailureByStep = [];
    private readonly HashSet<int> _firedTimerSteps = [];

    // Signal ids already consumed by a journaled SignalReceived: never consumed again.
    private readonly HashSet<string> _consumedSignalIds = new(StringComparer.Ordinal);

    // The recorded operation label at each journaled step, to detect a body that diverges from its journal.
    private readonly Dictionary<int, string> _recordedOperationByStep = [];

    // Set by the first journal or serialization fault. Once set, the journal may not hold what the body
    // believes happened, so no later operation is allowed to record anything on top of it.
    private Exception? _fault;
    private int _activityCursor;
    private long _version;
    private int _busy;

    internal WorkflowReplayContext(
        WorkflowIndexClaim claim,
        IReadOnlyList<WorkflowJournalEvent> history,
        long currentVersion,
        IEventStore eventStore,
        EventDataEncoder encoder,
        ActivityRegistry activityRegistry,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        System.Text.Json.JsonSerializerOptions payloadOptions,
        bool captureActivityFailureDetails,
        IWorkflowSignalInbox signalInbox,
        IChildWorkflowHost children,
        bool readOnly)
    {
        _children = children;
        _readOnly = readOnly;
        _instanceId = claim.Key.InstanceId;
        _tenantId = claim.Key.TenantId;
        _fencingToken = claim.FencingToken;
        _storeNow = claim.StoreNow;
        _version = currentVersion;
        _eventStore = eventStore;
        _encoder = encoder;
        _activityRegistry = activityRegistry;
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider;
        _payloadOptions = payloadOptions;
        _captureActivityFailureDetails = captureActivityFailureDetails;
        _signalInbox = signalInbox;

        foreach (var journaled in history)
        {
            switch (journaled)
            {
                case ActivityScheduled scheduled:
                    _scheduledSteps.Add(scheduled.StepOrdinal);
                    _attemptsByStep[scheduled.StepOrdinal] = 1;
                    _recordedOperationByStep.TryAdd(scheduled.StepOrdinal, ActivityOperation(scheduled.ActivityName));
                    break;
                case ActivityAttemptStarted attempt:
                    _attemptsByStep[attempt.StepOrdinal] = attempt.Attempt;
                    break;
                case ActivityAttemptFailed attemptFailed:
                    _failuresByStep[attemptFailed.StepOrdinal] = _failuresByStep.GetValueOrDefault(attemptFailed.StepOrdinal) + 1;
                    _lastFailureByStep[attemptFailed.StepOrdinal] = attemptFailed;
                    break;
                case ActivityCompleted completed:
                    _completedByStep[completed.StepOrdinal] = completed;
                    _recordedOperationByStep.TryAdd(completed.StepOrdinal, ActivityOperation(completed.ActivityName));
                    break;
                case ActivityFailed failed:
                    _failedByStep[failed.StepOrdinal] = failed;
                    _recordedOperationByStep.TryAdd(failed.StepOrdinal, ActivityOperation(failed.ActivityName));
                    break;
                case TimerCreated created:
                    _timerCreatedByStep[created.StepOrdinal] = created;
                    _recordedOperationByStep.TryAdd(created.StepOrdinal, TimerOperation);
                    break;
                case TimerFired fired:
                    _firedTimerSteps.Add(fired.StepOrdinal);
                    _recordedOperationByStep.TryAdd(fired.StepOrdinal, TimerOperation);
                    break;
                case WorkflowTimeRead timeRead:
                    _timeReadByStep[timeRead.StepOrdinal] = timeRead;
                    _recordedOperationByStep.TryAdd(timeRead.StepOrdinal, UtcNowOperation);
                    break;
                case WorkflowGuidCreated guidCreated:
                    _guidByStep[guidCreated.StepOrdinal] = guidCreated;
                    _recordedOperationByStep.TryAdd(guidCreated.StepOrdinal, NewGuidOperation);
                    break;
                case SignalAwaited awaited:
                    _awaitedSteps.Add(awaited.StepOrdinal);
                    _recordedOperationByStep.TryAdd(awaited.StepOrdinal, SignalOperation(awaited.SignalName));
                    break;
                case SignalReceived signal:
                    _signalByStep[signal.StepOrdinal] = signal;
                    _consumedSignalIds.Add(signal.SignalId);
                    _recordedOperationByStep.TryAdd(signal.StepOrdinal, SignalOperation(signal.SignalName));
                    break;
                case ChildWorkflowScheduled child:
                    _childScheduledByStep[child.StepOrdinal] = child;
                    _recordedOperationByStep.TryAdd(child.StepOrdinal, ChildOperation(child.WorkflowName));
                    break;
                case ChildWorkflowCompleted childDone:
                    _childCompletedByStep[childDone.StepOrdinal] = childDone;
                    break;
                default:
                    break;
            }
        }
    }

    private const string TimerOperation = "timer";
    private const string UtcNowOperation = "utcnow";
    private const string NewGuidOperation = "newguid";

    private static string ActivityOperation(string activityName) => $"activity:{activityName}";

    private static string SignalOperation(string signalName) => $"signal:{signalName}";

    private static string ChildOperation(string workflowName) => $"child:{workflowName}";

    /// <summary>The identifier of the child an instance starts at a step: a pure function of both.</summary>
    internal static string ChildId(string instanceId, int step) =>
        string.Concat(instanceId, "!", step.ToString(CultureInfo.InvariantCulture));

    /// <summary>Gets the handler the replay registered for a query, if any.</summary>
    internal bool TryGetQueryHandler(string queryName, out Func<object?> handler) =>
        _queryHandlers.TryGetValue(queryName, out handler!);

    /// <summary>Gets the journal version this context has advanced to.</summary>
    internal long Version => _version;

    /// <summary>Gets the first journal or serialization fault of this execution, if any.</summary>
    internal Exception? Fault => _fault;

    /// <summary>Gets a task that completes when the body parks on an operation that must wait.</summary>
    internal Task Suspended => _suspended.Task;

    /// <summary>Gets a value indicating whether the body has parked.</summary>
    internal bool IsSuspended { get; private set; }

    /// <summary>Gets when the parked instance is next due, or <see langword="null"/> when only a wake can make it due.</summary>
    internal DateTimeOffset? WakeAt { get; private set; }

    /// <summary>Gets the continue-as-new the body asked for, if any.</summary>
    internal (object Input, bool UseLatestDefinition)? ContinueAsNewRequest { get; private set; }

    /// <inheritdoc/>
    public async ValueTask<TResult> CallActivityAsync<TResult>(
        string activityName,
        object input,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activityName);
        ArgumentNullException.ThrowIfNull(input);

        using var guard = EnterExclusive();

        var step = _activityCursor++;
        EnsureRecordedOperation(step, ActivityOperation(activityName));

        // Replay short-circuit: a journaled completion/failure at this step is authoritative.
        if (_completedByStep.TryGetValue(step, out var completed))
        {
            return WorkflowPayloadSerializer.Deserialize<TResult>(completed.ResultJson, _payloadOptions);
        }

        if (_failedByStep.TryGetValue(step, out var failed))
        {
            throw new WorkflowActivityException(activityName, step, failed.Error);
        }

        var descriptor = _activityRegistry.Resolve(activityName);

        // A retry whose time has not come, by the store's clock: park until it has.
        if (_lastFailureByStep.TryGetValue(step, out var lastFailure)
            && lastFailure.Attempt == _attemptsByStep.GetValueOrDefault(step)
            && lastFailure.RetryAt > _storeNow)
        {
            return await Park<TResult>(lastFailure.RetryAt).ConfigureAwait(false);
        }

        using var span = WorkflowActivitySource.Source.StartActivity(
            WorkflowActivitySource.ActivitySpanName,
            ActivityKind.Internal);
        span?.SetTag(WorkflowActivitySource.ActivityNameTag, activityName);
        span?.SetTag(WorkflowActivitySource.InstanceIdTag, _instanceId);
        span?.SetTag(WorkflowActivitySource.StepOrdinalTag, step);

        // A result that can never be journaled must be refused BEFORE the effect runs; afterwards every
        // resume would repeat the effect and fail again.
        try
        {
            _ = _payloadOptions.GetTypeInfo(typeof(TResult));
        }
        catch (Exception ex)
        {
            // A configuration fault a deploy can fix, not a business outcome: retry, never fail.
            _fault ??= ex;
            throw;
        }

        // Claim the attempt in the journal BEFORE invoking. The append is conditional on the version this
        // episode observed, so of two episodes holding the same prefix only one invokes; it carries this
        // episode's fencing token, which every later episode exceeds.
        int attempt;
        if (!_scheduledSteps.Contains(step))
        {
            await AppendAsync(
                new ActivityScheduled { ActivityName = activityName, StepOrdinal = step, FencingToken = _fencingToken },
                cancellationToken).ConfigureAwait(false);
            _scheduledSteps.Add(step);
            attempt = 1;
        }
        else
        {
            attempt = _attemptsByStep.GetValueOrDefault(step, 1) + 1;
            await AppendAsync(
                new ActivityAttemptStarted
                {
                    ActivityName = activityName,
                    StepOrdinal = step,
                    Attempt = attempt,
                    FencingToken = _fencingToken,
                },
                cancellationToken).ConfigureAwait(false);
        }

        _attemptsByStep[step] = attempt;
        var activityContext = new WorkflowActivityContext(
            _tenantId,
            _instanceId,
            step,
            attempt,
            SegmentedKey.Compose(_tenantId, _instanceId, step.ToString(CultureInfo.InvariantCulture)));

        object? result;
        try
        {
            // Only the activity itself is guarded. A serialization or journal fault after it returned is
            // not an activity failure: it propagates unjournaled and the step is attempted again.
            result = await InvokeAttemptAsync(descriptor, input, activityContext, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not WorkflowActivityException and not OperationCanceledException)
        {
            var retryAt = await RecordFailureAsync(descriptor, step, attempt, ex, cancellationToken).ConfigureAwait(false);
            return await Park<TResult>(retryAt).ConfigureAwait(false);
        }

        string? resultJson;
        try
        {
            resultJson = WorkflowPayloadSerializer.SerializeAs(result, typeof(TResult), _payloadOptions);
        }
        catch (Exception ex)
        {
            _fault ??= ex;
            throw;
        }

        await AppendAsync(
            new ActivityCompleted { ActivityName = activityName, StepOrdinal = step, ResultJson = resultJson },
            cancellationToken).ConfigureAwait(false);

        return result is null ? default! : (TResult)result;
    }

    // Runs one attempt. An attempt that outlives its timeout is cancelled and surfaces as a TimeoutException,
    // which the caller records as a failed attempt like any other; the episode's own cancellation stays OCE.
    private async ValueTask<object?> InvokeAttemptAsync(
        ActivityDescriptor descriptor,
        object input,
        WorkflowActivityContext context,
        CancellationToken cancellationToken)
    {
        var policy = descriptor.RetryPolicy;
        if (policy.AttemptTimeout is null && policy.HeartbeatTimeout is null)
        {
            return await descriptor.Invoker(_serviceProvider, input, context, cancellationToken).ConfigureAwait(false);
        }

        // Both timers run on the registered clock; a heartbeat pushes its timer back by a full period.
        using var timeout = policy.AttemptTimeout is { } limit ? new CancellationTokenSource(limit, _timeProvider) : null;
        using var heartbeat = policy.HeartbeatTimeout is { } beat ? new CancellationTokenSource(beat, _timeProvider) : null;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout?.Token ?? CancellationToken.None, heartbeat?.Token ?? CancellationToken.None);
        var observed = heartbeat is null ? context : context with
        {
            HeartbeatSink = () =>
            {
                try
                {
                    heartbeat.CancelAfter(policy.HeartbeatTimeout!.Value);
                }
                catch (ObjectDisposedException)
                {
                    // A heartbeat after the attempt ended is meaningless.
                }
            },
        };

        try
        {
            return await descriptor.Invoker(_serviceProvider, input, observed, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested
            && (timeout?.IsCancellationRequested == true || heartbeat?.IsCancellationRequested == true))
        {
            var which = timeout?.IsCancellationRequested == true
                ? $"its timeout of {policy.AttemptTimeout}"
                : $"its heartbeat timeout of {policy.HeartbeatTimeout} without a heartbeat";
            throw new TimeoutException(
                $"Activity '{descriptor.Name}' attempt {context.Attempt.ToString(CultureInfo.InvariantCulture)} exceeded {which}.",
                ex);
        }
    }

    // Below the retry limit: journals ActivityAttemptFailed and returns when the next attempt is due.
    // At the limit: journals ActivityFailed and throws the business failure into the body.
    private async ValueTask<DateTimeOffset> RecordFailureAsync(
        ActivityDescriptor descriptor,
        int step,
        int attempt,
        Exception error,
        CancellationToken cancellationToken)
    {
        // The message is journaled durably; withhold it when detail capture is opted out.
        var journaledError = _captureActivityFailureDetails ? error.Message : RedactedActivityFailure;
        var failures = _failuresByStep.GetValueOrDefault(step) + 1;
        if (failures < descriptor.RetryPolicy.MaxAttempts)
        {
            var retryAt = _timeProvider.GetUtcNow() + descriptor.RetryPolicy.DelayAfter(failures);
            await AppendAsync(
                new ActivityAttemptFailed
                {
                    ActivityName = descriptor.Name,
                    StepOrdinal = step,
                    Attempt = attempt,
                    RetryAt = retryAt,
                    Error = journaledError,
                },
                cancellationToken).ConfigureAwait(false);
            return retryAt;
        }

        await AppendAsync(
            new ActivityFailed { ActivityName = descriptor.Name, StepOrdinal = step, Error = journaledError },
            cancellationToken).ConfigureAwait(false);
        throw new WorkflowActivityException(descriptor.Name, step, error.Message, error);
    }

    /// <inheritdoc/>
    public async ValueTask CreateTimerAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var guard = EnterExclusive();

        var step = _activityCursor++;
        EnsureRecordedOperation(step, TimerOperation);

        if (_firedTimerSteps.Contains(step))
        {
            return;
        }

        using var span = WorkflowActivitySource.Source.StartActivity(
            WorkflowActivitySource.TimerSpanName,
            ActivityKind.Internal);
        span?.SetTag(WorkflowActivitySource.InstanceIdTag, _instanceId);
        span?.SetTag(WorkflowActivitySource.StepOrdinalTag, step);

        // The due time is anchored to the recorded creation instant, so every replay sees one deadline.
        if (!_timerCreatedByStep.TryGetValue(step, out var created))
        {
            created = (TimerCreated)await AppendAsync(
                new TimerCreated { Delay = delay, StepOrdinal = step },
                cancellationToken).ConfigureAwait(false);
            _timerCreatedByStep[step] = created;
        }

        // Due by the store's clock at claim: fire. Not due: park until it is. The firing is a conditional
        // append, so two episodes that both find it due journal exactly one TimerFired.
        var due = created.OccurredAt + created.Delay;
        if (created.Delay > TimeSpan.Zero && due > _storeNow)
        {
            await Park<bool>(due).ConfigureAwait(false);
            return;
        }

        await AppendAsync(new TimerFired { StepOrdinal = step }, cancellationToken).ConfigureAwait(false);
        _firedTimerSteps.Add(step);
    }

    /// <inheritdoc/>
    public async ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)
    {
        using var guard = EnterExclusive();

        var step = _activityCursor++;
        EnsureRecordedOperation(step, UtcNowOperation);

        if (_timeReadByStep.TryGetValue(step, out var recorded))
        {
            return recorded.OccurredAt;
        }

        var stamped = (WorkflowTimeRead)await AppendAsync(
            new WorkflowTimeRead { StepOrdinal = step },
            cancellationToken).ConfigureAwait(false);

        return stamped.OccurredAt;
    }

    /// <inheritdoc/>
    public async ValueTask<Guid> NewGuidAsync(CancellationToken cancellationToken)
    {
        using var guard = EnterExclusive();

        var step = _activityCursor++;
        EnsureRecordedOperation(step, NewGuidOperation);

        if (_guidByStep.TryGetValue(step, out var recorded))
        {
            return Guid.ParseExact(recorded.Value, "N");
        }

        // A workflow business identifier (the deterministic replacement for Guid.NewGuid()), not key material.
        var value = Guid.NewGuid();
        await AppendAsync(
            new WorkflowGuidCreated { StepOrdinal = step, Value = value.ToString("N") },
            cancellationToken).ConfigureAwait(false);

        return value;
    }

    /// <inheritdoc/>
    public async ValueTask<TResult> WaitForSignalAsync<TResult>(
        string signalName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signalName);

        using var guard = EnterExclusive();

        var step = _activityCursor++;
        EnsureRecordedOperation(step, SignalOperation(signalName));

        if (_signalByStep.TryGetValue(step, out var recorded))
        {
            return WorkflowPayloadSerializer.Deserialize<TResult>(recorded.PayloadJson, _payloadOptions);
        }

        if (!_awaitedSteps.Contains(step))
        {
            await AppendAsync(new SignalAwaited { SignalName = signalName, StepOrdinal = step }, cancellationToken)
                .ConfigureAwait(false);
            _awaitedSteps.Add(step);
        }

        // Consume the earliest not-yet-consumed admitted signal with this name, at this step ordinal.
        var entries = await _signalInbox.DrainAsync(_instanceId, cancellationToken).ConfigureAwait(false);

        // Signals the journal already records as consumed: left behind by an episode that ended between
        // its SignalReceived append and the delete, or redelivered after their delete.
        var consumed = entries.Where(e => _consumedSignalIds.Contains(e.SignalId)).Select(e => e.SignalId).ToList();
        foreach (var entry in entries)
        {
            if (string.Equals(entry.SignalName, signalName, StringComparison.Ordinal)
                && !_consumedSignalIds.Contains(entry.SignalId))
            {
                await AppendAsync(
                    new SignalReceived
                    {
                        SignalName = signalName,
                        SignalId = entry.SignalId,
                        StepOrdinal = step,
                        PayloadJson = entry.PayloadJson,
                    },
                    cancellationToken).ConfigureAwait(false);

                _consumedSignalIds.Add(entry.SignalId);

                // Only now, with SignalReceived durable, may the inbox forget it.
                consumed.Add(entry.SignalId);
                await PruneAsync(consumed, cancellationToken).ConfigureAwait(false);
                return WorkflowPayloadSerializer.Deserialize<TResult>(entry.PayloadJson, _payloadOptions);
            }
        }

        await PruneAsync(consumed, cancellationToken).ConfigureAwait(false);

        // No signal yet: park with no wake time. Admitting the signal wakes the instance.
        return await Park<TResult>(null).ConfigureAwait(false);
    }

    // Deletes signals the journal records as consumed. Housekeeping, never part of the outcome: a failed
    // delete leaves the rows for a later episode to delete, and the journal keeps them from being consumed
    // twice, so the failure is not allowed to reach the body as an exception it could mistake for its own.
    private async ValueTask PruneAsync(List<string> signalIds, CancellationToken cancellationToken)
    {
        if (signalIds.Count == 0 || _readOnly)
        {
            return;
        }

        try
        {
            _ = await _signalInbox.RemoveAsync(_instanceId, signalIds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <inheritdoc/>
    public void SetQueryHandler<TResult>(string queryName, Func<TResult> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryName);
        ArgumentNullException.ThrowIfNull(handler);
        _queryHandlers[queryName] = () => handler();
    }

    /// <inheritdoc/>
    public async ValueTask<TResult> CallChildWorkflowAsync<TResult>(
        string workflowName,
        object input,
        ParentClosePolicy parentClosePolicy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentNullException.ThrowIfNull(input);

        using var guard = EnterExclusive();
        var step = _activityCursor++;
        EnsureRecordedOperation(step, ChildOperation(workflowName));

        if (!_childCompletedByStep.TryGetValue(step, out var outcome))
        {
            // The call is journaled before the child exists, so every replay names the same child.
            if (!_childScheduledByStep.TryGetValue(step, out var scheduled))
            {
                scheduled = (ChildWorkflowScheduled)await AppendAsync(
                    new ChildWorkflowScheduled
                    {
                        StepOrdinal = step,
                        WorkflowName = workflowName,
                        ChildInstanceId = ChildId(_instanceId, step),
                        InputJson = WorkflowPayloadSerializer.Serialize(input, _payloadOptions),
                        ParentClosePolicy = parentClosePolicy,
                    },
                    cancellationToken).ConfigureAwait(false);
                _childScheduledByStep[step] = scheduled;
            }

            if (_readOnly)
            {
                return await Park<TResult>(null).ConfigureAwait(false);
            }

            // Idempotent: a crash after the append above leaves the child to be started by a later episode. A
            // store fault here is an engine condition like a journal fault, never the body's business failure.
            ChildWorkflowCompleted? ended;
            try
            {
                await _children.EnsureStartedAsync(_instanceId, scheduled, cancellationToken).ConfigureAwait(false);
                ended = await _children.GetOutcomeAsync(scheduled.ChildInstanceId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _fault ??= ex;
                throw;
            }

            if (ended is null)
            {
                // The child's end wakes this instance.
                return await Park<TResult>(null).ConfigureAwait(false);
            }

            outcome = (ChildWorkflowCompleted)await AppendAsync(ended with { StepOrdinal = step }, cancellationToken).ConfigureAwait(false);
            _childCompletedByStep[step] = outcome;
        }

        return outcome.Status == WorkflowStatus.Completed
            ? WorkflowPayloadSerializer.Deserialize<TResult>(outcome.ResultJson, _payloadOptions)
            : throw new WorkflowActivityException(workflowName, step, outcome.Error ?? outcome.Status.ToString());
    }

    /// <inheritdoc/>
    public async ValueTask ContinueAsNewAsync(object input, bool useLatestDefinition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        using var guard = EnterExclusive();
        ContinueAsNewRequest = (input, useLatestDefinition);
        await Park<bool>(null).ConfigureAwait(false);
    }

    // Records the wait, tells the executor the episode is over, and returns a fresh task that never
    // completes. Fresh, never shared: an abandoned body's continuation is then collectable with it.
    private Task<T> Park<T>(DateTimeOffset? wakeAt)
    {
        WakeAt = wakeAt;
        IsSuspended = true;
        _suspended.TrySetResult();
        return new TaskCompletionSource<T>().Task;
    }

    // Enforces the single-threaded workflow-context contract, and refuses to record anything on top of an
    // earlier journal fault.
    private ExclusiveScope EnterExclusive()
    {
        if (_fault is not null)
        {
            throw new InvalidOperationException(
                "This workflow execution can no longer record anything: an earlier journal or serialization "
                + "fault left the journal behind what the body observed. Let the exception propagate; the "
                + "instance is resumed from what was durably recorded.",
                _fault);
        }

        if (IsSuspended)
        {
            throw new InvalidOperationException(
                "A workflow body must await each context call before starting the next. A call made while an "
                + "earlier one is parked would be recorded out of order.");
        }

        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "A workflow body must invoke its context sequentially. Concurrent or re-entrant context "
                + "calls (for example awaiting multiple CallActivityAsync in parallel) are not supported "
                + "because they would make journal replay non-deterministic. Await each context call before "
                + "starting the next.");
        }

        return new ExclusiveScope(this);
    }

    private readonly struct ExclusiveScope(WorkflowReplayContext owner) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref owner._busy, 0);
    }

    private void EnsureRecordedOperation(int step, string actualOperation)
    {
        if (_recordedOperationByStep.TryGetValue(step, out var recorded)
            && !string.Equals(recorded, actualOperation, StringComparison.Ordinal))
        {
            throw new WorkflowNonDeterminismException(step, recorded, actualOperation);
        }
    }

    // Appends the journal event at the observed version and returns it with the durable stamp applied.
    private async ValueTask<WorkflowJournalEvent> AppendAsync(
        WorkflowJournalEvent journalEvent,
        CancellationToken cancellationToken)
    {
        // A query replays without writing: the first write ends its replay.
        if (_readOnly)
        {
            return await Park<WorkflowJournalEvent>(null).ConfigureAwait(false);
        }

        var next = _version + 1;
        var stamped = journalEvent with
        {
            EventId = Guid.NewGuid().ToString("N"),
            AggregateId = _instanceId,
            Version = next,
            OccurredAt = _timeProvider.GetUtcNow(),
        };

        AppendResult result;
        try
        {
            result = await _eventStore.AppendAsync(
                _instanceId,
                WorkflowConstants.JournalAggregateType,
                [_encoder.Encode(stamped, _instanceId, WorkflowConstants.JournalAggregateType)],
                expectedVersion: _version,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The append may or may not have committed; either way the body must not build on it.
            _fault ??= ex;
            throw;
        }

        if (!result.Success || result.NextExpectedVersion is not { } nextExpectedVersion)
        {
            var conflict = new WorkflowConcurrencyException(_instanceId, result.ErrorMessage);
            _fault ??= conflict;
            throw conflict;
        }

        _version = nextExpectedVersion;
        return stamped;
    }
}
