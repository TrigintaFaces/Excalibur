// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Workflows.Tests;

/// <summary>
/// The journal must stay a history one sequential execution could have produced.
/// </summary>
/// <remarks>
/// Three ways it could stop being one: a body catches a journal fault and records a branch built on a
/// fact the journal never got; an activity whose result cannot be serialized repeats its effect on every
/// resume; and a resume preempts an attempt another executor is still running.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
[Trait("Pattern", "Regression")]
public sealed class WorkflowJournalIntegrityShould
{
    [Fact]
    public async Task RefuseEveryLaterOperationAfterAJournalFault()
    {
        var clock = new FakeTimeProvider();
        await using var provider = Build(clock, out var store, out var calls, catchFault: true);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        store.FaultNextCompletion = true;

        // The body catches the fault and tries to compensate; the context must refuse.
        await Should.ThrowAsync<Exception>(async () =>
            await executor.StartAsync("charge", "inst", "in", CancellationToken.None));

        calls.Refunds.ShouldBe(0, "a branch built on an unjournaled fault must not run");
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Running);

        // Liveness: the fault released the instance for retry; a resume finishes the original path.
        clock.Advance(TimeSpan.FromHours(1));
        (await provider.ResumeDueAsync()).ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
        calls.Refunds.ShouldBe(0);
    }

    [Fact]
    public async Task NotInvokeAnActivityWhoseResultCannotBeSerialized()
    {
        await using var provider = Build(new FakeTimeProvider(), out _, out var calls, catchFault: false,
            resolver: OnlyStringContext.Default);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();

        await Should.ThrowAsync<NotSupportedException>(async () =>
            await executor.StartAsync("unserializable", "inst", "in", CancellationToken.None));

        calls.Unserializable.ShouldBe(0, "the effect must not run when its result can never be journaled");
    }

    [Fact]
    public async Task RefuseToPreemptALiveLeaseAndAdmitAResumeAfterItLapses()
    {
        var clock = new FakeTimeProvider();
        await using var provider = Build(clock, out _, out var calls, catchFault: false);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        calls.LoseProcessInCharge = true;
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await executor.StartAsync("charge", "inst", "in", CancellationToken.None));
        calls.LoseProcessInCharge = false;

        // Another worker claims the instance and then goes silent: its lease is live, so no resume runs
        // the activity alongside it.
        var index = provider.GetRequiredService<IWorkflowInstanceIndex>();
        (await index.ClaimDueAsync("silent-worker", 1, TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldHaveSingleItem();
        (await provider.ResumeDueAsync()).ShouldBe(0, "a live lease is not preempted");
        calls.Charges.ShouldBe(0);

        // Once the lease expires by the store's clock, the instance is claimable and finishes.
        clock.Advance(TimeSpan.FromMinutes(6));
        (await provider.ResumeDueAsync()).ShouldBe(1);

        calls.Charges.ShouldBe(1);
        (await executor.GetStatusAsync("inst", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    [Fact]
    public async Task ResumeOnTheJournaledInputWhateverTheCallerPasses()
    {
        var clock = new FakeTimeProvider();
        await using var provider = Build(clock, out _, out var calls, catchFault: false);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        calls.LoseProcessInCharge = true;
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await executor.StartAsync("charge", "inst", "original", CancellationToken.None));
        calls.LoseProcessInCharge = false;
        clock.Advance(TimeSpan.FromHours(1));

        // Starting an existing instance again runs nothing; the resume runs the journaled input.
        await executor.StartAsync("charge", "inst", "different", CancellationToken.None);
        calls.Charges.ShouldBe(0);
        (await provider.ResumeDueAsync()).ShouldBe(1);

        calls.LastChargeInput.ShouldBe("original");
    }

    private static ServiceProvider Build(
        FakeTimeProvider clock,
        out FaultingStore store,
        out Calls calls,
        bool catchFault,
        System.Text.Json.Serialization.JsonSerializerContext? resolver = null)
    {
        var counters = new Calls();
        calls = counters;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddInMemoryEventStore();
        services.AddSingleton(sp => new FaultingStore(sp.GetRequiredKeyedService<IEventStore>("inmemory")));
        services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<FaultingStore>());
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        if (resolver is null)
        {
            services.AddWorkflows();
            services.RetryEngineErrorsImmediately();
        }
        else
        {
            services.AddWorkflows(resolver);
            services.RetryEngineErrorsImmediately();
        }

        services.AddSingleton(counters);
        services.AddWorkflow<string, object?>("charge", async (context, input, ct) =>
        {
            try
            {
                return await context.CallActivityAsync<string>("charge", input, ct);
            }
            catch (IOException) when (catchFault)
            {
                return await context.CallActivityAsync<string>("refund", input, ct);
            }
        });
        services.AddWorkflow<string, object?>("unserializable", async (context, input, ct) =>
            await context.CallActivityAsync<Opaque>("opaque", input, ct));
        services.AddActivity<ChargeActivity, string, string>("charge");
        services.AddActivity<RefundActivity, string, string>("refund");
        services.AddActivity<OpaqueActivity, string, Opaque>("opaque");
        var provider = services.BuildServiceProvider();
        store = provider.GetRequiredService<FaultingStore>();
        return provider;
    }

    private sealed class Calls
    {
        public int Charges { get; set; }

        public int Refunds { get; set; }

        public int Unserializable { get; set; }

        public bool LoseProcessInCharge { get; set; }

        public string? LastChargeInput { get; set; }
    }

    private sealed class ChargeActivity(Calls calls) : IActivity<string, string>
    {
        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            if (calls.LoseProcessInCharge)
            {
                throw new OperationCanceledException("simulated process loss");
            }

            calls.Charges++;
            calls.LastChargeInput = input;
            return ValueTask.FromResult(input);
        }
    }

    private sealed class RefundActivity(Calls calls) : IActivity<string, string>
    {
        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            calls.Refunds++;
            return ValueTask.FromResult(input);
        }
    }

    private sealed class OpaqueActivity(Calls calls) : IActivity<string, Opaque>
    {
        public ValueTask<Opaque> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            calls.Unserializable++;
            return ValueTask.FromResult(new Opaque { Value = 1 });
        }
    }

    private sealed class FaultingStore(IEventStore inner) : IEventStore, IEventStoreStreamReader
    {
        public bool FaultNextCompletion { get; set; }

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
            if (FaultNextCompletion && list.Any(e => e.EventType == MessageNameHelper.GetName(typeof(ActivityCompleted))))
            {
                FaultNextCompletion = false;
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

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class OnlyStringContext : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>A result type deliberately absent from the payload resolver.</summary>
public sealed class Opaque
{
    /// <summary>Gets or sets a value.</summary>
    public int Value { get; set; }
}
