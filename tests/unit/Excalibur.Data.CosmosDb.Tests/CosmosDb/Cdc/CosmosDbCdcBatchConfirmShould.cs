// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.CosmosDb.Cdc;

/// <summary>
/// The stream-processor contract on the batch path: a batch saves nothing, the position it reached is reported in
/// memory, the caller's confirm is what persists it, and the next batch starts from the stored position.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "CDC")]
public sealed class CosmosDbCdcBatchConfirmShould
{
    /// <summary>
    /// SAFETY. RED input: the batch saving its own position, after which a host that dies before committing its
    /// own work resumes past changes it never committed, with nothing reported.
    /// </summary>
    [Fact]
    public async Task SaveNothingUntilTheCallerConfirms()
    {
        using var fixture = new Fixture();
        fixture.Enqueue("delivered", "{\"id\":\"one\",\"_ts\":1700000000}");
        await using var processor = fixture.Create();

        (await processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, CancellationToken.None)).ShouldBe(1);

        fixture.Saved.ShouldBeEmpty();
    }

    /// <summary>
    /// LIVENESS. The documented sequence advances: the position reported after the batch is the one the batch
    /// reached, and confirming it persists exactly that. RED input: reporting the stored position, which makes the
    /// confirm a no-op and the host re-read the same window forever.
    /// </summary>
    [Fact]
    public async Task ReportThePositionTheBatchReachedAndPersistItOnConfirm()
    {
        using var fixture = new Fixture();
        fixture.Enqueue("delivered", "{\"id\":\"one\",\"_ts\":1700000000}");
        await using var processor = fixture.Create();
        _ = await processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, CancellationToken.None);

        var reached = await processor.GetCurrentPositionAsync(CancellationToken.None);
        reached.ContinuationToken.ShouldBe("delivered");
        await processor.ConfirmPositionAsync(reached, CancellationToken.None);

        fixture.Saved.ShouldHaveSingleItem().ContinuationToken.ShouldBe("delivered");
    }

    /// <summary>
    /// SAFETY. A host whose own commit failed and that therefore did not confirm gets the same changes again on
    /// its next call, in the same process. RED input: reading the next batch from the in-memory position, where a
    /// later confirm would silently cover the batch that was never committed.
    /// </summary>
    [Fact]
    public async Task ReadTheNextBatchFromTheStoredPositionWhenTheCallerDidNotConfirm()
    {
        using var fixture = new Fixture();
        fixture.Enqueue("first", "{\"id\":\"one\",\"_ts\":1700000000}");
        fixture.Enqueue("first-again", "{\"id\":\"one\",\"_ts\":1700000000}");
        await using var processor = fixture.Create();

        _ = await processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, CancellationToken.None);
        _ = await processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, CancellationToken.None);

        // Both reads start from the configured start: nothing was stored between them.
        fixture.StartedFrom.Count.ShouldBe(2);
        fixture.StartedFrom[1].ShouldBe(fixture.StartedFrom[0]);
    }

    /// <summary>LIVENESS of the same rule: after a confirm, the next batch starts from the confirmed position.</summary>
    [Fact]
    public async Task ReadTheNextBatchFromTheConfirmedPosition()
    {
        using var fixture = new Fixture();
        fixture.Enqueue("first", "{\"id\":\"one\",\"_ts\":1700000000}");
        fixture.Enqueue("second", "{\"id\":\"two\",\"_ts\":1700000001}");
        await using var processor = fixture.Create();

        _ = await processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, CancellationToken.None);
        await processor.ConfirmPositionAsync(await processor.GetCurrentPositionAsync(CancellationToken.None), CancellationToken.None);
        _ = await processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, CancellationToken.None);

        fixture.StartedFrom.Count.ShouldBe(2);
        fixture.StartedFrom[1].ShouldNotBe(fixture.StartedFrom[0]);
        (await processor.GetCurrentPositionAsync(CancellationToken.None)).ContinuationToken.ShouldBe("second");
    }

    /// <summary>
    /// The continuous path is unchanged: it has no caller to confirm for it, so it saves after each batch.
    /// RED input: the continuous path given the batch path's "save nothing".
    /// </summary>
    [Fact]
    public async Task KeepSavingOnTheContinuousPath()
    {
        using var fixture = new Fixture();
        fixture.Enqueue("delivered", "{\"id\":\"one\",\"_ts\":1700000000}");
        await using var processor = fixture.Create();
        using var stop = new CancellationTokenSource();

        var running = processor.StartAsync(static (_, _) => Task.CompletedTask, stop.Token);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (fixture.Saved.Count == 0 && DateTime.UtcNow < deadline) { await Task.Delay(20); }
        await stop.CancelAsync();
        await running;

        fixture.Saved.ShouldNotBeEmpty();
        fixture.Saved[0].ContinuationToken.ShouldBe("delivered");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly CosmosClient _client = A.Fake<CosmosClient>();
        private readonly ICosmosDbCdcStateStore _state = A.Fake<ICosmosDbCdcStateStore>();
        private readonly Queue<FeedResponse<JsonDocument>[]> _batches = new();
        private readonly List<JsonDocument> _documents = [];

        internal Fixture()
        {
            var database = A.Fake<Database>();
            var container = A.Fake<Container>();
            A.CallTo(() => _client.GetDatabase("db")).Returns(database);
            A.CallTo(() => database.GetContainer("source")).Returns(container);
            A.CallTo(() => container.GetChangeFeedIterator<JsonDocument>(A<ChangeFeedStartFrom>._, A<ChangeFeedMode>._, A<ChangeFeedRequestOptions>._))
                .ReturnsLazily(call =>
                {
                    // The KIND of start the processor asked for is its read cursor as far as this fixture can see it:
                    // the SDK's start-from types differ between "from the beginning" and "from a continuation".
                    StartedFrom.Add(call.Arguments[0]!.GetType().Name);
                    return new Iterator(_batches.Count > 0 ? _batches.Dequeue() : [Page(HttpStatusCode.NotModified, "idle")]);
                });
            // A real store: what was saved is what is read back.
            A.CallTo(() => _state.GetPositionAsync("poll", A<CancellationToken>._))
                .ReturnsLazily(() => Task.FromResult(Saved.Count == 0 ? null : Saved[^1]));
            A.CallTo(() => _state.SavePositionAsync("poll", A<CosmosDbCdcPosition>._, A<CancellationToken>._))
                .Invokes(call => Saved.Add((CosmosDbCdcPosition)call.Arguments[1]!));
        }

        internal List<CosmosDbCdcPosition> Saved { get; } = [];

        internal List<string> StartedFrom { get; } = [];

        internal void Enqueue(string token, string json)
        {
            var document = JsonDocument.Parse(json);
            _documents.Add(document);
            _batches.Enqueue([Page(HttpStatusCode.OK, token, document), Page(HttpStatusCode.NotModified, token + "-caught-up")]);
        }

        internal CosmosDbCdcProcessor Create() => new(_client, _state,
            Microsoft.Extensions.Options.Options.Create(new CosmosDbCdcOptions
            {
                ConnectionString = "AccountEndpoint=https://unused.documents.azure.com:443/;AccountKey=dGVzdA==;",
                ProcessorName = "poll", DatabaseId = "db", ContainerId = "source",
            }), NullLogger<CosmosDbCdcProcessor>.Instance);

        public void Dispose()
        {
            foreach (var document in _documents) { document.Dispose(); }
            _state.Dispose();
            _client.Dispose();
        }

        private static FeedResponse<JsonDocument> Page(HttpStatusCode status, string token, params JsonDocument[] documents)
        {
            var page = A.Fake<FeedResponse<JsonDocument>>();
            A.CallTo(() => page.StatusCode).Returns(status);
            A.CallTo(() => page.Count).Returns(documents.Length);
            A.CallTo(() => page.ContinuationToken).Returns(token);
            A.CallTo(() => page.GetEnumerator()).ReturnsLazily(() => ((IEnumerable<JsonDocument>)documents).GetEnumerator());
            return page;
        }
    }

    private sealed class Iterator(FeedResponse<JsonDocument>[] pages) : FeedIterator<JsonDocument>
    {
        private int _next;
        public override bool HasMoreResults => true;
        public override Task<FeedResponse<JsonDocument>> ReadNextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pages[Math.Min(_next++, pages.Length - 1)]);
    }
}
