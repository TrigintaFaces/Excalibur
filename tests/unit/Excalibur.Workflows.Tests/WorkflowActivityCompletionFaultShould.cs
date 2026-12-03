// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// A journal fault AFTER an activity returned must not be recorded as that activity failing.
/// </summary>
/// <remarks>
/// The activity's effect happened. Journaling <c>ActivityFailed</c> for it makes every later replay
/// throw at that step, permanently, for work that succeeded. The fault must propagate unjournaled so
/// the step stays scheduled and a retry completes it (at-least-once; activities are idempotent).
/// The failing-activity arm lives in <see cref="WorkflowActivityFailureRedactionShould"/>.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
[Trait("Pattern", "Regression")]
public sealed class WorkflowActivityCompletionFaultShould
{
    [Fact]
    public async Task NotJournalAFailureWhenTheCompletionAppendFaults()
    {
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddInMemoryEventStore();
        services.AddSingleton(sp => new FaultOnceStore(sp.GetRequiredKeyedService<IEventStore>("inmemory")));
        services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<FaultOnceStore>());
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.RetryEngineErrorsImmediately();
        services.AddWorkflow<string, object?>("charge", async (context, input, ct) =>
            await context.CallActivityAsync<string>("ok", input, ct));
        services.AddActivity<SucceedingActivity, string, string>("ok");
        await using var provider = services.BuildServiceProvider();
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        // The store fault surfaces as itself, not as an activity failure.
        await Should.ThrowAsync<IOException>(async () =>
            await executor.StartAsync("charge", "inst", "in", CancellationToken.None));

        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Running,
            "the activity succeeded; a journal fault must not mark the instance faulted");

        // Liveness: the engine condition released the instance for retry, and the retry finishes the step
        // instead of replaying a recorded failure forever.
        clock.Advance(TimeSpan.FromHours(1));
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    private sealed class SucceedingActivity : IActivity<string, string>
    {
        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(input);
    }

    /// <summary>Throws once, without committing, on the first append carrying an activity completion.</summary>
    private sealed class FaultOnceStore(IEventStore inner) : IEventStore, IEventStoreStreamReader
    {
        private bool _faulted;

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IEventStoreStreamReader) ? this : null;

        public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, CancellationToken ct) =>
            inner.LoadAsync(id, type, ct);

        public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, long version, CancellationToken ct) =>
            inner.LoadAsync(id, type, version, ct);

        public ValueTask<AppendResult> AppendAsync(string id, string type, IEnumerable<EventData> events,
            long version, CancellationToken ct)
        {
            var list = events.ToList();
            if (!_faulted && list.Any(e => e.EventType == MessageNameHelper.GetName(typeof(ActivityCompleted))))
            {
                _faulted = true;
                throw new IOException("transient store fault before commit");
            }

            return inner.AppendAsync(id, type, list, version, ct);
        }

        public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken ct) =>
            Reader.GetHeadAsync(tenant, id, type, ct);

        public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string id,
            string type, long afterVersion, int maxCount, CancellationToken ct) =>
            Reader.LoadPageAsync(tenant, id, type, afterVersion, maxCount, ct);

        private IEventStoreStreamReader Reader =>
            (IEventStoreStreamReader)inner.GetService(typeof(IEventStoreStreamReader))!;
    }
}
