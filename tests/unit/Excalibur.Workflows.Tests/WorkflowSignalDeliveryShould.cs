// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// Regression lock for iknhdg — external signal delivery to a running workflow instance. Delivery is
/// exactly-once into the journal (dedup on the producer-supplied signal id, consumed at a deterministic step
/// ordinal), wakes a parked instance, and replays from the journal without re-consuming from the inbox.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
public sealed class WorkflowSignalDeliveryShould
{
    private const string WorkflowName = "approval";
    private const string SignalName = "Approved";

    [Fact]
    public async Task WakeAParkedInstance_AndReturnTheSignalPayload()
    {
        var sink = new Sink();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false));
        const string instanceId = "inst-wake";

        // The body parks on WaitForSignalAsync: the episode journals the wait and ends.
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(WorkflowName, instanceId, "in", CancellationToken.None);
            (await executor.GetStatusAsync(instanceId, CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
        }

        sink.Values.ShouldBeEmpty();
        (await provider.ResumeDueAsync()).ShouldBe(0, "an instance waiting for a signal is not due until one arrives");

        // Delivery admits the signal and wakes the instance in the index, from any node.
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "yes", CancellationToken.None);
        }

        (await provider.ResumeDueAsync()).ShouldBe(1, "the signal made the instance due");
        sink.Values.ShouldContain("yes");
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            (await executor.GetStatusAsync(instanceId, CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
        }
    }

    [Fact]
    public async Task RefuseASignalToACompletedInstance_AndAdmitOneToARunningInstance()
    {
        var sink = new Sink();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false));
        await using var scope = provider.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();

        // Liveness: a running (parked) instance accepts the signal.
        await executor.StartAsync(WorkflowName, "inst-open", "in", CancellationToken.None);
        await executor.SignalAsync("inst-open", SignalName, "sig-a", "a", CancellationToken.None);
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await executor.GetStatusAsync("inst-open", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);

        // Safety: the completed instance refuses the next one rather than admitting it to be dropped.
        var refused = await Should.ThrowAsync<WorkflowNotRunningException>(async () =>
            await executor.SignalAsync("inst-open", SignalName, "sig-b", "b", CancellationToken.None));
        refused.Status.ShouldBe(WorkflowStatus.Completed);
        sink.Values.ShouldBe(["a"]);
    }

    [Fact]
    public async Task DedupDuplicateDelivery_JournalingTheSignalExactlyOnce()
    {
        var sink = new Sink();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false));
        var journal = provider.GetRequiredService<IEventStore>();
        const string instanceId = "inst-dedup";

        // Deliver the same signal id twice BEFORE starting — the second admission is a no-op.
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.SignalAsync(instanceId, SignalName, "sig-dup", "once", CancellationToken.None);
            await executor.SignalAsync(instanceId, SignalName, "sig-dup", "twice", CancellationToken.None);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(WorkflowName, instanceId, "in", CancellationToken.None);
        }

        // Exactly one SignalReceived journaled; the payload is the first (only) admitted signal.
        (await CountAsync(journal, instanceId, nameof(SignalReceived))).ShouldBe(1);
        sink.Values.ShouldHaveSingleItem().ShouldBe("once");
    }

    [Fact]
    public async Task ReplayConsumedSignalFromJournal_WithoutReConsuming()
    {
        var sink = new Sink();
        var crash = new CrashFlag(shouldCrash: true);
        await using var provider = BuildProvider(sink, crash);
        var journal = provider.GetRequiredService<IEventStore>();
        const string instanceId = "inst-replay-signal";

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.SignalAsync(instanceId, SignalName, "sig-r", "approved", CancellationToken.None);
        }

        // Phase 1 — consume the signal, then crash before completion. SignalReceived is journaled.
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await executor.StartAsync(WorkflowName, instanceId, "in", CancellationToken.None));
        }

        (await CountAsync(journal, instanceId, nameof(SignalReceived))).ShouldBe(1);

        // Phase 2 — resume: the signal replays from the journal (no re-consume), and the instance completes.
        crash.ShouldCrash = false;
        (await provider.ResumeDueAsync()).ShouldBe(1);
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            (await executor.GetStatusAsync(instanceId, CancellationToken.None))
                .ShouldBe(WorkflowStatus.Completed);
        }

        (await CountAsync(journal, instanceId, nameof(SignalReceived)))
            .ShouldBe(1, "a consumed signal is replayed from the journal, never re-consumed");
    }

    [Fact]
    public async Task PruneAConsumedSignalFromTheInbox_ButKeepOneThatIsNotYetConsumed()
    {
        var sink = new Sink();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false));
        var inbox = provider.GetRequiredService<IWorkflowSignalInbox>();
        const string instanceId = "inst-prune";

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(SignalThenParkName, instanceId, "in", CancellationToken.None);
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "a", CancellationToken.None);
        }

        // Liveness: an admitted, unconsumed signal stays in the inbox.
        (await inbox.DrainAsync(instanceId, CancellationToken.None)).Select(e => e.SignalId).ShouldBe(["sig-1"]);

        // The episode journals SignalReceived for sig-1 and parks on a timer: no later drain, no terminal
        // release, so only the delete that follows the append can empty the inbox.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        sink.Values.ShouldBe(["a"]);

        // Safety of the shrink: the consumed signal is gone from the inbox once it is journaled.
        (await inbox.DrainAsync(instanceId, CancellationToken.None))
            .ShouldBeEmpty("a signal recorded by SignalReceived is deleted from the inbox");
    }

    [Fact]
    public async Task NeitherLoseNorRedeliverASignal_WhenTheProcessDiesBetweenJournalAndPrune()
    {
        var sink = new Sink();
        var faulty = new PruneFailingInbox();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false), faulty);
        var journal = provider.GetRequiredService<IEventStore>();
        const string instanceId = "inst-prune-crash";

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(TwoStepName, instanceId, "in", CancellationToken.None);
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "a", CancellationToken.None);
        }

        // sig-1 is journaled; its delete never lands (the process "died" between the two).
        faulty.FailRemoves = true;
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await faulty.DrainAsync(instanceId, CancellationToken.None)).Select(e => e.SignalId).ShouldBe(["sig-1"]);

        // The producer redelivers sig-1 and sends the second signal; deletes work again.
        faulty.FailRemoves = false;
        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "a-again", CancellationToken.None);
            await executor.SignalAsync(instanceId, SecondSignalName, "sig-2", "b", CancellationToken.None);
        }

        (await provider.ResumeDueAsync()).ShouldBe(1);

        // Not redelivered: sig-1 was consumed once and replays from the journal; not lost: sig-2 arrived.
        sink.Values.ShouldBe(["ab"]);
        (await CountAsync(journal, instanceId, nameof(SignalReceived))).ShouldBe(2);

        // The instance is parked on its trailing timer, so no terminal release empties the inbox: the
        // leftover consumed row is deleted by the later episode's drain.
        (await faulty.DrainAsync(instanceId, CancellationToken.None))
            .ShouldBeEmpty("the leftover consumed signal is deleted by a later episode");
    }

    [Fact]
    public async Task EmptyTheInboxOfAnInstanceThatEnds()
    {
        var sink = new Sink();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false));
        var inbox = provider.GetRequiredService<IWorkflowSignalInbox>();
        const string instanceId = "inst-prune-end";

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(WorkflowName, instanceId, "in", CancellationToken.None);
            await executor.SignalAsync(instanceId, "Unawaited", "noise-1", "x", CancellationToken.None);
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "yes", CancellationToken.None);
        }

        (await inbox.DrainAsync(instanceId, CancellationToken.None)).Count.ShouldBe(2);
        (await provider.ResumeDueAsync()).ShouldBe(1);

        // A completed instance never drains again, so a signal nobody awaited is deleted with it.
        (await inbox.DrainAsync(instanceId, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task KeepASignalInTheInbox_WhenItsSignalReceivedAppendFails()
    {
        var sink = new Sink();
        var store = new SignalFaultingStore { FaultNextSignalReceived = true };
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false), store: store);
        const string instanceId = "inst-prune-fault";

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(WorkflowName, instanceId, "in", CancellationToken.None);
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "yes", CancellationToken.None);
        }

        // The episode drains sig-1 and fails to journal it: an engine condition, retried.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        store.FaultNextSignalReceived.ShouldBeFalse("the fault was injected");
        (await provider.GetRequiredService<IWorkflowSignalInbox>().DrainAsync(instanceId, CancellationToken.None))
            .Select(e => e.SignalId).ShouldBe(["sig-1"], "a signal not yet journaled must not be deleted");

        // The retry finds it and completes.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        sink.Values.ShouldBe(["yes"]);
    }

    /// <summary>
    /// The interleaving the model found once the inbox was pruned: a superseded episode consumes the signal
    /// and parks on a timer; the signal is deleted; the current holder, replaying the older prefix, finds no
    /// signal. It must not park with no wake time, or the instance is never resumed.
    /// </summary>
    [Fact]
    public async Task NotParkOnAViewAnotherEpisodeOvertook_WhenTheSignalWasConsumedAndPruned()
    {
        var sink = new Sink();
        var gated = new GatedInbox();
        await using var provider = BuildProvider(sink, crash: new CrashFlag(false), gated);
        var index = provider.GetRequiredService<IWorkflowInstanceIndex>();
        const string instanceId = "inst-overtaken";

        await using (var scope = provider.CreateAsyncScope())
        {
            var executor = scope.ServiceProvider.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync(SignalThenParkName, instanceId, "in", CancellationToken.None);
            await executor.SignalAsync(instanceId, SignalName, "sig-1", "a", CancellationToken.None);
        }

        var current = (await index.ClaimDueAsync("current", 1, TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldHaveSingleItem();
        var superseded = current with { Owner = "superseded", FencingToken = current.FencingToken - 1 };

        // The current holder loads the journal (started, awaited), then stalls at its inbox drain.
        gated.HoldNextDrain();
        var currentEpisode = RunEpisodeAsync(provider, current);
        await gated.DrainHeld;

        // Meanwhile the superseded episode consumes sig-1, the inbox deletes it, and it parks on its timer.
        await RunEpisodeAsync(provider, superseded);
        sink.Values.ShouldBe(["a"]);
        (await gated.DrainAsync(instanceId, CancellationToken.None)).ShouldBeEmpty();

        gated.ReleaseDrain();
        await currentEpisode;

        // Liveness: the instance is still due, so its timer is not forgotten.
        (await index.ClaimDueAsync("next", 1, TimeSpan.FromMinutes(1), CancellationToken.None))
            .ShouldHaveSingleItem("an episode overtaken while it waited for a signal must leave the instance due");
    }

    private static async Task RunEpisodeAsync(ServiceProvider provider, WorkflowIndexClaim claim)
    {
        using var tenant = TenantContextHolder.BeginScope(claim.Key.TenantId);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowExecutor>()
            .RunEpisodeAsync(claim, start: null, rethrowEngineErrors: false, CancellationToken.None);
    }

    // The in-process inbox whose next drain can be held, to interleave two episodes.
    private sealed class GatedInbox : IWorkflowSignalInbox
    {
        private readonly InMemoryWorkflowSignalInbox _inner = new(UntenantedContext.Instance);
        private TaskCompletionSource? _entered;
        private TaskCompletionSource? _release;

        public Task DrainHeld => _entered!.Task;

        public void HoldNextDrain()
        {
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseDrain() => _release!.TrySetResult();

        public ValueTask<bool> TryEnqueueAsync(string instanceId, string signalId, string signalName, string? payloadJson, CancellationToken cancellationToken) =>
            _inner.TryEnqueueAsync(instanceId, signalId, signalName, payloadJson, cancellationToken);

        public async ValueTask<IReadOnlyList<WorkflowSignalEntry>> DrainAsync(string instanceId, CancellationToken cancellationToken)
        {
            if (_release is { Task.IsCompleted: false } release && _entered is { Task.IsCompleted: false } entered)
            {
                entered.TrySetResult();
                await release.Task;
            }

            return await _inner.DrainAsync(instanceId, cancellationToken);
        }

        public ValueTask<int> RemoveAsync(string instanceId, IReadOnlyCollection<string>? signalIds, CancellationToken cancellationToken) =>
            _inner.RemoveAsync(instanceId, signalIds, cancellationToken);
    }

    private const string TwoStepName = "two-step";
    private const string SignalThenParkName = "signal-then-park";
    private const string SecondSignalName = "Shipped";

    private static ServiceProvider BuildProvider(Sink sink, CrashFlag crash, IWorkflowSignalInbox? inbox = null, SignalFaultingStore? store = null)
    {
        var services = new ServiceCollection();
        if (inbox is not null)
        {
            services.AddSingleton(inbox);
        }

        services.AddWorkflow<string, object?>(TwoStepName, async (context, input, cancellationToken) =>
        {
            var first = await context.WaitForSignalAsync<string>(SignalName, cancellationToken);
            sink.Values.Add(first + await context.WaitForSignalAsync<string>(SecondSignalName, cancellationToken));
            await context.CreateTimerAsync(TimeSpan.FromHours(1), cancellationToken);
            return null;
        });
        services.AddWorkflow<string, object?>(SignalThenParkName, async (context, input, cancellationToken) =>
        {
            sink.Values.Add(await context.WaitForSignalAsync<string>(SignalName, cancellationToken));
            await context.CreateTimerAsync(TimeSpan.FromHours(1), cancellationToken);
            return null;
        });
        services.AddInMemoryEventStore();
        services.AddSingleton<IEventStore>(sp => store is null ? sp.GetRequiredKeyedService<IEventStore>("inmemory") : store.Wrap(sp.GetRequiredKeyedService<IEventStore>("inmemory")));
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddSingleton(sink);
        services.AddSingleton(crash);
        services.AddWorkflows();
        services.RetryEngineErrorsImmediately();
        services.AddWorkflow<string, object?>(WorkflowName, async (context, input, cancellationToken) =>
        {
            var payload = await context.WaitForSignalAsync<string>(SignalName, cancellationToken);
            sink.Values.Add(payload);
            if (crash.ShouldCrash)
            {
                throw new OperationCanceledException("simulated crash before completion");
            }

            return payload;
        });
        return services.BuildServiceProvider();
    }

    private static async ValueTask<int> CountAsync(IEventStore journal, string instanceId, string eventType)
    {
        var stored = await journal.LoadAsync(instanceId, "WorkflowInstance", CancellationToken.None);
        return stored.Count(se => se.EventType.Contains(eventType, StringComparison.Ordinal));
    }

    private sealed class Sink
    {
        public List<string> Values { get; } = [];
    }

    // The in-process inbox whose deletes can be made to fail, standing for a process that dies after the
    // journal append and before the delete.
    private sealed class PruneFailingInbox : IWorkflowSignalInbox
    {
        private readonly InMemoryWorkflowSignalInbox _inner = new(UntenantedContext.Instance);

        public bool FailRemoves { get; set; }

        public ValueTask<bool> TryEnqueueAsync(string instanceId, string signalId, string signalName, string? payloadJson, CancellationToken cancellationToken) =>
            _inner.TryEnqueueAsync(instanceId, signalId, signalName, payloadJson, cancellationToken);

        public ValueTask<IReadOnlyList<WorkflowSignalEntry>> DrainAsync(string instanceId, CancellationToken cancellationToken) =>
            _inner.DrainAsync(instanceId, cancellationToken);

        public ValueTask<int> RemoveAsync(string instanceId, IReadOnlyCollection<string>? signalIds, CancellationToken cancellationToken) =>
            FailRemoves ? throw new InvalidOperationException("simulated crash before the delete") : _inner.RemoveAsync(instanceId, signalIds, cancellationToken);
    }

    // Fails the next SignalReceived append before it commits.
    private sealed class SignalFaultingStore
    {
        public bool FaultNextSignalReceived { get; set; }

        public IEventStore Wrap(IEventStore inner) => new Store(this, inner);

        private sealed class Store(SignalFaultingStore owner, IEventStore inner) : IEventStore, IEventStoreStreamReader
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(IEventStoreStreamReader) ? this : null;

            public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, CancellationToken ct) =>
                inner.LoadAsync(id, type, ct);

            public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, long version, CancellationToken ct) =>
                inner.LoadAsync(id, type, version, ct);

            public ValueTask<AppendResult> AppendAsync(
                string id, string type, IEnumerable<EventData> events, long version, CancellationToken ct)
            {
                var list = events.ToList();
                if (owner.FaultNextSignalReceived && list.Any(e => e.EventType == MessageNameHelper.GetName(typeof(SignalReceived))))
                {
                    owner.FaultNextSignalReceived = false;
                    throw new IOException("transient store fault before commit");
                }

                return inner.AppendAsync(id, type, list, version, ct);
            }

            public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken ct) =>
                Reader.GetHeadAsync(tenant, id, type, ct);

            public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(
                KeyedTenantPartition tenant, string id, string type, long afterVersion, int maxCount, CancellationToken ct) =>
                Reader.LoadPageAsync(tenant, id, type, afterVersion, maxCount, ct);

            private IEventStoreStreamReader Reader =>
                (IEventStoreStreamReader)inner.GetService(typeof(IEventStoreStreamReader))!;
        }
    }

    private sealed class CrashFlag(bool shouldCrash)
    {
        public bool ShouldCrash { get; set; } = shouldCrash;
    }
}
