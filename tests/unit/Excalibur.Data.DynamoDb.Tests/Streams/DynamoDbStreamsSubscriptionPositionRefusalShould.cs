// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;
using Amazon.DynamoDBv2;

using Excalibur.Data.CloudNative;

using Microsoft.Extensions.Logging.Abstractions;

using DescribeTableResponse = Amazon.DynamoDBv2.Model.DescribeTableResponse;
using StreamSpecification = Amazon.DynamoDBv2.Model.StreamSpecification;
using StreamViewType = Amazon.DynamoDBv2.StreamViewType;
using TableDescription = Amazon.DynamoDBv2.Model.TableDescription;

namespace Excalibur.Data.DynamoDb.Tests.Streams;

/// <summary>
/// A position DynamoDB Streams cannot express is refused by name rather than substituted.
/// </summary>
/// <remarks>
/// <para>
/// These arms exist because a mutant proved the refusal was covered by nothing. Replacing the refusal with
/// "substitute toward the beginning of the retained window" passed 1096 of 1096 arms — so the suite proved
/// the position type's invariant and said nothing about whether a provider honours or quietly reinterprets
/// what it is given. Reinterpreting is the whole defect class: the retained window both over-delivers
/// (replaying everything a consumer processed) and, past the 24-hour horizon, under-delivers silently.
/// </para>
/// <para>
/// SAFETY is the refusal; LIVENESS is that the two kinds the service CAN express still open a shard.
/// Without the liveness arms, the safety arm is satisfied by a subscription that refuses everything.
/// </para>
/// </remarks>
[Trait("Category", TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class DynamoDbStreamsSubscriptionPositionRefusalShould
{
	private const string TableName = "refusal-table";
	private const string StreamArn = "arn:aws:dynamodb:us-east-1:000000000000:table/refusal-table/stream/1";
	// The AWS SDK's own analyzer enforces a 28-character minimum on a shard id.
	private const string ShardId = "shardId-00000001700000000000-r";

	/// <summary>
	/// SAFETY. A timestamp position is refused, naming the provider and the position.
	/// </summary>
	/// <remarks>
	/// RED-detects substituting any iterator type for the refusal. Verified by replacing the throw with
	/// <c>TRIM_HORIZON</c>: this arm fails. DynamoDB Streams offers TRIM_HORIZON, LATEST, AT_ and
	/// AFTER_SEQUENCE_NUMBER and no instant-based iterator, so there is nothing correct to substitute.
	/// </remarks>
	[Fact]
	public async Task RefuseATimestampPosition_NamingItselfAndThePosition()
	{
		var harness = new Harness(ChangeFeedPosition.FromTimestamp(DateTimeOffset.UtcNow.AddHours(-1)));

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);

		// BOUNDED DELIBERATELY. A regression that substitutes an iterator type instead of refusing leaves
		// this enumeration polling an empty stream forever, so an unbounded read would HANG the suite
		// rather than fail it -- and a hung run is far harder to diagnose than a red one. The bound turns
		// that regression into a TimeoutException, which fails this arm cleanly. Measured: without it, the
		// substitute-toward-beginning mutant hung the whole project past a ten-minute cap.
		using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var thrown = await Should.ThrowAsync<NotSupportedException>(async () =>
		{
			await foreach (var _ in subscription.ReadChangesAsync(bound.Token).ConfigureAwait(false))
			{
				break;
			}
		}).ConfigureAwait(false);

		thrown.Message.ShouldContain(
			nameof(DynamoDbStreamsSubscription<Doc>).Replace("`1", string.Empty, StringComparison.Ordinal),
			Case.Sensitive,
			"a consumer cannot act on a refusal that does not say which component refused.");
		thrown.Message.ShouldContain(
			"Timestamp",
			Case.Sensitive,
			"the refusal has to name the position that could not be honoured.");

		harness.IteratorRequests.ShouldBeEmpty(
			"refusing means opening NOTHING; opening a shard at either end of the window is the silent "
			+ "data defect this arm exists to prevent.");
	}

	/// <summary>
	/// LIVENESS. The two positions the service can express still open a shard, at the right end of it.
	/// </summary>
	/// <remarks>
	/// Makes the safety arm non-trivial: a subscription that refused every position would pass the refusal
	/// arm and fail here. Also asserts the DIRECTION, not merely that something opened — mapping both
	/// kinds to one iterator type is the inversion that loses history.
	/// </remarks>
	[Theory]
	[InlineData(false, "TRIM_HORIZON")]
	[InlineData(true, "LATEST")]
	public async Task OpenAShard_ForEveryPositionTheServiceCanExpress(bool useNow, string expected)
	{
		var position = useNow ? ChangeFeedPosition.Now : ChangeFeedPosition.Beginning;
		var harness = new Harness(position);

		await using var subscription = harness.Build();
		await subscription.StartAsync(CancellationToken.None);

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		await using var reader = subscription.ReadChangesAsync(cts.Token).GetAsyncEnumerator();
		var reading = reader.MoveNextAsync().AsTask();
		try
		{
			await harness.IteratorRequested.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
		}
		finally
		{
			await cts.CancelAsync();
			try
			{
				await reading.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
			}
			catch (OperationCanceledException) when (cts.IsCancellationRequested)
			{
				// The stream is empty by design; stop only after observing the requested iterator.
			}
		}

		var request = harness.IteratorRequests.Find(r => r.ShardId == ShardId);
		request.ShouldNotBeNull("a position the service can express must actually open the shard.");
		request.ShardIteratorType.Value.ShouldBe(
			expected,
			$"{position} must open the shard at {expected}; mapping both kinds to one end loses history "
			+ "or skips it.");
	}

	private sealed class Doc
	{
		public string? Id { get; set; }
	}

	private sealed class Harness
	{
		private readonly ChangeFeedPosition _position;

		public Harness(ChangeFeedPosition position) => _position = position;

		public List<GetShardIteratorRequest> IteratorRequests { get; } = [];

		public TaskCompletionSource IteratorRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public DynamoDbStreamsSubscription<Doc> Build()
		{
			var client = A.Fake<IAmazonDynamoDB>();
			A.CallTo(() => client.DescribeTableAsync(A<string>._, A<CancellationToken>._))
				.Returns(Task.FromResult(new DescribeTableResponse
				{
					Table = new TableDescription
					{
						TableName = TableName,
						LatestStreamArn = StreamArn,
						StreamSpecification = new StreamSpecification
						{
							StreamEnabled = true,
							StreamViewType = StreamViewType.NEW_AND_OLD_IMAGES,
						},
					},
				}));

			var streams = A.Fake<IAmazonDynamoDBStreams>();
			A.CallTo(() => streams.DescribeStreamAsync(A<DescribeStreamRequest>._, A<CancellationToken>._))
				.Returns(Task.FromResult(new DescribeStreamResponse
				{
					StreamDescription = new StreamDescription
					{
						StreamArn = StreamArn,
						StreamStatus = StreamStatus.ENABLED,
						Shards = [new Shard { ShardId = ShardId }],
					},
				}));

			A.CallTo(() => streams.GetShardIteratorAsync(
					A<GetShardIteratorRequest>._, A<CancellationToken>._))
				.Invokes((GetShardIteratorRequest r, CancellationToken _) =>
				{
					IteratorRequests.Add(r);
					IteratorRequested.TrySetResult();
				})
				.Returns(Task.FromResult(new GetShardIteratorResponse { ShardIterator = "it-1" }));

			A.CallTo(() => streams.GetRecordsAsync(A<GetRecordsRequest>._, A<CancellationToken>._))
				.Returns(Task.FromResult(new GetRecordsResponse
				{
					Records = [],
					NextShardIterator = "it-1",
				}));

			// A REAL options instance, not a fake: a faked IChangeFeedOptions returns default for every
			// member and honours no default-interface-member, so an arm built on one cannot observe what a
			// shipped position actually does.
			var options = new ChangeFeedOptions
			{
				Position = _position,
				PollingInterval = TimeSpan.FromMilliseconds(1),
				MaxBatchSize = 10,
			};

			return new DynamoDbStreamsSubscription<Doc>(
				client, streams, TableName, "pk", "sk", options, NullLogger.Instance);
		}
	}
}
