// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;
using Amazon.DynamoDBv2;

using Excalibur.Data.CloudNative;
using Excalibur.Outbox.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;

using StreamsRecord = Amazon.DynamoDBStreams.Model.Record;
using TableDescription = Amazon.DynamoDBv2.Model.TableDescription;

namespace Excalibur.Data.DynamoDb.Tests.Outbox;

/// <summary>
/// While the outbox push subscription is active it keeps delivering: across shard closure, shard succession,
/// shards that did not exist when it began, and an iterator that expired.
/// </summary>
/// <remarks>
/// The defect: the shard set was read once and the poll loop ran only while that set was non-empty. A shard
/// is dropped when it closes or its iterator expires, so the enumeration COMPLETED NORMALLY after the first
/// rollover, with no exception and no log. The first, second and fifth arms are red against that; the third
/// and fourth are their counterweights (do not redeliver a closed shard; do not skip a successor's start).
/// </remarks>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "DynamoDb")]
public sealed class DynamoDbOutboxStreamsSubscriptionShardRotationShould
{
	private const string StreamArn = "arn:aws:dynamodb:us-east-1:000000000000:table/outbox/stream/x";
	private const string First = "shardId-first";
	private const string Successor = "shardId-successor";

	private static readonly TimeSpan Timeout =
		global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30));

	[Fact]
	public async Task KeepDelivering_AfterEveryShardOpenAtSubscribeTimeHasClosed()
	{
		var harness = new Harness();
		harness.AddShard(First);
		harness.Enqueue(First, "before");

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);
		using var cts = new CancellationTokenSource();
		await using var feed = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

		(await Next(feed)).ShouldBeTrue();
		feed.Current.DocumentId.ShouldBe("before");

		harness.CloseShard(First);
		harness.AddShard(Successor);
		harness.Enqueue(Successor, "after");

		(await Next(feed)).ShouldBeTrue("the feed must not end when the shards it started with close");
		feed.Current.DocumentId.ShouldBe("after");
		await cts.CancelAsync();
	}

	[Fact]
	public async Task KeepTheFeedOpen_WhenNoShardExistsYet()
	{
		var harness = new Harness();

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);
		using var cts = new CancellationTokenSource();
		await using var feed = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
		var next = Next(feed);

		harness.AddShard(First);
		harness.Enqueue(First, "first-ever");

		(await next).ShouldBeTrue("a stream with no shard yet must not complete the feed");
		feed.Current.DocumentId.ShouldBe("first-ever");
		await cts.CancelAsync();
	}

	[Fact]
	public async Task NotReopenAShardThatHasBeenReadToItsEnd()
	{
		var harness = new Harness();
		harness.AddShard(First);
		harness.Enqueue(First, "only");

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);
		using var cts = new CancellationTokenSource();
		await using var feed = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

		(await Next(feed)).ShouldBeTrue();
		harness.CloseShard(First);
		harness.AddShard(Successor);
		harness.Enqueue(Successor, "after");
		(await Next(feed)).ShouldBeTrue();

		// One more delivery forces at least one further discovery pass after the closure was observed;
		// without it the assertion runs before a reopen could have happened and cannot fail.
		harness.Enqueue(Successor, "later");
		(await Next(feed)).ShouldBeTrue();
		feed.Current.DocumentId.ShouldBe("later");

		// The closed shard is still in the stream description, as it is for a day on the service.
		harness.OpensOf(First).ShouldBe(1, "a closed shard reopened on every poll is redelivered forever");
		await cts.CancelAsync();
	}

	[Fact]
	public async Task OpenALaterDiscoveredShardAtTrimHorizon_EvenWhenStartingFromNow()
	{
		var harness = new Harness { StartPosition = ChangeFeedStartPosition.Now };
		harness.AddShard(First);

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);
		using var cts = new CancellationTokenSource();
		await using var feed = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
		var next = Next(feed);

		harness.CloseShard(First);
		harness.AddShard(Successor);
		harness.Enqueue(Successor, "after");
		(await next).ShouldBeTrue();

		harness.OpenOf(First).ShardIteratorType.ShouldBe(ShardIteratorType.LATEST);
		harness.OpenOf(Successor).ShardIteratorType.ShouldBe(
			ShardIteratorType.TRIM_HORIZON,
			"a successor carries every write since its parent closed; opening it at LATEST skips them");
		await cts.CancelAsync();
	}

	[Fact]
	public async Task ResumeAfterTheLastRecordItRead_WhenAnIteratorExpires()
	{
		var harness = new Harness();
		harness.AddShard(First);
		harness.Enqueue(First, "one");

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);
		using var cts = new CancellationTokenSource();
		await using var feed = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

		(await Next(feed)).ShouldBeTrue();
		harness.ExpireIteratorOnce(First);
		harness.Enqueue(First, "two");

		(await Next(feed)).ShouldBeTrue("an expired iterator must be replaced, not dropped with its shard");
		feed.Current.DocumentId.ShouldBe("two");

		var reopen = harness.IteratorRequests.Last(r => r.ShardId == First);
		reopen.ShardIteratorType.ShouldBe(ShardIteratorType.AFTER_SEQUENCE_NUMBER);
		reopen.SequenceNumber.ShouldBe("one");
		await cts.CancelAsync();
	}

	[Fact]
	public async Task SurfaceADisabledStream_RatherThanCompletingSilently()
	{
		var harness = new Harness { StreamStatus = StreamStatus.DISABLED };

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);
		using var cts = new CancellationTokenSource();
		await using var feed = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

		_ = await Should.ThrowAsync<InvalidOperationException>(() => Next(feed));
	}

	private static Task<bool> Next(IAsyncEnumerator<IChangeFeedEvent<CloudOutboxMessage>> feed) =>
		feed.MoveNextAsync().AsTask().WaitAsync(Timeout);

	private sealed class Harness
	{
		private readonly object _gate = new();
		private readonly List<string> _shards = [];
		private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
		private readonly HashSet<string> _expireOnce = new(StringComparer.Ordinal);
		private readonly Dictionary<string, Queue<string>> _pending = new(StringComparer.Ordinal);
		private readonly IAmazonDynamoDBStreams _streams = A.Fake<IAmazonDynamoDBStreams>();
		private readonly IAmazonDynamoDB _client = A.Fake<IAmazonDynamoDB>();

		public Harness()
		{
			A.CallTo(() => _streams.DescribeStreamAsync(A<DescribeStreamRequest>._, A<CancellationToken>._))
				.ReturnsLazily(() =>
				{
					lock (_gate)
					{
						return new DescribeStreamResponse
						{
							StreamDescription = new StreamDescription
							{
								StreamStatus = StreamStatus,
								Shards = [.. _shards.Select(id => new Shard { ShardId = id })],
							},
						};
					}
				});

			A.CallTo(() => _streams.GetShardIteratorAsync(A<GetShardIteratorRequest>._, A<CancellationToken>._))
				.ReturnsLazily((GetShardIteratorRequest request, CancellationToken _) =>
				{
					lock (_gate)
					{
						IteratorRequests.Add(request);
					}

					return new GetShardIteratorResponse { ShardIterator = "iterator|" + request.ShardId };
				});

			A.CallTo(() => _streams.GetRecordsAsync(A<GetRecordsRequest>._, A<CancellationToken>._))
				.ReturnsLazily((GetRecordsRequest request, CancellationToken _) =>
				{
					var shardId = request.ShardIterator.Split('|')[1];
					lock (_gate)
					{
						if (_expireOnce.Remove(shardId))
						{
							throw new ExpiredIteratorException("injected");
						}

						List<StreamsRecord> batch = [];
						if (_pending.TryGetValue(shardId, out var queue))
						{
							while (queue.Count > 0)
							{
								batch.Add(MakeRecord(queue.Dequeue()));
							}
						}

						var closed = _closed.Contains(shardId) && batch.Count == 0;
						return new GetRecordsResponse
						{
							Records = batch,
							NextShardIterator = closed ? null : request.ShardIterator,
						};
					}
				});

			A.CallTo(() => _client.DescribeTableAsync("outbox", A<CancellationToken>._))
				.Returns(new Amazon.DynamoDBv2.Model.DescribeTableResponse
				{
					Table = new TableDescription { LatestStreamArn = StreamArn },
				});
		}

		public List<GetShardIteratorRequest> IteratorRequests { get; } = [];

		public StreamStatus StreamStatus { get; init; } = StreamStatus.ENABLED;

		public ChangeFeedStartPosition StartPosition { get; init; } = ChangeFeedStartPosition.Beginning;

		public void AddShard(string shardId)
		{
			lock (_gate)
			{
				_shards.Add(shardId);
			}
		}

		public void CloseShard(string shardId)
		{
			lock (_gate)
			{
				_ = _closed.Add(shardId);
			}
		}

		public void ExpireIteratorOnce(string shardId)
		{
			lock (_gate)
			{
				_ = _expireOnce.Add(shardId);
			}
		}

		public void Enqueue(string shardId, string messageId)
		{
			lock (_gate)
			{
				if (!_pending.TryGetValue(shardId, out var queue))
				{
					_pending[shardId] = queue = new Queue<string>();
				}

				queue.Enqueue(messageId);
			}
		}

		public int OpensOf(string shardId)
		{
			lock (_gate)
			{
				return IteratorRequests.Count(r => r.ShardId == shardId);
			}
		}

		public GetShardIteratorRequest OpenOf(string shardId)
		{
			lock (_gate)
			{
				return IteratorRequests.First(r => r.ShardId == shardId);
			}
		}

		public DynamoDbOutboxStreamsSubscription Build()
		{
			var options = A.Fake<IChangeFeedOptions>();
			A.CallTo(() => options.PollingInterval).Returns(TimeSpan.FromMilliseconds(1));
			A.CallTo(() => options.MaxBatchSize).Returns(100);
			A.CallTo(() => options.StartPosition).Returns(StartPosition);

			return new DynamoDbOutboxStreamsSubscription(
				_client, _streams, new DynamoDbOutboxOptions(), options, NullLogger.Instance);
		}

		private static StreamsRecord MakeRecord(string messageId)
		{
			var keys = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
			{
				["pk"] = new() { S = "partition-1" },
				["sk"] = new() { S = messageId },
			};

			return new StreamsRecord
			{
				EventID = messageId,
				EventName = OperationType.INSERT,
				Dynamodb = new StreamRecord
				{
					SequenceNumber = messageId,
					ApproximateCreationDateTime = DateTime.UtcNow,
					Keys = keys,
					NewImage = new Dictionary<string, AttributeValue>(keys, StringComparer.Ordinal)
					{
						["isPublished"] = new() { BOOL = false },
					},
				},
			};
		}
	}
}
