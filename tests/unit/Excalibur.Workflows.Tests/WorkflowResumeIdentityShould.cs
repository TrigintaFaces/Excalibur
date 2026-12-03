// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// A resume must be the SAME workflow the instance started as.
/// </summary>
/// <remarks>
/// Replayed steps return results recorded from the original input. Running the remaining steps on a
/// different input, or under a different workflow name, produces a history no single execution could
/// have produced. The same-input arm is the liveness half: an honest retry must still complete.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
[Trait("Pattern", "Regression")]
public sealed class WorkflowResumeIdentityShould
{
    [Fact]
    public async Task RefuseADifferentWorkflowNameOnACompletedInstance()
    {
        await using var provider = BuildProvider(out _);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await executor.StartAsync("order", "done", "input-a", CancellationToken.None);

        var error = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await executor.StartAsync("refund", "done", "input-a", CancellationToken.None));

        error.Message.ShouldContain("order");
    }

    [Fact]
    public async Task RefuseAResumeUnderADifferentWorkflowName()
    {
        await using var provider = BuildProvider(out var gate);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await InterruptAsync(executor, gate, "order", "inst", "input-a");

        var error = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await executor.StartAsync("refund", "inst", "input-a", CancellationToken.None));

        error.Message.ShouldContain("order");
    }

    [Fact]
    public async Task CompleteAResumeWithTheSameInput()
    {
        await using var provider = BuildProvider(out var gate);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await InterruptAsync(executor, gate, "order", "inst", "input-a");

        await provider.ResumeOneAndRethrowAsync();

        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    private static async Task InterruptAsync(
        IWorkflowExecutor executor, InterruptGate gate, string name, string instanceId, string input)
    {
        gate.Interrupt = true;
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await executor.StartAsync(name, instanceId, input, CancellationToken.None));
        gate.Interrupt = false;
    }

    private static ServiceProvider BuildProvider(out InterruptGate gate)
    {
        var interrupt = new InterruptGate();
        gate = interrupt;
        var services = new ServiceCollection();
        services.AddInMemoryEventStore();
        services.AddSingleton<IEventStore>(sp => sp.GetRequiredKeyedService<IEventStore>("inmemory"));
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.RetryEngineErrorsImmediately();
        foreach (var name in new[] { "order", "refund" })
        {
            services.AddWorkflow<string, object?>(name, async (context, input, ct) =>
            {
                var first = await context.CallActivityAsync<string>("echo", input, ct);

                // Stops the first execution after one journaled step, the way a process loss would.
                if (interrupt.Interrupt)
                {
                    throw new OperationCanceledException("simulated process loss");
                }

                return first;
            });
        }

        services.AddActivity<EchoActivity, string, string>("echo");
        return services.BuildServiceProvider();
    }

    private sealed class InterruptGate
    {
        public bool Interrupt { get; set; }
    }

    private sealed class EchoActivity : IActivity<string, string>
    {
        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(input);
    }
}
