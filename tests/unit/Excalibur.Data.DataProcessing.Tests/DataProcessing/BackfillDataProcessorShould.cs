// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.DataProcessing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.DataProcessing;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Backfill")]
public sealed class BackfillDataProcessorShould
{
    private static readonly BackfillWindow Window = new(Guid.Parse("a625e7cc-00cb-42ba-91d4-00102b5bd557"),
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task PassPersistedWindowAndResumeCursorAndAccountForCoveredRows()
    {
        var state = new State { Exists = _ => true };
        await using var provider = Services(state).BuildServiceProvider();
        await using var processor = new Processor(provider);
        var checkpoints = new List<(long Count, string? Cursor)>();
        var count = await processor.RunBackfillAsync(Window, 8, "resume",
            (n, c, _) => { checkpoints.Add((n, c)); return Task.CompletedTask; }, CancellationToken.None);
        count.ShouldBe(11);
        processor.Fetches[0].ShouldBe((Window, "resume"));
        processor.Fetches.ShouldAllBe(x => x.Window == Window);
        checkpoints.ShouldContain((10L, "page"));
        checkpoints.ShouldContain((10L, "empty"));
        checkpoints.Last().Count.ShouldBe(11);
        state.Probed.ShouldBe([1, 2, 3]);
        state.Written.ShouldBeEmpty();
        processor.LegacyFetches.ShouldBe(0);
    }

    [Fact]
    public async Task UseBatchCoverageAndAtomicWriteOutcomesWithoutPerRecordProbes()
    {
        var state = new State
        {
            Batch = records => records.Select(x => x == 2).ToArray(),
            Insert = _ => BackfillInsertResult.AlreadyCovered,
        };
        await using var provider = Services(state, batch: true).BuildServiceProvider();
        await using var processor = new Processor(provider);
        (await processor.RunBackfillAsync(Window, 0, null, Checkpoint, CancellationToken.None)).ShouldBe(3);
        state.BatchProbed.ShouldBe([1, 2, 3]);
        state.Probed.ShouldBeEmpty();
        state.Written.ShouldBe([1, 3]);
        state.WriteScopes.Distinct().Count().ShouldBe(2);
        state.WriteScopes.Intersect(state.ProbeScopes).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefuseMalformedBatchBeforeWritesOrCheckpoints(bool nullResults)
    {
        var state = new State { Batch = _ => nullResults ? null! : Array.Empty<bool>() };
        await using var provider = Services(state, batch: true).BuildServiceProvider();
        await using var processor = new Processor(provider);
        var checkpoints = 0;
        await Should.ThrowAsync<InvalidOperationException>(() => processor.RunBackfillAsync(Window, 0, null,
            (_, _, _) => { checkpoints++; return Task.CompletedTask; }, CancellationToken.None));
        state.Written.ShouldBeEmpty();
        checkpoints.ShouldBe(0);
    }

    [Theory]
    [InlineData("exists")]
    [InlineData("batch")]
    [InlineData("insert")]
    [InlineData("outcome")]
    public async Task PropagateFailuresWithoutAccountingForFailedRecords(string failure)
    {
        var state = new State
        {
            Exists = _ => failure == "exists" ? throw new InvalidOperationException("exists failed") : false,
            Batch = _ => throw new InvalidOperationException("batch failed"),
            Insert = _ => failure == "outcome" ? (BackfillInsertResult)99 : throw new InvalidOperationException("insert failed"),
        };
        await using var provider = Services(state, batch: failure == "batch").BuildServiceProvider();
        await using var processor = new Processor(provider);
        var checkpoints = 0;
        await Should.ThrowAsync<InvalidOperationException>(() => processor.RunBackfillAsync(Window, 0, null,
            (_, _, _) => { checkpoints++; return Task.CompletedTask; }, CancellationToken.None));
        checkpoints.ShouldBe(0);
    }

    [Fact]
    public async Task RefuseMissingHandlerBeforeFetching()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var processor = new Processor(provider);
        await Should.ThrowAsync<InvalidOperationException>(() => processor.RunBackfillAsync(Window, 0, null, Checkpoint, CancellationToken.None));
        processor.Fetches.ShouldBeEmpty();
    }

    [Fact]
    public async Task RefuseMissingWindowFetcherWithoutChangingLegacyExecution()
    {
        var state = new State();
        var services = Services(state);
        services.AddSingleton<IRecordHandler<int>>(new LegacyHandler(state));
        await using var provider = services.BuildServiceProvider();
        await using var processor = new LegacyProcessor(provider);
        Should.Throw<InvalidOperationException>(() => processor.RunBackfillAsync(Window, 0, null, Checkpoint, CancellationToken.None));
        (await processor.RunAsync(0, null, Checkpoint, CancellationToken.None)).ShouldBe(1);
        state.LegacyWritten.ShouldBe([42]);
        state.Probed.ShouldBeEmpty();
    }

    [Fact]
    public async Task KeepOrdinaryProcessingIndependentOfBackfillCapabilities()
    {
        var state = new State { Exists = _ => throw new InvalidOperationException("must not probe") };
        var services = Services(state, batch: true);
        services.AddSingleton<IRecordHandler<int>>(new LegacyHandler(state));
        await using var provider = services.BuildServiceProvider();
        await using var processor = new Processor(provider);
        (await processor.RunAsync(0, null, Checkpoint, CancellationToken.None)).ShouldBe(1);
        state.LegacyWritten.ShouldBe([42]);
        state.BatchProbed.ShouldBeEmpty();
        state.Written.ShouldBeEmpty();
        processor.Fetches.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReplayPageSafelyAfterWriteSucceedsButCheckpointFails()
    {
        var destination = new HashSet<int>();
        var state = new State
        {
            Exists = destination.Contains,
            Insert = record => destination.Add(record) ? BackfillInsertResult.Applied : BackfillInsertResult.AlreadyCovered,
        };
        await using var provider = Services(state).BuildServiceProvider();
        await using (var first = new Processor(provider))
        {
            await Should.ThrowAsync<IOException>(() => first.RunBackfillAsync(Window, 0, null,
                (_, _, _) => throw new IOException("checkpoint lost"), CancellationToken.None));
        }
        destination.ShouldBe([1]);
        await using var retry = new Processor(provider);
        (await retry.RunBackfillAsync(Window, 0, null, Checkpoint, CancellationToken.None)).ShouldBe(3);
        destination.Order().ShouldBe([1, 2, 3]);
        state.Written.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task HonorCancellationAfterCoverageBeforeWritingOrCheckpointing()
    {
        using var cancellation = new CancellationTokenSource();
        var state = new State { Exists = _ => { cancellation.Cancel(); return false; } };
        await using var provider = Services(state).BuildServiceProvider();
        await using var processor = new Processor(provider);
        var checkpoints = 0;
        await Should.ThrowAsync<OperationCanceledException>(() => processor.RunBackfillAsync(Window, 0, null,
            (_, _, _) => { checkpoints++; return Task.CompletedTask; }, cancellation.Token));
        checkpoints.ShouldBe(0);
        state.Written.ShouldBeEmpty();
    }

    private static Task Checkpoint(long count, string? cursor, CancellationToken cancellationToken) => Task.CompletedTask;
    private static ServiceCollection Services(State state, bool batch = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(state);
        if (batch) { services.AddBackfillRecordHandler<BatchHandler, int>(); }
        else { services.AddBackfillRecordHandler<Handler, int>(); }
        return services;
    }

    private sealed class State
    {
        public Func<int, bool> Exists { get; init; } = _ => false;
        public Func<int, BackfillInsertResult> Insert { get; init; } = _ => BackfillInsertResult.Applied;
        public Func<IReadOnlyList<int>, IReadOnlyList<bool>> Batch { get; init; } = records => records.Select(_ => false).ToArray();
        public List<int> Probed { get; } = [];
        public List<int> BatchProbed { get; } = [];
        public List<int> Written { get; } = [];
        public List<int> LegacyWritten { get; } = [];
        public List<Guid> WriteScopes { get; } = [];
        public List<Guid> ProbeScopes { get; } = [];
    }
    private class Handler(State state) : IBackfillRecordHandler<int>
    {
        protected State HandlerState { get; } = state;
        protected Guid ScopeId { get; } = Guid.NewGuid();
        public Task<bool> ExistsAsync(int record, CancellationToken cancellationToken)
        {
            HandlerState.Probed.Add(record);
            return Task.FromResult(HandlerState.Exists(record));
        }
        public Task<BackfillInsertResult> InsertIfMissingAsync(int record, CancellationToken cancellationToken)
        {
            HandlerState.Written.Add(record);
            HandlerState.WriteScopes.Add(ScopeId);
            return Task.FromResult(HandlerState.Insert(record));
        }
    }
    private sealed class BatchHandler(State state) : Handler(state), IBatchBackfillRecordHandler<int>
    {
        public Task<IReadOnlyList<bool>> ExistsBatchAsync(IReadOnlyList<int> records, CancellationToken cancellationToken)
        {
            HandlerState.BatchProbed.AddRange(records);
            HandlerState.ProbeScopes.Add(ScopeId);
            return Task.FromResult(HandlerState.Batch(records));
        }
    }
    private sealed class LegacyHandler(State state) : IRecordHandler<int>
    {
        public Task ProcessAsync(int record, CancellationToken cancellationToken)
        { state.LegacyWritten.Add(record); return Task.CompletedTask; }
    }
    private class LegacyProcessor(IServiceProvider services) : DataProcessor<int>(A.Fake<IHostApplicationLifetime>(),
        Options.Create(new DataProcessingOptions { ProducerBatchSize = 2, ConsumerBatchSize = 10 }), services, NullLogger.Instance)
    {
        public int LegacyFetches { get; private set; }
        public override Task<CursorFetchResult<int>> FetchBatchAsync(string? cursor, int batchSize, CancellationToken cancellationToken)
        { LegacyFetches++; return Task.FromResult(new CursorFetchResult<int>([42], null)); }
    }
    private sealed class Processor(IServiceProvider services) : LegacyProcessor(services), IBackfillRecordFetcher<int>
    {
        public List<(BackfillWindow Window, string? Cursor)> Fetches { get; } = [];
        public Task<CursorFetchResult<int>> FetchBatchAsync(BackfillWindow window, string? cursor, int batchSize, CancellationToken cancellationToken)
        {
            Fetches.Add((window, cursor));
            return Task.FromResult(cursor switch
            {
                "page" => new CursorFetchResult<int>([], "empty"),
                "empty" => new CursorFetchResult<int>([3], null),
                _ => new CursorFetchResult<int>([1, 2], "page"),
            });
        }
    }
}
