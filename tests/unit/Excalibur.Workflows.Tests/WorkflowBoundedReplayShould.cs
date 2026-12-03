// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace Excalibur.Workflows.Tests;

[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
[Trait("Pattern", "Regression")]
public sealed class WorkflowBoundedReplayShould
{
    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    public async Task RejectOversizedJournalWithoutFetchingItsWholeHistory(int eventCount)
    {
        await using var provider = BuildProvider(2);
        var store = provider.GetRequiredService<CountingStore>();
        var events = Enumerable.Range(0, eventCount).Select(i => (IDomainEvent)new WorkflowStarted
        {
            EventId = Guid.NewGuid().ToString(), AggregateId = "oversized", Version = i,
            WorkflowName = "bounded", OccurredAt = DateTimeOffset.UtcNow,
        }).ToArray();
        (await store.AppendAsync("oversized", WorkflowConstants.JournalAggregateType, events, -1,
            CancellationToken.None)).Success.ShouldBeTrue();

        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        (await executor.GetStatusAsync("oversized", CancellationToken.None)).ShouldBe(WorkflowStatus.Unreplayable);
        store.RowsFetched.ShouldBeLessThanOrEqualTo(1,
            "the authoritative head must reject an oversized journal before fetching its history; only the "
            + "last entry is read, to report how the instance ended");

        store.RowsFetched = 0;
        var state = await executor.GetStateAsync("oversized", CancellationToken.None);
        state.ShouldNotBeNull();
        state.FailureReason.ShouldNotBeNull();
        state.FailureReason.ShouldContain("MaxReplayEvents");
        store.RowsFetched.ShouldBeLessThanOrEqualTo(1);
    }

    [Theory]
    [InlineData(2, int.MaxValue)]
    [InlineData(2, 1)]
    [InlineData(int.MaxValue, 1)]
    public async Task ReplayExactlyTheLimitWithoutExecutingCompletedWorkflowAgain(int limit, int pageSize)
    {
        await using var provider = BuildProvider(limit);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await executor.StartAsync("bounded", "exact", "input", CancellationToken.None);
        var counter = provider.GetRequiredService<ExecutionCounter>();
        counter.Count.ShouldBe(1);
        var store = provider.GetRequiredService<CountingStore>();
        store.RowsFetched = 0;
        store.PageSize = pageSize;

        await executor.StartAsync("bounded", "exact", "input", CancellationToken.None);

        counter.Count.ShouldBe(1);
        store.RowsFetched.ShouldBe(2);
        (await executor.GetStatusAsync("exact", CancellationToken.None)).ShouldBe(WorkflowStatus.Completed);
    }

    [Fact]
    public async Task RefuseUnsupportedOuterStoreWithoutUnboundedFallback()
    {
        await using var provider = BuildProvider(2);
        var store = provider.GetRequiredService<CountingStore>();
        store.ExposeReader = false;
        await Should.ThrowAsync<NotSupportedException>(async () =>
            await provider.GetRequiredService<IWorkflowExecutor>().StartAsync("bounded", "unsupported", "input", CancellationToken.None));
        store.UnboundedLoads.ShouldBe(0);
        provider.GetRequiredService<ExecutionCounter>().Count.ShouldBe(0);
    }

    [Fact]
    public async Task RefusePrematureEmptyPageBeforeExecutingWorkflow()
    {
        await using var provider = BuildProvider(2);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        await executor.StartAsync("bounded", "empty-page", "input", CancellationToken.None);
        provider.GetRequiredService<CountingStore>().PageSize = 0;
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await executor.StartAsync("bounded", "empty-page", "input", CancellationToken.None));
        provider.GetRequiredService<ExecutionCounter>().Count.ShouldBe(1);
    }

    private static ServiceProvider BuildProvider(int limit)
    {
        var services = new ServiceCollection();
        services.AddInMemoryEventStore();
        services.AddSingleton(sp => new CountingStore(sp.GetRequiredKeyedService<IEventStore>("inmemory")));
        services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<CountingStore>());
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        var counter = new ExecutionCounter();
        services.AddSingleton(counter);
        services.AddWorkflows();
        services.RetryEngineErrorsImmediately();
        services.Configure<WorkflowOptions>(options => options.MaxReplayEvents = limit);
        services.AddWorkflow<string, object?>("bounded", (_, input, _) =>
        {
            counter.Count++;
            return ValueTask.FromResult<object?>(input);
        });
        return services.BuildServiceProvider();
    }

    private sealed class ExecutionCounter
    {
        public int Count { get; set; }
    }

    private sealed class CountingStore(IEventStore inner) : IEventStore, IEventStoreStreamReader
    {
        public int RowsFetched { get; set; }
        public int UnboundedLoads { get; private set; }
        public int PageSize { get; set; } = int.MaxValue;
        public bool ExposeReader { get; set; } = true;
        public object? GetService(Type serviceType) => ExposeReader && serviceType == typeof(IEventStoreStreamReader) ? this : null;
        public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, CancellationToken ct)
        {
            UnboundedLoads++;
            var rows = await inner.LoadAsync(id, type, ct);
            RowsFetched += rows.Count;
            return rows;
        }
        public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, long version, CancellationToken ct)
        {
            UnboundedLoads++;
            var rows = await inner.LoadAsync(id, type, version, ct);
            RowsFetched += rows.Count;
            return rows;
        }
        public ValueTask<AppendResult> AppendAsync(string id, string type, IEnumerable<EventData> events,
            long version, CancellationToken ct) => inner.AppendAsync(id, type, events, version, ct);
        public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken ct)
            => Reader.GetHeadAsync(tenant, id, type, ct);
        public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string id,
            string type, long afterVersion, int maxCount, CancellationToken ct)
        {
            if (PageSize == 0) { return []; }
            var rows = await Reader.LoadPageAsync(tenant, id, type, afterVersion, Math.Min(maxCount, PageSize), ct);
            RowsFetched += rows.Count;
            return rows;
        }
        private IEventStoreStreamReader Reader => (IEventStoreStreamReader)inner.GetService(typeof(IEventStoreStreamReader))!;
    }
}
