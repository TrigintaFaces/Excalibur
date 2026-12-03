// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// The driver contract: episodes that park instead of waiting, a pump that resumes them, terminal events
/// only for business outcomes, terminate, retry, continue-as-new, orphans, and the activity context.
/// Every host is wired through <c>AddWorkflows</c> and resolved from the real container.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
public sealed class WorkflowDriverShould
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CompleteAWorkflowWhoseBodyHandlesAnActivityFailure()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
        {
            services.AddWorkflow<string, string>("handled", async (context, input, ct) =>
            {
                try
                {
                    return await context.CallActivityAsync<string>("fail", input, ct);
                }
                catch (WorkflowActivityException)
                {
                    return await context.WaitForSignalAsync<string>("compensated", ct);
                }
            });
            services.AddActivity<FailingActivity, string, string>("fail");
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        await executor.StartAsync("handled", "inst", "in", CancellationToken.None);

        // The ActivityFailed in the journal is not the workflow's outcome: the body handled it and is
        // still running, waiting for its compensation to be confirmed.
        (await host.CountAsync(provider, "inst", nameof(ActivityFailed))).ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
        (await executor.GetStateAsync("inst", CancellationToken.None))!.Status.ShouldBe(WorkflowStatus.Running);

        await executor.SignalAsync("inst", "compensated", "c1", "done", CancellationToken.None);
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    [Fact]
    public async Task FailOnABusinessException_ButKeepRunningOnAnEngineCondition()
    {
        var host = new Host();
        var mode = new ThrowMode();
        await using var provider = host.Build(services =>
        {
            services.AddSingleton(mode);
            services.AddWorkflow<string, string>("thrower", (_, _, _) =>
                mode.Engine
                    ? throw new WorkflowConcurrencyException("x", "simulated conflict")
                    : throw new ArgumentException("bad order"));
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        // Engine condition: never terminal; the instance is released for retry and the error surfaces.
        mode.Engine = true;
        await Should.ThrowAsync<WorkflowConcurrencyException>(async () =>
            await executor.StartAsync("thrower", "engine", "in", CancellationToken.None));
        (await executor.GetStatusAsync("engine", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
        (await host.CountAsync(provider, "engine", nameof(WorkflowFailed))).ShouldBe(0);

        // Business exception: the workflow fails, with the message journaled.
        mode.Engine = false;
        await executor.StartAsync("thrower", "business", "in", CancellationToken.None);
        var state = await executor.GetStateAsync("business", CancellationToken.None);
        state!.Status.ShouldBe(WorkflowStatus.Faulted);
        state.FailureReason.ShouldBe("bad order");

        // And the engine-stalled instance, once the condition clears, fails for its business reason too:
        // nothing about the earlier retries was recorded as an outcome.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await executor.GetStatusAsync("engine", CancellationToken.None)).ShouldBe(WorkflowStatus.Faulted);
    }

    [Fact]
    public async Task TerminateARunningInstance_AndRefuseTerminatingOneThatHasEnded()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("waiter", async (context, _, ct) =>
                await context.WaitForSignalAsync<string>("go", ct)));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await executor.StartAsync("waiter", "inst", "in", CancellationToken.None);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);

        (await executor.TerminateAsync("inst", "operator request", CancellationToken.None)).ShouldBeTrue();

        var state = await executor.GetStateAsync("inst", CancellationToken.None);
        state!.Status.ShouldBe(WorkflowStatus.Terminated);
        state.FailureReason.ShouldBe("operator request");

        // The wake lets the pump release the entry terminal; after that nothing is ever due for it.
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await provider.ResumeDueAsync()).ShouldBe(0);

        (await executor.TerminateAsync("inst", "again", CancellationToken.None)).ShouldBeFalse();
        (await executor.TerminateAsync("never-started", "x", CancellationToken.None)).ShouldBeFalse();
        await Should.ThrowAsync<WorkflowNotRunningException>(async () =>
            await executor.SignalAsync("inst", "go", "s1", "late", CancellationToken.None));
    }

    [Fact]
    public async Task FenceAnOrphanWithATombstone_SoALateStartCannotRunUnderATerminalEntry()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("wf", (_, input, _) => ValueTask.FromResult(input)));
        var index = provider.GetRequiredService<IWorkflowInstanceIndex>();
        var store = provider.GetRequiredService<IEventStore>();

        // A starter created and claimed the entry, then died before journaling WorkflowStarted.
        var tenant = KeyedTenantPartition.FromContext(provider.GetRequiredService<ITenantContext>()).TenantId;
        var key = new WorkflowIndexKey(tenant, "orphan");
        (await index.CreateAndClaimAsync(key, "wf", "dead-starter", TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldNotBeNull();
        (await provider.ResumeDueAsync()).ShouldBe(0, "the starter's lease is still live");

        host.Clock.Advance(TimeSpan.FromMinutes(2));
        (await provider.ResumeDueAsync()).ShouldBe(1, "after one lease period the orphan is claimed");

        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        (await executor.GetStatusAsync("orphan", CancellationToken.None)).ShouldBe(WorkflowStatus.Terminated);

        // The tombstone is what fences the dead starter: its late WorkflowStarted append conflicts.
        var late = await store.AppendAsync(
            "orphan",
            "WorkflowInstance",
            [new WorkflowStarted { EventId = Guid.NewGuid().ToString("N"), AggregateId = "orphan", Version = 0, WorkflowName = "wf", InputJson = "\"x\"" }],
            -1,
            CancellationToken.None);
        late.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task RetryAFailingActivityAfterItsBackoff_AndFailTheWorkflowWhenAttemptsRunOut()
    {
        var host = new Host();
        var flaky = new FlakyActivity { FailuresBeforeSuccess = 2 };
        var policy = new ActivityRetryPolicy { MaxAttempts = 3, InitialInterval = TimeSpan.FromMinutes(1), BackoffCoefficient = 2 };
        await using var provider = host.Build(services =>
        {
            services.AddSingleton(flaky);
            services.AddWorkflow<string, string>("retry", async (context, input, ct) =>
                await context.CallActivityAsync<string>("flaky", input, ct));
            services.AddActivity<FlakyActivity, string, string>("flaky", policy);
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        await executor.StartAsync("retry", "inst", "in", CancellationToken.None);
        flaky.Attempts.ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);

        // Safety: not before the first backoff (1 minute) by the store's clock -- not even when something
        // wakes the instance early: the replay itself re-checks RetryAt against the store's now.
        host.Clock.Advance(TimeSpan.FromSeconds(59));
        (await provider.ResumeDueAsync()).ShouldBe(0);
        await provider.GetRequiredService<IWorkflowInstanceIndex>().WakeAsync(
            new WorkflowIndexKey(KeyedTenantPartition.FromContext(provider.GetRequiredService<ITenantContext>()).TenantId, "inst"),
            CancellationToken.None);
        (await provider.ResumeDueAsync()).ShouldBe(1, "the early wake runs an episode");
        flaky.Attempts.ShouldBe(1, "an early episode must not start the retry before its backoff");

        // Liveness: after it. The second backoff doubles to 2 minutes.
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        (await provider.ResumeDueAsync()).ShouldBe(1);
        flaky.Attempts.ShouldBe(2);
        host.Clock.Advance(TimeSpan.FromSeconds(119));
        (await provider.ResumeDueAsync()).ShouldBe(0);
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        (await provider.ResumeDueAsync()).ShouldBe(1);
        flaky.Attempts.ShouldBe(3);

        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
        (await host.CountAsync(provider, "inst", nameof(ActivityAttemptFailed))).ShouldBe(2);

        // The key never changed between attempts; the attempt number did.
        flaky.Contexts.Select(c => c.IdempotencyKey).Distinct().ShouldHaveSingleItem();
        flaky.Contexts.Select(c => c.Attempt).ShouldBe([1, 2, 3]);

        // Exhaustion: with the same policy and one more failure than it allows, the workflow fails.
        flaky.FailuresBeforeSuccess = 10;
        flaky.Contexts.Clear();
        await executor.StartAsync("retry", "exhausted", "in", CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(5));
            _ = await provider.ResumeDueAsync();
        }

        (await executor.GetStatusAsync("exhausted", CancellationToken.None)).ShouldBe(WorkflowStatus.Faulted);
        flaky.Contexts.Count.ShouldBe(3, "exactly MaxAttempts attempts run");
    }

    [Fact]
    public async Task QualifyTheIdempotencyKeyWithTheTenant()
    {
        var host = new Host();
        var flaky = new FlakyActivity();
        await using var provider = host.Build(services =>
        {
            // Tenancy resolved from the ambient scope, as a multi-tenant host resolves it.
            services.AddSingleton<ITenantContext>(TenantContextHolder.AmbientContext);
            services.AddSingleton(flaky);
            services.AddWorkflow<string, string>("keyed", async (context, input, ct) =>
                await context.CallActivityAsync<string>("flaky", input, ct));
            services.AddActivity<FlakyActivity, string, string>("flaky");
        });

        // The same instance id, started by two tenants.
        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            using var scope = TenantContextHolder.BeginScope(tenant);
            await using var services = provider.CreateAsyncScope();
            await services.ServiceProvider.GetRequiredService<IWorkflowExecutor>()
                .StartAsync("keyed", "order-1", "in", CancellationToken.None);
        }

        flaky.Contexts.Count.ShouldBe(2);
        flaky.Contexts.Select(c => c.TenantId).ShouldBe(["tenant-a", "tenant-b"]);
        flaky.Contexts[0].IdempotencyKey.ShouldNotBe(flaky.Contexts[1].IdempotencyKey);
        flaky.Contexts[0].IdempotencyKey.ShouldBe(SegmentedKey.Compose("tenant-a", "order-1", "0"));
    }

    [Fact]
    public async Task ContinueAsNew_ToADeterministicSuccessorThatThePumpRuns()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
            services.AddWorkflow<int, int>("counter", async (context, input, ct) =>
            {
                if (input < 2)
                {
                    await context.ContinueAsNewAsync(input + 1, useLatestDefinition: false, ct);
                }

                return input;
            }));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        await executor.StartAsync("counter", "loop", 0, CancellationToken.None);
        (await executor.GetStatusAsync("loop", CancellationToken.None)).ShouldBe(WorkflowStatus.ContinuedAsNew);
        (await executor.GetStatusAsync("loop~1", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);

        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await executor.GetStatusAsync("loop~1", CancellationToken.None)).ShouldBe(WorkflowStatus.ContinuedAsNew);
        (await provider.ResumeDueAsync()).ShouldBe(1);

        var last = await executor.GetStateAsync("loop~2", CancellationToken.None);
        last!.Status.ShouldBe(WorkflowStatus.Completed);
        last.ResultJson.ShouldBe("2");
        (await provider.ResumeDueAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task RunTheHostedPumpFromTheRealContainer()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
            services.AddWorkflow<string, string>("timer", async (context, input, ct) =>
            {
                await context.CreateTimerAsync(TimeSpan.FromMinutes(10), ct);
                return input;
            }));
        var pump = provider.GetServices<IHostedService>().OfType<WorkflowResumptionService>().ShouldHaveSingleItem();
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await executor.StartAsync("timer", "inst", "in", CancellationToken.None);

        await pump.StartAsync(CancellationToken.None);
        try
        {
            host.Clock.Advance(TimeSpan.FromMinutes(11));
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (await executor.GetStatusAsync("inst", CancellationToken.None) != WorkflowStatus.Completed
                && DateTime.UtcNow < deadline)
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(20);
            }
        }
        finally
        {
            await pump.StopAsync(CancellationToken.None);
        }

        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    [Fact]
    public async Task RefuseAStartWhoseInputIsNotTheRegisteredInputType()
    {
        var host = new Host();
        await using var provider = host.Build(services =>
            services.AddWorkflow<int, int>("typed", (_, input, _) => ValueTask.FromResult(input)));
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        await Should.ThrowAsync<ArgumentException>(async () =>
            await executor.StartAsync("typed", "wrong", "not an int", CancellationToken.None));
        (await executor.GetStatusAsync("wrong", CancellationToken.None)).ShouldBeNull();

        await executor.StartAsync("typed", "right", 7, CancellationToken.None);
        (await executor.GetStatusAsync("right", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    private sealed class Host
    {
        public FakeTimeProvider Clock { get; } = new(Start);

        public ServiceProvider Build(Action<IServiceCollection> register)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Clock);
            register(services);
            services.AddInMemoryEventStore();
            services.AddSingleton<IEventStore>(sp => sp.GetRequiredKeyedService<IEventStore>("inmemory"));
            services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
            services.AddWorkflows();
            services.RetryEngineErrorsImmediately();
            return services.BuildServiceProvider();
        }

        public async Task<int> CountAsync(IServiceProvider provider, string instanceId, string eventType)
        {
            var stored = await provider.GetRequiredService<IEventStore>()
                .LoadAsync(instanceId, "WorkflowInstance", CancellationToken.None);
            return stored.Count(se => se.EventType.Split(',')[0].EndsWith("." + eventType, StringComparison.Ordinal));
        }
    }

    private sealed class ThrowMode
    {
        public bool Engine { get; set; }
    }

    private sealed class FailingActivity : IActivity<string, string>
    {
        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("declined");
    }

    [Fact]
    public async Task TimeOutAHungAttempt_RetryIt_AndFailTheStepWhenAttemptsRunOut()
    {
        var host = new Host();
        var hung = new HangingActivity();
        var policy = new ActivityRetryPolicy { MaxAttempts = 2, InitialInterval = TimeSpan.FromSeconds(1), AttemptTimeout = TimeSpan.FromSeconds(10) };
        await using var provider = host.Build(services =>
        {
            services.AddSingleton(hung);
            services.AddWorkflow<string, string>("timed", async (context, input, ct) =>
                await context.CallActivityAsync<string>("hung", input, ct));
            services.AddActivity<HangingActivity, string, string>("hung", policy);
        });
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        // Liveness: an attempt that finishes inside its timeout completes the step.
        hung.Hang = false;
        await executor.StartAsync("timed", "quick", "in", CancellationToken.None);
        (await executor.GetStatusAsync("quick", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);

        // Safety: a hung attempt is cancelled at its timeout by the registered clock and counted as failed.
        hung.Hang = true;
        var start = executor.StartAsync("timed", "slow", "in", CancellationToken.None).AsTask();
        await hung.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        host.Clock.Advance(TimeSpan.FromSeconds(10));
        await start.WaitAsync(TimeSpan.FromSeconds(10));
        (await host.CountAsync(provider, "slow", nameof(ActivityAttemptFailed))).ShouldBe(1);
        (await executor.GetStatusAsync("slow", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);

        // The retry hangs too; its timeout ends the last attempt and fails the workflow.
        hung.Reset();
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var resume = provider.ResumeDueAsync();
        await hung.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        host.Clock.Advance(TimeSpan.FromSeconds(10));
        (await resume.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(1);
        (await executor.GetStatusAsync("slow", CancellationToken.None)).ShouldBe(WorkflowStatus.Faulted);
        hung.Calls.ShouldBe(3);
    }

    private sealed class HangingActivity : IActivity<string, string>
    {
        private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Hang { get; set; }

        public int Calls { get; private set; }

        public Task Entered => _entered.Task;

        public void Reset() => _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            Calls++;
            _entered.TrySetResult();
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return input;
        }
    }

    private sealed class FlakyActivity : IActivity<string, string>
    {
        public int FailuresBeforeSuccess { get; set; }

        public List<WorkflowActivityContext> Contexts { get; } = [];

        public int Attempts => Contexts.Count;

        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            Contexts.Add(context);
            return Contexts.Count(c => c.InstanceId == context.InstanceId) <= FailuresBeforeSuccess
                ? throw new InvalidOperationException("transient")
                : ValueTask.FromResult(input);
        }
    }
}
