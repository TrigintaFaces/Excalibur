// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// Suspend and resume, read-only queries, activity heartbeats and child workflows, through the real
/// registration and the in-process index.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Workflows")]
public sealed class WorkflowControlShould
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ suspend / resume

    [Fact]
    public async Task NotRunASuspendedInstance_NorLetASignalMakeItDue_UntilItIsResumed()
    {
        var host = new Host();
        var sink = new List<string>();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("approval", async (context, input, ct) =>
            {
                var answer = await context.WaitForSignalAsync<string>("go", ct);
                sink.Add(answer);
                return answer;
            }));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var control = provider.GetRequiredService<IWorkflowInstanceControl>();

        await executor.StartAsync("approval", "inst", "in", CancellationToken.None);
        (await control.SuspendAsync("inst", "maintenance", CancellationToken.None)).ShouldBeTrue();
        (await control.SuspendAsync("inst", "again", CancellationToken.None)).ShouldBeFalse("already suspended");
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Suspended);

        // The suspension wakes the instance once, and that episode releases its entry Suspended.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        var admin = provider.GetRequiredService<IWorkflowStoreAdmin>();
        (await admin.GetSummaryAsync("inst", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Suspended);

        // Safety: the signal is admitted but does not make the instance due, and nothing runs its body.
        await executor.SignalAsync("inst", "go", "sig-1", "yes", CancellationToken.None);
        (await provider.ResumeDueAsync()).ShouldBe(0, "a suspended entry is not claimed");
        sink.ShouldBeEmpty();

        // Liveness: resuming makes it due, and the signal admitted while suspended is consumed.
        (await control.ResumeAsync("inst", "done", CancellationToken.None)).ShouldBeTrue();
        (await provider.ResumeDueAsync()).ShouldBe(1);
        sink.ShouldBe(["yes"]);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
        (await control.ResumeAsync("inst", "late", CancellationToken.None)).ShouldBeFalse("an ended instance");
    }

    [Fact]
    public async Task ParkASuspendedInstanceThatWasAlreadyDue_WithoutRunningItsBody()
    {
        var host = new Host();
        var calls = new List<string>();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("timed", async (context, input, ct) =>
            {
                await context.CreateTimerAsync(TimeSpan.FromMinutes(1), ct);
                calls.Add("after-timer");
                return input;
            }));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var control = provider.GetRequiredService<IWorkflowInstanceControl>();

        await executor.StartAsync("timed", "inst", "in", CancellationToken.None);
        (await control.SuspendAsync("inst", "hold", CancellationToken.None)).ShouldBeTrue();
        host.Clock.Advance(TimeSpan.FromMinutes(2));

        // The timer made it due before the suspension; one episode parks it, and then it is never due again.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        calls.ShouldBeEmpty();
        host.Clock.Advance(TimeSpan.FromHours(1));
        (await provider.ResumeDueAsync()).ShouldBe(0);

        (await control.ResumeAsync("inst", "go", CancellationToken.None)).ShouldBeTrue();
        (await provider.ResumeDueAsync()).ShouldBe(1);
        calls.ShouldBe(["after-timer"]);
    }

    [Fact]
    public async Task LiftTheSuspensionOnARetriedResume_WhenTheFirstFailedAfterJournaling()
    {
        var host = new Host { FailFirstResumeAfterCommit = true };
        var sink = new List<string>();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("waiting", async (context, input, ct) =>
            {
                var answer = await context.WaitForSignalAsync<string>("go", ct);
                sink.Add(answer);
                return answer;
            }));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var control = provider.GetRequiredService<IWorkflowInstanceControl>();

        await executor.StartAsync("waiting", "inst", "in", CancellationToken.None);
        await executor.SignalAsync("inst", "go", "sig-1", "yes", CancellationToken.None);
        (await control.SuspendAsync("inst", "hold", CancellationToken.None)).ShouldBeTrue();
        (await provider.ResumeDueAsync()).ShouldBe(1);

        // The resumption is journaled, then the store faults before the index is lifted.
        await Should.ThrowAsync<IOException>(async () => await control.ResumeAsync("inst", "go", CancellationToken.None));
        (await provider.ResumeDueAsync()).ShouldBe(0, "the entry is still suspended");

        // The retry finds the journal already resumed, and still lifts the entry.
        (await control.ResumeAsync("inst", "go", CancellationToken.None)).ShouldBeFalse("the journal was already resumed");
        (await provider.ResumeDueAsync()).ShouldBe(1);
        sink.ShouldBe(["yes"]);
    }

    [Fact]
    public async Task TerminateASuspendedInstance_AndEndItsEntry()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("waiting", async (context, input, ct) => await context.WaitForSignalAsync<string>("go", ct)));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var control = provider.GetRequiredService<IWorkflowInstanceControl>();
        var admin = provider.GetRequiredService<IWorkflowStoreAdmin>();

        await executor.StartAsync("waiting", "inst", "in", CancellationToken.None);
        (await control.SuspendAsync("inst", "hold", CancellationToken.None)).ShouldBeTrue();
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await admin.GetSummaryAsync("inst", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Suspended);

        // The termination lifts the suspension, so the entry is released terminal rather than left suspended.
        (await executor.TerminateAsync("inst", "operator", CancellationToken.None)).ShouldBeTrue();
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await admin.GetSummaryAsync("inst", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Terminated);
    }

    // ------------------------------------------------------------------ queries

    [Fact]
    public async Task AnswerAQueryFromReplayedState_WithoutAppendingOrRunningAnything()
    {
        var host = new Host();
        var work = new CountingActivity();
        await using var provider = host.Build(services =>
        {
            services.AddSingleton(work);
            services.AddActivity<CountingActivity, string, string>("work");
            services.AddWorkflow<string, string>("staged", async (context, input, ct) =>
            {
                var stage = "started";
                context.SetQueryHandler("stage", () => stage);
                _ = await context.CallActivityAsync<string>("work", input, ct);
                stage = "worked";
                _ = await context.WaitForSignalAsync<string>("go", ct);
                stage = "signalled";
                _ = await context.CallActivityAsync<string>("work", input, ct);
                return stage;
            });
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var control = provider.GetRequiredService<IWorkflowInstanceControl>();
        var journal = provider.GetRequiredService<IEventStore>();

        await executor.StartAsync("staged", "inst", "in", CancellationToken.None);
        await executor.SignalAsync("inst", "go", "sig-1", "x", CancellationToken.None);
        var before = (await journal.LoadAsync("inst", "WorkflowInstance", CancellationToken.None)).Count;
        work.Calls.ShouldBe(1);

        // The replay reaches the signal step, which would consume the admitted signal: it stops there.
        (await control.QueryAsync<string>("inst", "stage", CancellationToken.None)).ShouldBe("worked");
        (await journal.LoadAsync("inst", "WorkflowInstance", CancellationToken.None)).Count.ShouldBe(before, "a query appends nothing");
        work.Calls.ShouldBe(1, "a query runs no activity");
        (await provider.GetRequiredService<IWorkflowSignalInbox>().DrainAsync("inst", CancellationToken.None)).Count
            .ShouldBe(1, "a query consumes no signal");

        await Should.ThrowAsync<KeyNotFoundException>(async () =>
            await control.QueryAsync<string>("inst", "unknown", CancellationToken.None));
        await Should.ThrowAsync<KeyNotFoundException>(async () =>
            await control.QueryAsync<string>("missing", "stage", CancellationToken.None));

        // Liveness: after the instance moves on, the query follows it.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await control.QueryAsync<string>("inst", "stage", CancellationToken.None)).ShouldBe("signalled");
    }

    // ------------------------------------------------------------------ heartbeats

    [Fact]
    public async Task FailAnAttemptThatStopsHeartbeating_ButNotOneThatKeepsHeartbeating()
    {
        var host = new Host();
        var beater = new BeatingActivity(host.Clock);
        var policy = new ActivityRetryPolicy { MaxAttempts = 1, HeartbeatTimeout = TimeSpan.FromSeconds(10) };
        await using var provider = host.Build(services =>
        {
            services.AddSingleton(beater);
            services.AddActivity<BeatingActivity, string, string>("beating", policy);
            services.AddWorkflow<string, string>("beat", async (context, input, ct) =>
                await context.CallActivityAsync<string>("beating", input, ct));
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        // Liveness: an attempt that runs 30 seconds but heartbeats every 5 is not cancelled.
        beater.BeatEvery = TimeSpan.FromSeconds(5);
        var alive = executor.StartAsync("beat", "alive", "in", CancellationToken.None).AsTask();
        for (var i = 0; i < 6; i++)
        {
            await beater.WaitingAsync();
            host.Clock.Advance(TimeSpan.FromSeconds(5));
        }

        await alive.WaitAsync(TimeSpan.FromSeconds(10));
        (await executor.GetStatusAsync("alive", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);

        // Safety: one that stops heartbeating is cancelled at the heartbeat timeout and its step fails.
        beater.BeatEvery = null;
        var stuck = executor.StartAsync("beat", "stuck", "in", CancellationToken.None).AsTask();
        await beater.WaitingAsync();
        host.Clock.Advance(TimeSpan.FromSeconds(10));
        await stuck.WaitAsync(TimeSpan.FromSeconds(10));
        (await executor.GetStatusAsync("stuck", CancellationToken.None)).ShouldBe(WorkflowStatus.Faulted);
    }

    // ------------------------------------------------------------------ child workflows

    [Fact]
    public async Task RunAChildAndReturnItsResult_ThroughTheJournalAndTheIndex()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
        {
            services.AddWorkflow<string, string>("child", async (context, input, ct) =>
                input + ":" + await context.WaitForSignalAsync<string>("go", ct));
            services.AddWorkflow<string, string>("parent", async (context, input, ct) =>
                "parent(" + await context.CallChildWorkflowAsync<string>("child", input, ParentClosePolicy.Terminate, ct) + ")");
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var childId = "p!0";

        await executor.StartAsync("parent", "p", "in", CancellationToken.None);
        (await executor.GetStatusAsync(childId, CancellationToken.None)).ShouldBe(WorkflowStatus.Running);

        // The child is a real instance: the pump runs it and it waits for its own signal.
        _ = await provider.ResumeDueAsync();
        (await executor.GetStatusAsync("p", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
        await executor.SignalAsync(childId, "go", "sig-1", "yes", CancellationToken.None);

        // The child ends, wakes its parent, and the parent journals the outcome and completes.
        for (var i = 0; i < 4 && await executor.GetStatusAsync("p", CancellationToken.None) != WorkflowStatus.Completed; i++)
        {
            _ = await provider.ResumeDueAsync();
        }

        var state = await executor.GetStateAsync("p", CancellationToken.None);
        state!.Status.ShouldBe(WorkflowStatus.Completed);
        state.ResultJson.ShouldBe("\"parent(in:yes)\"");
        (await executor.GetStatusAsync(childId, CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    [Fact]
    public async Task SurfaceAFailedChild_AndApplyTheParentClosePolicyWhenTheParentEndsFirst()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
        {
            services.AddWorkflow<string, string>("failing", (_, _, _) => throw new InvalidOperationException("child declined"));
            services.AddWorkflow<string, string>("waiting", async (context, input, ct) =>
                await context.WaitForSignalAsync<string>("never", ct));
            services.AddWorkflow<string, string>("catches", async (context, input, ct) =>
            {
                try
                {
                    return await context.CallChildWorkflowAsync<string>("failing", input, ParentClosePolicy.Terminate, ct);
                }
                catch (WorkflowActivityException ex)
                {
                    return "caught:" + ex.Message.Contains("child declined", StringComparison.Ordinal);
                }
            });
            services.AddWorkflow<string, string>("terminating", async (context, input, ct) =>
                await context.CallChildWorkflowAsync<string>("waiting", input, ParentClosePolicy.Terminate, ct));
            services.AddWorkflow<string, string>("abandoning", async (context, input, ct) =>
                await context.CallChildWorkflowAsync<string>("waiting", input, ParentClosePolicy.Abandon, ct));
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        await executor.StartAsync("catches", "c", "in", CancellationToken.None);
        for (var i = 0; i < 4; i++)
        {
            _ = await provider.ResumeDueAsync();
        }

        (await executor.GetStateAsync("c", CancellationToken.None))!.ResultJson.ShouldBe("\"caught:True\"");

        // Terminate: the parent ends while its child waits, and the child is terminated with it.
        await executor.StartAsync("terminating", "t", "in", CancellationToken.None);
        _ = await provider.ResumeDueAsync();
        (await executor.TerminateAsync("t", "operator", CancellationToken.None)).ShouldBeTrue();
        for (var i = 0; i < 3; i++)
        {
            _ = await provider.ResumeDueAsync();
        }

        (await executor.GetStatusAsync("t!0", CancellationToken.None)).ShouldBe(WorkflowStatus.Terminated);

        // Abandon: the child keeps running.
        await executor.StartAsync("abandoning", "a", "in", CancellationToken.None);
        _ = await provider.ResumeDueAsync();
        (await executor.TerminateAsync("a", "operator", CancellationToken.None)).ShouldBeTrue();
        for (var i = 0; i < 3; i++)
        {
            _ = await provider.ResumeDueAsync();
        }

        (await executor.GetStatusAsync("a!0", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
    }

    /// <summary>
    /// The interleaving the model found: the parent journaled the child call but the child never started
    /// before the parent ended. The parent-close policy must fence the empty child journal, or a superseded
    /// parent episode could start a child afterwards that nothing would ever run.
    /// </summary>
    [Fact]
    public async Task FenceAChildThatNeverStarted_WhenItsParentEnds()
    {
        var host = new Host { FailFirstChildStart = true };
        await using var provider = host.Build(services =>
        {
            services.AddWorkflow<string, string>("waiting", async (context, input, ct) => await context.WaitForSignalAsync<string>("never", ct));
            services.AddWorkflow<string, string>("parent", async (context, input, ct) =>
                await context.CallChildWorkflowAsync<string>("waiting", input, ParentClosePolicy.Terminate, ct));
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var journal = provider.GetRequiredService<IEventStore>();

        await Should.ThrowAsync<IOException>(async () => await executor.StartAsync("parent", "p", "in", CancellationToken.None));
        (await executor.GetStatusAsync("p!0", CancellationToken.None)).ShouldBeNull("the child's start failed");

        (await executor.TerminateAsync("p", "operator", CancellationToken.None)).ShouldBeTrue();
        _ = await provider.ResumeDueAsync();

        (await executor.GetStatusAsync("p!0", CancellationToken.None)).ShouldBe(WorkflowStatus.Terminated);
        var late = await journal.AppendAsync(
            "p!0",
            "WorkflowInstance",
            [new WorkflowStarted { EventId = Guid.NewGuid().ToString("N"), AggregateId = "p!0", Version = 0, WorkflowName = "waiting", InputJson = "\"in\"" }],
            -1,
            CancellationToken.None);
        late.Success.ShouldBeFalse("the tombstone fences a late start");
    }

    // ------------------------------------------------------------------ visibility

    [Fact]
    public async Task ListInstancesThroughTheRegisteredAdmin_WithTheOutcomeTheDriverRecorded()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
        {
            services.AddWorkflow<string, string>("quick", (_, input, _) => ValueTask.FromResult(input));
            services.AddWorkflow<string, string>("broken", (_, _, _) => throw new InvalidOperationException("no"));
            services.AddWorkflow<string, string>("waits", async (context, input, ct) => await context.WaitForSignalAsync<string>("go", ct));
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var admin = provider.GetRequiredService<IWorkflowStoreAdmin>();

        await executor.StartAsync("quick", "q", "in", CancellationToken.None);
        await executor.StartAsync("broken", "b", "in", CancellationToken.None);
        await executor.StartAsync("waits", "w", "in", CancellationToken.None);

        (await admin.GetSummaryAsync("q", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Completed);
        (await admin.GetSummaryAsync("b", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Faulted);
        (await admin.GetSummaryAsync("w", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Running);
        (await admin.QueryWorkflowsAsync(new WorkflowQueryFilter { Status = WorkflowStatus.Faulted }, CancellationToken.None))
            .Select(s => s.InstanceId).ShouldBe(["b"]);
        var statistics = await admin.GetStatisticsAsync(CancellationToken.None);
        (statistics.Running, statistics.Completed, statistics.Faulted, statistics.Total).ShouldBe((1L, 1L, 1L, 3L));
    }

    // ------------------------------------------------------------------ fixtures

    private sealed class Host
    {
        public FakeTimeProvider Clock { get; } = new(Start);

        public bool FailFirstChildStart { get; init; }

        public bool FailFirstResumeAfterCommit { get; init; }

        public ServiceProvider Build(Action<IServiceCollection> register)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Clock);
            register(services);
            services.AddInMemoryEventStore();
            services.AddSingleton<IEventStore>(sp => FailFirstChildStart || FailFirstResumeAfterCommit
                ? new ChildStartFaultingStore(sp.GetRequiredKeyedService<IEventStore>("inmemory"), sp.GetRequiredService<IEventSerializer>())
                    { AfterCommitOnResumed = FailFirstResumeAfterCommit }
                : sp.GetRequiredKeyedService<IEventStore>("inmemory"));
            services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
            services.AddWorkflows();
            services.RetryEngineErrorsImmediately();
            return services.BuildServiceProvider();
        }
    }

    // Fails the first WorkflowStarted append of a child instance, before it commits; or, with
    // AfterCommitOnResumed, the first WorkflowResumed append after it commits.
    private sealed class ChildStartFaultingStore(IEventStore inner, IEventSerializer serializer) : IEventStore, IEventStoreStreamReader
    {
        private bool _failed;

        public bool AfterCommitOnResumed { get; init; }

        public object? GetService(Type serviceType) => serviceType == typeof(IEventStoreStreamReader) ? this : null;

        public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, CancellationToken ct) => inner.LoadAsync(id, type, ct);

        public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, long version, CancellationToken ct) =>
            inner.LoadAsync(id, type, version, ct);

        public ValueTask<AppendResult> AppendAsync(string id, string type, IEnumerable<EventData> events, long version, CancellationToken ct)
        {
            var list = events.ToList();
            if (AfterCommitOnResumed)
            {
                return AppendThenFaultAsync(id, type, list, version, ct);
            }

            if (!_failed && list.Any(e => e.EventType == "Excalibur.Workflows.WorkflowStarted"
                && serializer.DeserializeEvent(e.Data.ToArray(), typeof(WorkflowStarted))
                is WorkflowStarted { ParentInstanceId: not null }))
            {
                _failed = true;
                throw new IOException("store fault before commit");
            }

            return inner.AppendAsync(id, type, list, version, ct);
        }

        public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken ct) =>
            Reader.GetHeadAsync(tenant, id, type, ct);

        private async ValueTask<AppendResult> AppendThenFaultAsync(string id, string type, List<EventData> list, long version, CancellationToken ct)
        {
            var result = await inner.AppendAsync(id, type, list, version, ct);
            if (!_failed && list.Any(e => e.EventType == "Excalibur.Workflows.WorkflowResumed"))
            {
                _failed = true;
                throw new IOException("store fault after commit");
            }

            return result;
        }

        public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(
            KeyedTenantPartition tenant, string id, string type, long afterVersion, int maxCount, CancellationToken ct) =>
            Reader.LoadPageAsync(tenant, id, type, afterVersion, maxCount, ct);

        private IEventStoreStreamReader Reader => (IEventStoreStreamReader)inner.GetService(typeof(IEventStoreStreamReader))!;
    }

    private sealed class CountingActivity : IActivity<string, string>
    {
        public int Calls { get; private set; }

        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(input);
        }
    }

    private sealed class BeatingActivity(TimeProvider clock) : IActivity<string, string>
    {
        private readonly System.Threading.Channels.Channel<int> _registered = System.Threading.Channels.Channel.CreateUnbounded<int>();

        public TimeSpan? BeatEvery { get; set; }

        // Completes once the activity has registered its next delay, so the test's clock step reaches it.
        public Task WaitingAsync() => _registered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public async ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            for (var beat = 0; beat < 6; beat++)
            {
                var delay = Task.Delay(BeatEvery ?? Timeout.InfiniteTimeSpan, clock, cancellationToken);
                _ = _registered.Writer.TryWrite(beat);
                await delay;
                context.Heartbeat();
            }

            return input;
        }
    }
}
