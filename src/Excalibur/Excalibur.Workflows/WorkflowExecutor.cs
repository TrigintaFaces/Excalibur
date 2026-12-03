// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Workflows;

/// <summary>
/// The deterministic replay engine that drives durable workflow instances over the event store, one
/// episode at a time. An episode holds a lease on the instance's index entry, replays the journal, runs
/// the body until it completes or parks, and releases the entry with the instance's next wake time.
/// </summary>
/// <remarks>
/// Safety rests on the journal, not on the lease: every append is conditional on the version the episode
/// observed, and an activity's schedule or attempt is appended before the activity is invoked. The lease
/// and its fencing token only keep two workers from running the same instance at once.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1506:AvoidExcessiveClassCoupling",
    Justification = "The executor is the one seam the journal, the index, the inbox, the registries and every journal record type meet.")]
internal sealed partial class WorkflowExecutor : IWorkflowExecutor, IWorkflowInstanceControl, IChildWorkflowHost
{
    private const string OrphanReason = "orphaned: the starter ended before the instance's first journal entry";
    private const int TerminateAttempts = 16;

    private readonly IEventStore _eventStore;
    private readonly IEventSerializer _serializer;
    private readonly EventDataEncoder _encoder;
    private readonly WorkflowRegistry _workflowRegistry;
    private readonly ActivityRegistry _activityRegistry;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private readonly IWorkflowSignalInbox _signalInbox;
    private readonly IWorkflowInstanceIndex _index;
    private readonly string _owner;
    private readonly WorkflowOptions _options;
    private readonly System.Text.Json.JsonSerializerOptions _payloadOptions;
    private readonly ILogger<WorkflowExecutor> _logger;

    public WorkflowExecutor(
        IEventStore eventStore,
        IEventSerializer serializer,
        EventDataEncoder encoder,
        WorkflowRegistry workflowRegistry,
        ActivityRegistry activityRegistry,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        IWorkflowSignalInbox signalInbox,
        IWorkflowInstanceIndex index,
        WorkflowWorkerIdentity owner,
        IOptions<WorkflowOptions> options,
        WorkflowPreparedPayloadOptions preparedPayloadOptions,
        ILogger<WorkflowExecutor>? logger = null)
    {
        _eventStore = eventStore;
        _serializer = serializer;
        _encoder = encoder;
        _workflowRegistry = workflowRegistry;
        _activityRegistry = activityRegistry;
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider;
        _signalInbox = signalInbox;
        _index = index;
        _owner = owner.Value;
        _options = options.Value;
        _payloadOptions = preparedPayloadOptions.Options;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkflowExecutor>.Instance;
    }

    /// <inheritdoc/>
    public async ValueTask StartAsync(
        string workflowName,
        string instanceId,
        object input,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(input);

        var descriptor = _workflowRegistry.ResolveLatest(workflowName);
        if (!descriptor.InputType.IsInstanceOfType(input))
        {
            throw new ArgumentException(
                $"Workflow '{workflowName}' is registered with input type '{descriptor.InputType.FullName}'; "
                + $"the input supplied is '{input.GetType().FullName}'.",
                nameof(input));
        }

        var key = new WorkflowIndexKey(CurrentTenantId(), instanceId);
        var claim = await _index.CreateAndClaimAsync(key, workflowName, _owner, _options.LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (claim is null)
        {
            // The instance exists. It belongs to one workflow for its whole life; it runs when it is due.
            var existing = await TryLoadHistoryAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (existing is not null && FindEvent<WorkflowStarted>(existing) is { } started
                && !string.Equals(started.WorkflowName, workflowName, StringComparison.Ordinal))
            {
                throw NameMismatch(instanceId, started.WorkflowName, workflowName);
            }

            return;
        }

        await RunEpisodeAsync(claim, new StartRequest(descriptor, input), rethrowEngineErrors: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask SignalAsync(
        string instanceId,
        string signalName,
        string signalId,
        object payload,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalName);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalId);
        ArgumentNullException.ThrowIfNull(payload);

        var payloadJson = WorkflowPayloadSerializer.Serialize(payload, _payloadOptions);

        // A terminal instance never drains its inbox again: refuse, rather than admit and drop.
        var (_, lastType) = await ReadHeadAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (TerminalStatusOf(lastType) is { } terminal)
        {
            throw new WorkflowNotRunningException(instanceId, terminal);
        }

        await _signalInbox.TryEnqueueAsync(instanceId, signalId, signalName, payloadJson, cancellationToken)
            .ConfigureAwait(false);

        // Then wake it in the index, so a worker on any node resumes it, whether or not it is leased now. A
        // suspended entry records the wake and stays unclaimable; the signal waits for the resumption.
        await _index.WakeAsync(new WorkflowIndexKey(CurrentTenantId(), instanceId), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> TerminateAsync(string instanceId, string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(reason);

        for (var attempt = 0; attempt < TerminateAttempts; attempt++)
        {
            var (head, lastType) = await ReadHeadAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (head < 0 || TerminalStatusOf(lastType) is not null)
            {
                return false;
            }

            var stamped = Stamp(new WorkflowTerminated { Reason = reason }, instanceId, head);
            var result = await _eventStore.AppendAsync(
                instanceId,
                WorkflowConstants.JournalAggregateType,
                [_encoder.Encode(stamped, instanceId, WorkflowConstants.JournalAggregateType)],
                head,
                cancellationToken).ConfigureAwait(false);
            if (result.Success)
            {
                // The next episode sees a terminal journal and releases the entry as terminal, so a suspended
                // entry is made active again for it.
                await _index.ResumeAsync(new WorkflowIndexKey(CurrentTenantId(), instanceId), cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        throw new WorkflowConcurrencyException(instanceId, "the journal kept advancing while it was being terminated.");
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowStatus?> GetStatusAsync(string instanceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        IReadOnlyList<WorkflowJournalEvent> history;
        try
        {
            history = await LoadHistoryAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowJournalUnreplayableException)
        {
            // A terminated (or otherwise ended) instance reports how it ended, even if it cannot be replayed.
            return await ReadTerminalStatusAsync(instanceId, cancellationToken).ConfigureAwait(false)
                ?? WorkflowStatus.Unreplayable;
        }

        return history.Count == 0 ? null : StatusOf(history);
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowState?> GetStateAsync(string instanceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        IReadOnlyList<WorkflowJournalEvent> history;
        try
        {
            history = await LoadHistoryAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowJournalUnreplayableException ex)
        {
            return new WorkflowState
            {
                InstanceId = instanceId,
                Status = await ReadTerminalStatusAsync(instanceId, cancellationToken).ConfigureAwait(false)
                    ?? WorkflowStatus.Unreplayable,
                FailureReason = ex.Message,
            };
        }

        if (history.Count == 0)
        {
            return null;
        }

        var workflowName = string.Empty;
        var definitionVersion = 0;
        var startedAt = history[0].OccurredAt;
        var completedActivitySteps = 0;
        string? resultJson = null;
        string? failureReason = null;

        foreach (var journaled in history)
        {
            switch (journaled)
            {
                case WorkflowStarted started:
                    workflowName = started.WorkflowName;
                    definitionVersion = started.DefinitionVersion;
                    startedAt = started.OccurredAt;
                    break;
                case ActivityCompleted:
                    completedActivitySteps++;
                    break;
                case WorkflowCompleted completed:
                    resultJson = completed.ResultJson;
                    break;
                case WorkflowFailed failedWorkflow:
                    failureReason = failedWorkflow.Error;
                    break;
                case WorkflowTerminated terminated:
                    failureReason = terminated.Reason;
                    break;
            }
        }

        return new WorkflowState
        {
            InstanceId = instanceId,
            WorkflowName = workflowName,
            DefinitionVersion = definitionVersion,
            Status = StatusOf(history),
            CompletedActivitySteps = completedActivitySteps,
            StartedAt = startedAt,
            LastUpdatedAt = history[^1].OccurredAt,
            ResultJson = resultJson,
            FailureReason = failureReason,
        };
    }

    /// <inheritdoc/>
    public async ValueTask<bool> SuspendAsync(string instanceId, string reason, CancellationToken cancellationToken)
    {
        if (!await AppendControlAsync(instanceId, new WorkflowSuspended { Reason = reason ?? string.Empty }, suspended: false, cancellationToken)
                .ConfigureAwait(false))
        {
            return false;
        }

        // Journal first, then the wake: the next episode finds the suspension and releases the entry Suspended.
        // A crash between them leaves it suspended in the journal and active in the index until its next wake.
        await _index.WakeAsync(new WorkflowIndexKey(CurrentTenantId(), instanceId), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ResumeAsync(string instanceId, string reason, CancellationToken cancellationToken)
    {
        var resumed = await AppendControlAsync(instanceId, new WorkflowResumed { Reason = reason ?? string.Empty }, suspended: true, cancellationToken)
            .ConfigureAwait(false);

        // Journal first, then the index. A crash between them leaves the entry suspended with a resumed journal,
        // so a retry that finds the journal already resumed still lifts the entry of an unfinished instance.
        if (!resumed)
        {
            var (head, lastType) = await ReadHeadAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (head < 0 || TerminalStatusOf(lastType) is not null || lastType == typeof(WorkflowSuspended))
            {
                return false;
            }
        }

        await _index.ResumeAsync(new WorkflowIndexKey(CurrentTenantId(), instanceId), cancellationToken).ConfigureAwait(false);
        return resumed;
    }

    /// <inheritdoc/>
    public async ValueTask<TResult> QueryAsync<TResult>(string instanceId, string queryName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryName);

        var history = await LoadHistoryAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (history.Count == 0 || history[0] is not WorkflowStarted opening || opening.InputJson is null)
        {
            throw new KeyNotFoundException($"Workflow instance '{instanceId}' does not exist or cannot be replayed.");
        }

        var descriptor = _workflowRegistry.Resolve(opening.WorkflowName, opening.DefinitionVersion);
        var input = WorkflowPayloadSerializer.DeserializeAs(opening.InputJson, descriptor.InputType, _payloadOptions)!;
        var claim = new WorkflowIndexClaim(
            new WorkflowIndexKey(CurrentTenantId(), instanceId), opening.WorkflowName, "query", 0, 0, _timeProvider.GetUtcNow());
        var context = new WorkflowReplayContext(
            claim,
            history,
            history[^1].Version,
            _eventStore,
            _encoder,
            _activityRegistry,
            _serviceProvider,
            _timeProvider,
            _payloadOptions,
            _options.CaptureActivityFailureDetails,
            _signalInbox,
            this,
            readOnly: true);

        Task<object?> body;
        try
        {
            body = descriptor.Body(context, input, cancellationToken).AsTask();
        }
        catch (Exception ex)
        {
            body = Task.FromException<object?>(ex);
        }

        // The replay ends at the body's outcome or at its first write; the handlers it registered by then
        // answer. The body's own exception is not the query's.
        _ = await Task.WhenAny(body, context.Suspended).ConfigureAwait(false);
        return context.TryGetQueryHandler(queryName, out var handler)
            ? (TResult)handler()!
            : throw new KeyNotFoundException($"Workflow instance '{instanceId}' registered no query handler named '{queryName}'.");
    }

    /// <inheritdoc/>
    async ValueTask IChildWorkflowHost.EnsureStartedAsync(string parentInstanceId, ChildWorkflowScheduled scheduled, CancellationToken cancellationToken)
    {
        var (head, _) = await ReadHeadAsync(scheduled.ChildInstanceId, cancellationToken).ConfigureAwait(false);
        var descriptor = _workflowRegistry.ResolveLatest(scheduled.WorkflowName);
        if (head < 0)
        {
            var input = WorkflowPayloadSerializer.DeserializeAs(scheduled.InputJson ?? "null", descriptor.InputType, _payloadOptions)!;
            var stamped = Stamp(
                new WorkflowStarted
                {
                    WorkflowName = descriptor.Name,
                    DefinitionVersion = descriptor.Version,
                    InputJson = WorkflowPayloadSerializer.SerializeAs(input, descriptor.InputType, _payloadOptions),
                    ParentInstanceId = parentInstanceId,
                },
                scheduled.ChildInstanceId,
                -1);

            // A conflict means an earlier episode started it: the same child.
            _ = await _eventStore.AppendAsync(
                scheduled.ChildInstanceId, WorkflowConstants.JournalAggregateType,
                [_encoder.Encode(stamped, scheduled.ChildInstanceId, WorkflowConstants.JournalAggregateType)], -1, cancellationToken).ConfigureAwait(false);
        }

        // Journal first, then the entry: a pump never claims a child whose journal is empty.
        var key = new WorkflowIndexKey(CurrentTenantId(), scheduled.ChildInstanceId);
        if (await _index.CreateAndClaimAsync(key, descriptor.Name, _owner, _options.LeaseDuration, cancellationToken).ConfigureAwait(false) is { } entry)
        {
            _ = await _index.ReleaseAsync(entry, new WorkflowIndexRelease(WorkflowIndexStatus.Active, entry.StoreNow), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    async ValueTask<ChildWorkflowCompleted?> IChildWorkflowHost.GetOutcomeAsync(string childInstanceId, CancellationToken cancellationToken)
    {
        var (_, lastType) = await ReadHeadAsync(childInstanceId, cancellationToken).ConfigureAwait(false);
        if (TerminalStatusOf(lastType) is not { } status)
        {
            return null;
        }

        var last = (await LoadHistoryAsync(childInstanceId, cancellationToken).ConfigureAwait(false))[^1];
        return new ChildWorkflowCompleted
        {
            Status = status,
            ResultJson = (last as WorkflowCompleted)?.ResultJson,
            Error = last switch
            {
                WorkflowFailed failed => failed.Error,
                WorkflowTerminated terminated => terminated.Reason,
                _ => null,
            },
        };
    }

    // An ended instance terminates the children its parent-close policy says to, and wakes its own parent,
    // BEFORE its terminal release: a failure here leaves the entry active and a later episode repeats it.
    // Returns how the instance ended, recorded on the terminal release for visibility.
    private async ValueTask<WorkflowStatus?> CloseRelationsAsync(WorkflowIndexClaim claim, CancellationToken cancellationToken)
    {
        var history = await TryLoadHistoryAsync(claim.Key.InstanceId, cancellationToken).ConfigureAwait(false);
        if (history is null || history.Count == 0)
        {
            return WorkflowStatus.Terminated;
        }

        var ended = history.OfType<ChildWorkflowCompleted>().Select(c => c.StepOrdinal).ToHashSet();
        foreach (var child in history.OfType<ChildWorkflowScheduled>().Where(c => !ended.Contains(c.StepOrdinal)))
        {
            if (child.ParentClosePolicy == ParentClosePolicy.Abandon)
            {
                // Abandoned children keep running, so finish starting one an earlier episode began.
                await ((IChildWorkflowHost)this).EnsureStartedAsync(claim.Key.InstanceId, child, cancellationToken).ConfigureAwait(false);
            }
            else if (!await TerminateAsync(child.ChildInstanceId, "parent ended", cancellationToken).ConfigureAwait(false))
            {
                // Not started yet: a tombstone on its empty journal fences a late start by a superseded
                // episode of this parent. A conflict means it just started; terminate that.
                var (head, _) = await ReadHeadAsync(child.ChildInstanceId, cancellationToken).ConfigureAwait(false);
                if (head < 0)
                {
                    var tombstone = Stamp(new WorkflowTerminated { Reason = "parent ended" }, child.ChildInstanceId, -1);
                    var fenced = await _eventStore.AppendAsync(
                        child.ChildInstanceId, WorkflowConstants.JournalAggregateType,
                        [_encoder.Encode(tombstone, child.ChildInstanceId, WorkflowConstants.JournalAggregateType)], -1, cancellationToken).ConfigureAwait(false);
                    if (!fenced.Success)
                    {
                        _ = await TerminateAsync(child.ChildInstanceId, "parent ended", cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        if (history[0] is WorkflowStarted { ParentInstanceId: { } parent })
        {
            await _index.WakeAsync(claim.Key with { InstanceId = parent }, cancellationToken).ConfigureAwait(false);
        }

        return TerminalStatusOf(history[^1]);
    }

    // Appends a suspension or a resumption against a history read as non-terminal, retrying on conflict.
    private async ValueTask<bool> AppendControlAsync(
        string instanceId,
        WorkflowJournalEvent control,
        bool suspended,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        for (var attempt = 0; attempt < TerminateAttempts; attempt++)
        {
            var (head, lastType) = await ReadHeadAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (head < 0 || TerminalStatusOf(lastType) is not null || lastType == typeof(WorkflowSuspended) != suspended)
            {
                return false;
            }

            var result = await _eventStore.AppendAsync(
                instanceId, WorkflowConstants.JournalAggregateType,
                [_encoder.Encode(Stamp(control, instanceId, head), instanceId, WorkflowConstants.JournalAggregateType)], head, cancellationToken)
                .ConfigureAwait(false);
            if (result.Success)
            {
                return true;
            }
        }

        throw new WorkflowConcurrencyException(instanceId, "the journal kept advancing while it was being suspended or resumed.");
    }

    /// <summary>
    /// Runs one episode of the claimed instance and releases the claim. Engine conditions release the
    /// instance for retry and never terminate it.
    /// </summary>
    internal async ValueTask RunEpisodeAsync(
        WorkflowIndexClaim claim,
        StartRequest? start,
        bool rethrowEngineErrors,
        CancellationToken cancellationToken)
    {
        using var episode = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var renewalStop = new CancellationTokenSource();
        var renewal = RenewUntilStoppedAsync(claim, episode, renewalStop.Token);

        (WorkflowIndexRelease Release, Exception? EngineError) outcome;
        try
        {
            outcome = await RunCoreAsync(claim, start, episode.Token).ConfigureAwait(false);
        }
        finally
        {
            await renewalStop.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
        }

        // A terminal journal is never drained again: empty its inbox BEFORE the terminal release, so a
        // failed delete leaves the entry active and a later episode deletes again.
        if (outcome.Release.Status == WorkflowIndexStatus.Terminal)
        {
            try
            {
                outcome = (outcome.Release with { Outcome = await CloseRelationsAsync(claim, cancellationToken).ConfigureAwait(false) },
                    outcome.EngineError);
                _ = await _signalInbox.RemoveAsync(claim.Key.InstanceId, null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogEngineError(claim.Key.InstanceId, ex);
                outcome = (RetryLater(), outcome.EngineError);
            }
        }

        // Released with no cancellation token: a shutting-down host still records where the instance is.
        if (!await _index.ReleaseAsync(claim, outcome.Release, CancellationToken.None).ConfigureAwait(false))
        {
            LogReleaseRefused(claim.Key.InstanceId, claim.FencingToken);
        }

        if (outcome.EngineError is { } engineError)
        {
            LogEngineError(claim.Key.InstanceId, engineError);
            if (rethrowEngineErrors)
            {
                ExceptionDispatchInfo.Throw(engineError);
            }
        }
    }

    private async Task<(WorkflowIndexRelease, Exception?)> RunCoreAsync(
        WorkflowIndexClaim claim,
        StartRequest? start,
        CancellationToken cancellationToken)
    {
        var instanceId = claim.Key.InstanceId;
        try
        {
            // Never run one tenant's instance under another tenant's journal.
            if (!string.Equals(CurrentTenantId(), claim.Key.TenantId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Workflow instance '{instanceId}' belongs to a different tenant than the ambient tenant context.");
            }

            IReadOnlyList<WorkflowJournalEvent> history;
            try
            {
                history = await LoadHistoryAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }
            catch (WorkflowJournalUnreplayableException ex)
            {
                // It cannot run; it waits for TerminateAsync, which wakes it.
                LogUnreplayable(instanceId, ex.Message);
                return (new WorkflowIndexRelease(WorkflowIndexStatus.Active, null), null);
            }

            if (history.Count == 0)
            {
                if (start is null)
                {
                    // An orphan: the starter ended before WorkflowStarted. Fence the empty journal with a
                    // tombstone, so a late WorkflowStarted from that starter fails its conditional append.
                    await AppendLifecycleAsync(instanceId, new WorkflowTerminated { Reason = OrphanReason }, -1, cancellationToken)
                        .ConfigureAwait(false);
                    return (Terminal, null);
                }

                var started = (WorkflowStarted)await AppendLifecycleAsync(
                    instanceId,
                    new WorkflowStarted
                    {
                        WorkflowName = start.Descriptor.Name,
                        DefinitionVersion = start.Descriptor.Version,
                        InputJson = WorkflowPayloadSerializer.SerializeAs(start.Input, start.Descriptor.InputType, _payloadOptions),
                    },
                    -1,
                    cancellationToken).ConfigureAwait(false);
                history = [started];
            }

            var opening = history[0] as WorkflowStarted;
            var last = history[^1];
            if (TerminalStatusOf(last) is not null)
            {
                if (last is WorkflowContinuedAsNew continued && opening is not null)
                {
                    await EnsureSuccessorAsync(claim, opening.WorkflowName, continued, cancellationToken).ConfigureAwait(false);
                }

                return (Terminal, null);
            }

            // Suspended: the body does not run, and the entry is released Suspended, never claimed until resumed.
            if (last is WorkflowSuspended)
            {
                return (new WorkflowIndexRelease(WorkflowIndexStatus.Suspended, null), null);
            }

            if (opening is null)
            {
                throw new WorkflowJournalUnreplayableException(
                    $"Workflow instance '{instanceId}' journal does not open with WorkflowStarted.");
            }

            if (start is not null && !string.Equals(opening.WorkflowName, start.Descriptor.Name, StringComparison.Ordinal))
            {
                throw NameMismatch(instanceId, opening.WorkflowName, start.Descriptor.Name);
            }

            return await RunBodyAsync(claim, opening, history, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Everything that reaches here is an engine condition: a journal conflict, a store fault, a
            // missing pinned version, a body diverging after a deploy, shutdown. Retry; never terminate.
            return (RetryLater(), ex);
        }
    }

    private async Task<(WorkflowIndexRelease, Exception?)> RunBodyAsync(
        WorkflowIndexClaim claim,
        WorkflowStarted opening,
        IReadOnlyList<WorkflowJournalEvent> history,
        CancellationToken cancellationToken)
    {
        var instanceId = claim.Key.InstanceId;

        // A resume runs on the pinned definition and the journaled input.
        var descriptor = _workflowRegistry.Resolve(opening.WorkflowName, opening.DefinitionVersion);
        var input = opening.InputJson is null
            ? throw new WorkflowJournalUnreplayableException(
                $"Workflow instance '{instanceId}' predates input journaling and cannot be resumed.")
            : WorkflowPayloadSerializer.DeserializeAs(opening.InputJson, descriptor.InputType, _payloadOptions)!;

        var context = new WorkflowReplayContext(
            claim,
            history,
            history[^1].Version,
            _eventStore,
            _encoder,
            _activityRegistry,
            _serviceProvider,
            _timeProvider,
            _payloadOptions,
            _options.CaptureActivityFailureDetails,
            _signalInbox,
            this,
            readOnly: false);

        using var span = WorkflowActivitySource.Source.StartActivity(
            WorkflowActivitySource.ExecuteSpanName,
            ActivityKind.Internal);
        span?.SetTag(WorkflowActivitySource.WorkflowNameTag, opening.WorkflowName);
        span?.SetTag(WorkflowActivitySource.InstanceIdTag, instanceId);

        Task<object?> body;
        try
        {
            body = descriptor.Body(context, input, cancellationToken).AsTask();
        }
        catch (Exception ex)
        {
            body = Task.FromException<object?>(ex);
        }

        _ = await Task.WhenAny(body, context.Suspended).ConfigureAwait(false);
        return await ConcludeAsync(claim, opening, descriptor, context, body, span, cancellationToken).ConfigureAwait(false);
    }

    // The executor's order after WhenAny: parked, then a journal fault, then the body's own outcome.
    private async Task<(WorkflowIndexRelease, Exception?)> ConcludeAsync(
        WorkflowIndexClaim claim,
        WorkflowStarted opening,
        WorkflowDescriptor descriptor,
        WorkflowReplayContext context,
        Task<object?> body,
        Activity? span,
        CancellationToken cancellationToken)
    {
        var instanceId = claim.Key.InstanceId;

        // (1) Parked: release with the wake condition; a continue-as-new parks too.
        if (context.IsSuspended)
        {
            if (context.ContinueAsNewRequest is { } request)
            {
                var continued = await ContinueAsNewAsync(claim, opening, descriptor, context.Version, request, cancellationToken)
                    .ConfigureAwait(false);
                await EnsureSuccessorAsync(claim, opening.WorkflowName, continued, cancellationToken).ConfigureAwait(false);
                return (Terminal, null);
            }

            // A signal wait has no wake time, so parking on a view another episode has overtaken could
            // leave the instance unwoken: that episode may have consumed the signal, and the inbox
            // deleted it. Park only if the journal head is still this episode's view.
            if (context.WakeAt is null)
            {
                var (head, _) = await ReadHeadAsync(instanceId, cancellationToken).ConfigureAwait(false);
                if (head != context.Version)
                {
                    return (RetryLater(), new WorkflowConcurrencyException(instanceId, "the journal advanced while the episode waited for a signal."));
                }
            }

            return (new WorkflowIndexRelease(WorkflowIndexStatus.Active, context.WakeAt), null);
        }

        span?.SetTag(WorkflowActivitySource.VersionTag, context.Version);

        // The body has finished; observe its exception, if any, as thrown (a canceled task included).
        Exception? error = null;
        try
        {
            _ = await body.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        // (2) A journal fault, even one the body caught: never journal an outcome on top of it.
        if (context.Fault is { } fault)
        {
            return (RetryLater(), error ?? fault);
        }

        // (3) The body's outcome. Only a business exception fails the workflow.
        if (error is not null)
        {
            if (IsEngineError(error))
            {
                return (RetryLater(), error);
            }

            await AppendLifecycleAsync(
                instanceId,
                new WorkflowFailed { Error = _options.CaptureActivityFailureDetails ? error.Message : "[redacted]" },
                context.Version,
                cancellationToken).ConfigureAwait(false);
            return (Terminal, null);
        }

        var result = await body.ConfigureAwait(false);
        await AppendLifecycleAsync(
            instanceId,
            new WorkflowCompleted { ResultJson = WorkflowPayloadSerializer.Serialize(result, _payloadOptions) },
            context.Version,
            cancellationToken).ConfigureAwait(false);
        return (Terminal, null);
    }

    private async ValueTask<WorkflowContinuedAsNew> ContinueAsNewAsync(
        WorkflowIndexClaim claim,
        WorkflowStarted opening,
        WorkflowDescriptor descriptor,
        long version,
        (object Input, bool UseLatestDefinition) request,
        CancellationToken cancellationToken)
    {
        if (!descriptor.InputType.IsInstanceOfType(request.Input))
        {
            throw new ArgumentException(
                $"Continue-as-new input must be '{descriptor.InputType.FullName}'; it is '{request.Input.GetType().FullName}'.");
        }

        var successorVersion = request.UseLatestDefinition
            ? _workflowRegistry.ResolveLatest(opening.WorkflowName).Version
            : opening.DefinitionVersion;
        return (WorkflowContinuedAsNew)await AppendLifecycleAsync(
            claim.Key.InstanceId,
            new WorkflowContinuedAsNew
            {
                NewInstanceId = SuccessorId(claim.Key.InstanceId),
                InputJson = WorkflowPayloadSerializer.SerializeAs(request.Input, descriptor.InputType, _payloadOptions),
                DefinitionVersion = successorVersion,
            },
            version,
            cancellationToken).ConfigureAwait(false);
    }

    // Successor journal first, then its index entry; the caller releases the old entry terminal only
    // after both exist. A crash in between leaves the old entry active, and its next episode lands here
    // again, idempotently.
    private async ValueTask EnsureSuccessorAsync(
        WorkflowIndexClaim claim,
        string workflowName,
        WorkflowContinuedAsNew continued,
        CancellationToken cancellationToken)
    {
        var (head, _) = await ReadHeadAsync(continued.NewInstanceId, cancellationToken).ConfigureAwait(false);
        if (head < 0)
        {
            var stamped = Stamp(
                new WorkflowStarted
                {
                    WorkflowName = workflowName,
                    DefinitionVersion = continued.DefinitionVersion,
                    InputJson = continued.InputJson,
                },
                continued.NewInstanceId,
                -1);

            // A conflict means another episode wrote it first, which is the same successor.
            _ = await _eventStore.AppendAsync(
                continued.NewInstanceId,
                WorkflowConstants.JournalAggregateType,
                [_encoder.Encode(stamped, continued.NewInstanceId, WorkflowConstants.JournalAggregateType)],
                -1,
                cancellationToken).ConfigureAwait(false);
        }

        var successorKey = claim.Key with { InstanceId = continued.NewInstanceId };
        var successorClaim = await _index.CreateAndClaimAsync(successorKey, workflowName, _owner, _options.LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (successorClaim is not null)
        {
            _ = await _index.ReleaseAsync(
                successorClaim,
                new WorkflowIndexRelease(WorkflowIndexStatus.Active, successorClaim.StoreNow),
                cancellationToken).ConfigureAwait(false);
        }
    }

    // "{id}~1", then "{id}~2" for the successor of "{id}~1": a pure function of the instance id.
    internal static string SuccessorId(string instanceId)
    {
        var tilde = instanceId.LastIndexOf('~');
        if (tilde > 0 && int.TryParse(instanceId.AsSpan(tilde + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var generation))
        {
            return string.Concat(instanceId.AsSpan(0, tilde), "~", (generation + 1).ToString(CultureInfo.InvariantCulture));
        }

        return instanceId + "~1";
    }

    private async Task RenewUntilStoppedAsync(WorkflowIndexClaim claim, CancellationTokenSource episode, CancellationToken stop)
    {
        var period = _options.LeaseDuration / 2;
        try
        {
            while (true)
            {
                await Task.Delay(period, _timeProvider, stop).ConfigureAwait(false);
                if (!await _index.RenewAsync(claim, _options.LeaseDuration, stop).ConfigureAwait(false))
                {
                    // The lease is lost: cancel the episode. Its journal appends stay conditional either way.
                    LogLeaseLost(claim.Key.InstanceId, claim.FencingToken);
                    await episode.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A renewal that cannot reach the store is a lost lease.
            LogLeaseLost(claim.Key.InstanceId, claim.FencingToken);
            LogEngineError(claim.Key.InstanceId, ex);
            await episode.CancelAsync().ConfigureAwait(false);
        }
    }

    private static readonly WorkflowIndexRelease Terminal = new(WorkflowIndexStatus.Terminal, null);

    private WorkflowIndexRelease RetryLater() =>
        new(WorkflowIndexStatus.Active, _timeProvider.GetUtcNow() + _options.EngineErrorRetryDelay);

    private static bool IsEngineError(Exception error) =>
        error is OperationCanceledException
            or WorkflowConcurrencyException
            or WorkflowNonDeterminismException
            or WorkflowVersionNotRegisteredException
            or WorkflowJournalUnreplayableException;


    private static InvalidOperationException NameMismatch(string instanceId, string startedAs, string requested) =>
        new($"Workflow instance '{instanceId}' was started as '{startedAs}' and cannot be resumed as '{requested}'.");

    private static WorkflowStatus StatusOf(IReadOnlyList<WorkflowJournalEvent> history) =>
        TerminalStatusOf(history[^1]) ?? (history[^1] is WorkflowSuspended ? WorkflowStatus.Suspended : WorkflowStatus.Running);

    private static WorkflowStatus? TerminalStatusOf(WorkflowJournalEvent journaled) => TerminalStatusOf(journaled.GetType());

    private static WorkflowStatus? TerminalStatusOf(Type? type) =>
        type == typeof(WorkflowCompleted) ? WorkflowStatus.Completed
        : type == typeof(WorkflowFailed) ? WorkflowStatus.Faulted
        : type == typeof(WorkflowTerminated) ? WorkflowStatus.Terminated
        : type == typeof(WorkflowContinuedAsNew) ? WorkflowStatus.ContinuedAsNew
        : null;

    private string CurrentTenantId() => CurrentPartition().TenantId;

    private KeyedTenantPartition CurrentPartition()
    {
        var tenantContext = _serviceProvider.GetService(typeof(ITenantContext)) as ITenantContext
            ?? throw new InvalidOperationException("Workflow replay requires the registered tenant context.");
        return KeyedTenantPartition.FromContext(tenantContext);
    }

    private IEventStoreStreamReader Reader() =>
        _eventStore.GetService(typeof(IEventStoreStreamReader)) as IEventStoreStreamReader
        ?? throw new NotSupportedException("Workflow replay requires IEventStoreStreamReader on the selected event store.");

    // The journal head and the type of its last entry, read without deserializing anything: it works on a
    // journal that cannot be replayed.
    private async ValueTask<(long Head, Type? LastType)> ReadHeadAsync(string instanceId, CancellationToken cancellationToken)
    {
        var tenant = CurrentPartition();
        var reader = Reader();
        var head = await reader.GetHeadAsync(tenant, instanceId, WorkflowConstants.JournalAggregateType, cancellationToken)
            .ConfigureAwait(false);
        if (head < 0)
        {
            return (head, null);
        }

        var page = await reader.LoadPageAsync(tenant, instanceId, WorkflowConstants.JournalAggregateType, head - 1, 1, cancellationToken)
            .ConfigureAwait(false);
        return (head, page.Count == 1 ? WorkflowJournalEventTypes.TryResolve(page[0].EventType) : null);
    }

    private async ValueTask<WorkflowStatus?> ReadTerminalStatusAsync(string instanceId, CancellationToken cancellationToken)
    {
        var (_, lastType) = await ReadHeadAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return TerminalStatusOf(lastType);
    }

    private async ValueTask<IReadOnlyList<WorkflowJournalEvent>?> TryLoadHistoryAsync(string instanceId, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadHistoryAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowJournalUnreplayableException)
        {
            return null;
        }
    }

    private async ValueTask<IReadOnlyList<WorkflowJournalEvent>> LoadHistoryAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        var limit = _options.MaxReplayEvents;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var tenant = CurrentPartition();
        var reader = Reader();

        // Capture one finite prefix. Later appends are not chased, and a short page is not exhaustion.
        var head = await reader.GetHeadAsync(tenant, instanceId, WorkflowConstants.JournalAggregateType,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (head >= limit)
        {
            throw new WorkflowJournalUnreplayableException(
                $"Workflow instance '{instanceId}' journal exceeds configured MaxReplayEvents of {limit}.");
        }

        if (head < -1)
        {
            throw new InvalidOperationException($"Workflow instance '{instanceId}' journal read is incomplete or changed during loading; retry replay.");
        }

        var stored = new List<StoredEvent>();
        while (stored.Count <= head)
        {
            var remaining = checked((int)(head + 1 - stored.Count));
            var page = await reader.LoadPageAsync(tenant, instanceId, WorkflowConstants.JournalAggregateType,
                stored.Count - 1L, remaining, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var pageCount = page.Count;
            if (pageCount == 0 || pageCount > remaining)
            {
                throw new InvalidOperationException($"Workflow instance '{instanceId}' journal read is incomplete or changed during loading; retry replay.");
            }

            for (var index = 0; index < pageCount; index++)
            {
                var row = page[index];
                if (row is null || row.Version != stored.Count || !string.Equals(row.AggregateId, instanceId, StringComparison.Ordinal)
                    || !string.Equals(row.AggregateType, WorkflowConstants.JournalAggregateType, StringComparison.Ordinal)
                    || !string.Equals(row.TenantId, tenant.TenantId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Workflow instance '{instanceId}' journal returned an invalid stream prefix.");
                }

                stored.Add(row);
            }
        }

        var history = new List<WorkflowJournalEvent>(stored.Count);
        foreach (var se in stored)
        {
            // An erased entry's record of what already happened is permanently gone, so replaying would risk
            // re-running work that already ran. The instance is reported Unreplayable and can be terminated.
            if (ErasedEventMarker.IsErased(se.EventType) || se.EventData is null)
            {
                throw new WorkflowJournalUnreplayableException(
                    $"Workflow instance '{instanceId}' cannot be replayed: journal entry '{se.EventId}' "
                    + "has been erased, so the record of what the instance already did is permanently "
                    + "unavailable. Replaying it would risk re-running activities that already ran. "
                    + "Terminate the instance rather than resuming it.");
            }

            var type = WorkflowJournalEventTypes.TryResolve(se.EventType)
                ?? throw new WorkflowJournalUnreplayableException(
                    $"Unknown workflow journal event type '{se.EventType}'. The instance journal may be "
                    + "corrupt or was written by an incompatible engine version.");
            history.Add((WorkflowJournalEvent)_serializer.DeserializeEvent(se.EventData, type));
        }

        return history;
    }

    private WorkflowJournalEvent Stamp(WorkflowJournalEvent journalEvent, string instanceId, long expectedVersion) =>
        journalEvent with
        {
            EventId = Guid.NewGuid().ToString("N"),
            AggregateId = instanceId,
            Version = expectedVersion + 1,
            OccurredAt = _timeProvider.GetUtcNow(),
        };

    private async ValueTask<WorkflowJournalEvent> AppendLifecycleAsync(
        string instanceId,
        WorkflowJournalEvent journalEvent,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var stamped = Stamp(journalEvent, instanceId, expectedVersion);
        var result = await _eventStore.AppendAsync(
            instanceId,
            WorkflowConstants.JournalAggregateType,
            [_encoder.Encode(stamped, instanceId, WorkflowConstants.JournalAggregateType)],
            expectedVersion,
            cancellationToken).ConfigureAwait(false);

        if (!result.Success || result.NextExpectedVersion is null)
        {
            throw new WorkflowConcurrencyException(instanceId, result.ErrorMessage);
        }

        return stamped;
    }

    private static TEvent? FindEvent<TEvent>(IReadOnlyList<WorkflowJournalEvent> history)
        where TEvent : WorkflowJournalEvent
    {
        foreach (var journaled in history)
        {
            if (journaled is TEvent match)
            {
                return match;
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow instance {InstanceId} hit an engine condition and will be retried.")]
    private partial void LogEngineError(string instanceId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow instance {InstanceId} lost its lease (fencing token {FencingToken}); the episode is cancelled.")]
    private partial void LogLeaseLost(string instanceId, long fencingToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow instance {InstanceId} was released by a newer claim before fencing token {FencingToken} released it.")]
    private partial void LogReleaseRefused(string instanceId, long fencingToken);

    [LoggerMessage(Level = LogLevel.Error, Message = "Workflow instance {InstanceId} cannot be replayed and waits to be terminated: {Reason}")]
    private partial void LogUnreplayable(string instanceId, string reason);
}

/// <summary>The first episode's start: the latest registered definition and the caller's input.</summary>
internal sealed record StartRequest(WorkflowDescriptor Descriptor, object Input);

/// <summary>The journal exists but cannot be replayed: an erased entry, an unknown type, or the replay limit.</summary>
internal sealed class WorkflowJournalUnreplayableException(string message) : InvalidOperationException(message);

/// <summary>This process's worker identity in the instance index.</summary>
internal sealed class WorkflowWorkerIdentity
{
    internal string Value { get; } =
        string.Create(CultureInfo.InvariantCulture, $"{Environment.MachineName}/{Environment.ProcessId}/{Guid.NewGuid():N}");
}
