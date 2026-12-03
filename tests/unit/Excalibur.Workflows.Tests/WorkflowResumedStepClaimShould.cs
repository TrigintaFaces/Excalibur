// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// Resuming a step that was scheduled but never completed must be claimed in the journal first.
/// </summary>
/// <remarks>
/// A fresh step is protected because both racers must win the schedule append. A step already
/// scheduled had no such append, so two executors holding the same journal prefix both invoked the
/// activity. The single-executor arm is the liveness half: one resume must still run it and finish.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
[Trait("Pattern", "Regression")]
public sealed class WorkflowResumedStepClaimShould
{
    private static readonly FakeTimeProvider Clock = new();

    [Fact]
    public async Task InvokeTheActivityOnceWhenTwoExecutorsResumeFromTheSamePrefix()
    {
        await using var provider = BuildProvider(out var activity, out var store);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await LeaveStepScheduledAsync(executor, activity);

        // Two episodes holding the SAME claim: the lease no longer separates them, which is the state a
        // stale holder is in after its lease expired. Safety must come from the journal alone. Hold both
        // at the head read until both have arrived, so they share one prefix.
        var claims = await provider.GetRequiredService<IWorkflowInstanceIndex>()
            .ClaimDueAsync("worker", 1, TimeSpan.FromMinutes(1), CancellationToken.None);
        var claim = claims.ShouldHaveSingleItem();
        store.HoldHeadReadsUntil(2);
        var first = Task.Run(async () => await RunEpisodeAsync(provider, claim));
        var second = Task.Run(async () => await RunEpisodeAsync(provider, claim));
        var outcomes = await Task.WhenAll(Observe(first), Observe(second));

        activity.Completed.ShouldBe(1, "exactly one executor may run a resumed step");
        outcomes.Count(o => o is null).ShouldBe(1, "one resume completes");
        outcomes.Single(o => o is not null).ShouldBeOfType<WorkflowConcurrencyException>();
    }

    [Fact]
    public async Task RunAndCompleteAResumedStepForASingleExecutor()
    {
        await using var provider = BuildProvider(out var activity, out _);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await LeaveStepScheduledAsync(executor, activity);

        await provider.ResumeOneAndRethrowAsync();

        activity.Completed.ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    private static async Task RunEpisodeAsync(ServiceProvider provider, WorkflowIndexClaim claim)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowExecutor>()
            .RunEpisodeAsync(claim, start: null, rethrowEngineErrors: true, CancellationToken.None);
    }

    private static async Task<Exception?> Observe(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>First run: the step is scheduled, then the process is lost mid-activity.</summary>
    private static async Task LeaveStepScheduledAsync(IWorkflowExecutor executor, CountingActivity activity)
    {
        activity.LoseProcess = true;
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await executor.StartAsync("order", "inst", "in", CancellationToken.None));
        activity.LoseProcess = false;
        activity.Completed.ShouldBe(0);

        // The engine condition released the instance for retry; it is due again.
        Clock.Advance(TimeSpan.FromHours(1));
    }

    private static ServiceProvider BuildProvider(out CountingActivity activity, out HoldingStore store)
    {
        var counting = new CountingActivity();
        activity = counting;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddInMemoryEventStore();
        services.AddSingleton(sp => new HoldingStore(sp.GetRequiredKeyedService<IEventStore>("inmemory")));
        services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<HoldingStore>());
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.RetryEngineErrorsImmediately();
        services.AddWorkflow<string, object?>("order", async (context, input, ct) =>
            await context.CallActivityAsync<string>("charge", input, ct));
        services.AddSingleton(counting);
        services.AddActivity<CountingActivity, string, string>("charge");
        var provider = services.BuildServiceProvider();
        store = provider.GetRequiredService<HoldingStore>();
        return provider;
    }

    private sealed class CountingActivity : IActivity<string, string>
    {
        private int _completed;

        public bool LoseProcess { get; set; }

        public int Completed => Volatile.Read(ref _completed);

        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            if (LoseProcess)
            {
                throw new OperationCanceledException("simulated process loss mid-activity");
            }

            Interlocked.Increment(ref _completed);
            return ValueTask.FromResult(input);
        }
    }

    /// <summary>Delegates to the in-memory store; can hold head reads until N callers have arrived.</summary>
    private sealed class HoldingStore(IEventStore inner) : IEventStore, IEventStoreStreamReader
    {
        private TaskCompletionSource? _release;
        private int _waitFor;
        private int _arrived;

        public void HoldHeadReadsUntil(int callers)
        {
            _waitFor = callers;
            _arrived = 0;
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IEventStoreStreamReader) ? this : null;

        public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, CancellationToken ct) =>
            inner.LoadAsync(id, type, ct);

        public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, long version, CancellationToken ct) =>
            inner.LoadAsync(id, type, version, ct);

        public ValueTask<AppendResult> AppendAsync(string id, string type, IEnumerable<EventData> events,
            long version, CancellationToken ct) => inner.AppendAsync(id, type, events, version, ct);

        public async ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken ct)
        {
            var head = await Reader.GetHeadAsync(tenant, id, type, ct);
            if (_release is { } release)
            {
                if (Interlocked.Increment(ref _arrived) >= _waitFor)
                {
                    release.TrySetResult();
                }

                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            return head;
        }

        public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string id,
            string type, long afterVersion, int maxCount, CancellationToken ct) =>
            Reader.LoadPageAsync(tenant, id, type, afterVersion, maxCount, ct);

        private IEventStoreStreamReader Reader =>
            (IEventStoreStreamReader)inner.GetService(typeof(IEventStoreStreamReader))!;
    }
}
