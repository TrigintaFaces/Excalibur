// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;
using System.Threading.Channels;

using Excalibur.Data.CloudNative;
using Excalibur.Data.CosmosDb;
using Excalibur.EventSourcing.CosmosDb;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.CosmosDb;

/// <summary>
/// The event-store change-feed subscription checkpoints a page's continuation token only once the last event
/// of that page has been handed to the consumer.
/// </summary>
/// <remarks>
/// A page's token resumes after the whole page, and every event of the page carries it. The subscription
/// hands events over in whatever groups its internal channel happens to hold, which can end mid-page. It used
/// to checkpoint after each group, so a stop before the rest of the page was read resumed past events that
/// were never delivered, with nothing reporting it. Unit-level: the feed and the checkpoint store are doubles.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class CosmosDbEventStoreChangeFeedPageCheckpointShould : UnitTestBase
{
	private const string PageToken = "after-the-page";

	// SAFETY, consumer side. Two of a page's three events have been handed over; the checkpoint must not move.
	// LIVENESS in the same arm: once the third is handed over it moves, once, to the page's token.
	// RED input: checkpoint after every drained group.
	[Fact]
	public async Task NotCheckpointAPageUntilItsLastEventHasBeenHandedOver()
	{
		var store = A.Fake<IChangeFeedCheckpointStore>();
		_ = A.CallTo(() => store.AdvanceAsync(A<string>._, A<string?>._, A<string>._, A<CancellationToken>._))
			.Returns(CheckpointAdvanceOutcome.Advanced);
		await using var sut = new CosmosDbEventStoreChangeFeedSubscription(
			A.Fake<Container>(), new CosmosDbEventStoreOptions { MaxBatchSize = 4, ChangeFeedPollIntervalMs = 1 }, NullLogger.Instance, store);
		SetPrivateField(sut, "_isActive", true);
		var channel = GetPrivateChannel(sut);

		await channel.Writer.WriteAsync(Event(1, completesPage: false));
		await channel.Writer.WriteAsync(Event(2, completesPage: false));

		var enumerator = sut.ReadChangesAsync(CancellationToken.None).GetAsyncEnumerator();
		try
		{
			(await enumerator.MoveNextAsync()).ShouldBeTrue();
			(await enumerator.MoveNextAsync()).ShouldBeTrue();

			// The third event arrives only now, so the first two were drained as a group of their own.
			await channel.Writer.WriteAsync(Event(3, completesPage: true));
			(await enumerator.MoveNextAsync()).ShouldBeTrue();

			A.CallTo(() => store.AdvanceAsync(A<string>._, A<string?>._, A<string>._, A<CancellationToken>._))
				.MustNotHaveHappened();

			SetPrivateField(sut, "_isActive", false);
			(await enumerator.MoveNextAsync()).ShouldBeFalse();
		}
		finally
		{
			await enumerator.DisposeAsync();
		}

		A.CallTo(() => store.AdvanceAsync(A<string>._, A<string?>._, PageToken, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	// Producer side: of the events read from one feed page, exactly the last is marked as completing it, and
	// a framework bookkeeping document at the end of the page does not take the mark with it.
	// RED input: mark nothing (the checkpoint then never moves) or mark every event.
	[Fact]
	public async Task MarkOnlyTheLastEventOfAFeedPageAsCompletingIt()
	{
		var documents = new List<EventDocument>
		{
			Document("e1"),
			Document("e2"),
			Document("e3"),
			new() { Id = CosmosDbEventStore.HeadDocumentId, StreamId = "Order:1" },
		};
		CosmosDbEventStore.IsMetadataDocument(documents[^1]).ShouldBeTrue("the premise: the page ends in a bookkeeping document");

		await using var sut = new CosmosDbEventStoreChangeFeedSubscription(
			A.Fake<Container>(), new CosmosDbEventStoreOptions { MaxBatchSize = 10, ChangeFeedPollIntervalMs = 60_000 }, NullLogger.Instance);

		// The feed is a hand-written double: the document type is internal, so a generated proxy cannot be built
		// for it. The polling loop is started directly over it.
		SetPrivateField(sut, "_feedIterator", new OnePageIterator(new Page(documents, PageToken)));
		SetPrivateField(sut, "_isActive", true);
		using var polling = new CancellationTokenSource();
		_ = (Task)typeof(CosmosDbEventStoreChangeFeedSubscription)
			.GetMethod("PollChangeFeedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(sut, [polling.Token])!;

		var channel = GetPrivateChannel(sut);
		var produced = new List<EventStoreChangeFeedEvent>();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		while (produced.Count < 3)
		{
			produced.Add((EventStoreChangeFeedEvent)await channel.Reader.ReadAsync(timeout.Token));
		}

		produced.Select(static e => e.DocumentId).ShouldBe(["e1", "e2", "e3"]);
		produced.Select(static e => e.CompletesPage).ShouldBe([false, false, true]);
		produced.ShouldAllBe(static e => e.ContinuationToken == PageToken);
		await polling.CancelAsync();
	}

	private sealed class Page(List<EventDocument> documents, string token) : FeedResponse<EventDocument>
	{
		public override Headers Headers { get; } = [];

		public override IEnumerable<EventDocument> Resource => documents;

		public override System.Net.HttpStatusCode StatusCode => System.Net.HttpStatusCode.OK;

		public override CosmosDiagnostics Diagnostics => null!;

		public override string ContinuationToken => token;

		public override int Count => documents.Count;

		public override string IndexMetrics => string.Empty;

		public override IEnumerator<EventDocument> GetEnumerator() => documents.GetEnumerator();
	}

	private sealed class OnePageIterator(FeedResponse<EventDocument> page) : FeedIterator<EventDocument>
	{
		private int _reads;

		public override bool HasMoreResults => Volatile.Read(ref _reads) == 0;

		public override Task<FeedResponse<EventDocument>> ReadNextAsync(CancellationToken cancellationToken = default)
		{
			_ = Interlocked.Increment(ref _reads);
			return Task.FromResult(page);
		}
	}

	private static EventDocument Document(string id) =>
		new()
		{
			Id = id,
			StreamId = "Order:1",
			EventId = id,
			AggregateId = "1",
			AggregateType = "Order",
			EventType = "OrderCreated",
			Version = 1,
			Timestamp = DateTimeOffset.UnixEpoch,
			EventData = [1],
		};

	private static EventStoreChangeFeedEvent Event(long sequence, bool completesPage) =>
		new(
			ChangeFeedEventType.Created,
			new CloudStoredEvent
			{
				EventId = $"evt-{sequence}",
				AggregateId = "1",
				AggregateType = "Order",
				EventType = "OrderCreated",
				EventData = [1],
				Version = sequence,
				Timestamp = DateTimeOffset.UnixEpoch,
				PartitionKeyValue = "Order:1",
				DocumentId = $"doc-{sequence}",
			},
			$"doc-{sequence}",
			new Excalibur.Data.CloudNative.PartitionKey("Order:1"),
			DateTimeOffset.UnixEpoch,
			PageToken,
			sequence)
		{
			CompletesPage = completesPage,
		};

	private static Channel<IChangeFeedEvent<CloudStoredEvent>> GetPrivateChannel(CosmosDbEventStoreChangeFeedSubscription subscription) =>
		(Channel<IChangeFeedEvent<CloudStoredEvent>>)typeof(CosmosDbEventStoreChangeFeedSubscription)
			.GetField("_channel", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(subscription)!;

	private static void SetPrivateField(object instance, string fieldName, object value) =>
		instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
}
