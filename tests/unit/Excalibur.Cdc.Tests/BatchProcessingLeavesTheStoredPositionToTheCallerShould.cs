// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;

using Amazon.DynamoDBv2;

using Excalibur.Cdc.DynamoDb;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.Tests;

/// <summary>
/// Locks the <c>ICdcStreamProcessor</c> position contract: <c>ProcessBatchAsync</c> leaves the STORED
/// position untouched, and <c>ConfirmPositionAsync</c> is the only thing that moves it.
/// </summary>
/// <remarks>
/// <para>
/// This is the contract a consumer has to know, and nothing in the product used to tell them.
/// <c>ConfirmPositionAsync</c> appeared in zero documentation pages, and the only batch/serverless sample
/// shipped omitted it -- so a host polling batches in a serverless function re-read the same window on
/// every invocation, forever, while reporting a positive processed count each time. Each invocation is a
/// fresh process loading a stored checkpoint that nothing moved.
/// </para>
/// <para>
/// <b>These arms lock the contract in the direction it would plausibly be broken.</b> The tempting
/// "helpful" change is to make the batch path confirm for the caller -- for this provider it is a
/// one-token edit, <c>autoConfirm: false</c> to <c>true</c> at the public entry point. That would
/// checkpoint BEFORE the caller's own downstream commit, so a crash in between loses those changes with
/// nothing to replay them from. The caller owning the confirm is the stronger contract, and the first arm
/// below is what stops it being quietly traded away.
/// </para>
/// <para>
/// <b>Why DynamoDB.</b> It is the provider whose durable save is already implemented and merely gated, so
/// an accidental auto-confirm is a single token. The same contract holds for Cosmos DB and Firestore,
/// whose processors also save only inside their own <c>ConfirmPositionAsync</c>.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Cdc")]
public sealed class BatchProcessingLeavesTheStoredPositionToTheCallerShould
{
	private const string StreamArn = "arn:aws:dynamodb:us-east-1:000000000000:table/orders/stream/2026";
	private const string ShardId = "shardId-00000001764547200000-a1b2c3d4";

	// The AWS SDK ships an analyzer that enforces realistic field lengths (a shard id needs 28
	// characters, a sequence number 21), so these are real-shaped rather than short placeholders --
	// which is a better fixture anyway: a fabricated short value would not survive a real stream.
	private const string HandledSequenceNumber = "100000000003741442582";

	/// <summary>
	/// SAFETY: processing a batch must not write a durable position.
	/// </summary>
	/// <remarks>
	/// The liveness assertions are in this arm deliberately: a batch that processed NOTHING would also
	/// save nothing, so without them the arm would pass while measuring an empty stream rather than the
	/// contract.
	/// </remarks>
	[Fact]
	public async Task NotWriteADurablePositionWhenOnlyTheBatchRan()
	{
		var store = A.Fake<IDynamoDbCdcStateStore>();
		await using var processor = CreateProcessor(store);

		var handled = new List<string>();
		var processed = await processor.ProcessBatchAsync(
			(changeEvent, _) =>
			{
				handled.Add(changeEvent.ChangeType.ToString());
				return Task.CompletedTask;
			},
			TestContext.Current.CancellationToken);

		// LIVENESS, load-bearing: an empty batch saves nothing either, so without these the assertion
		// below would pass against a stream that produced no records at all.
		processed.ShouldBe(1, "the faked stream must actually deliver one record, or nothing is measured.");
		handled.Count.ShouldBe(1, "the handler must actually have been invoked.");

		A.CallTo(() => store.SavePositionAsync(
				A<string>._, A<DynamoDbCdcPosition>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	/// <summary>
	/// LIVENESS: confirming DOES write a durable position.
	/// </summary>
	/// <remarks>
	/// Without this arm the one above is satisfied by a processor whose confirm is also inert -- in which
	/// case the position never advances by any route and the consumer is no better off than under the
	/// defect this contract documents.
	/// </remarks>
	[Fact]
	public async Task WriteADurablePositionWhenTheCallerConfirms()
	{
		var store = A.Fake<IDynamoDbCdcStateStore>();
		await using var processor = CreateProcessor(store);

		_ = await processor.ProcessBatchAsync(
			(_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

		var position = await processor.GetCurrentPositionAsync(TestContext.Current.CancellationToken);
		await processor.ConfirmPositionAsync(position, TestContext.Current.CancellationToken);

		A.CallTo(() => store.SavePositionAsync(
				A<string>._, A<DynamoDbCdcPosition>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	/// <summary>
	/// The position handed to the caller names the change that was HANDLED, never one merely fetched.
	/// </summary>
	/// <remarks>
	/// This is what makes the documented sequence -- process, commit your own work, read the position,
	/// confirm it -- safe to recommend. The position advances only after the handler returns, so a caller
	/// confirming it cannot skip a change no handler saw.
	/// </remarks>
	[Fact]
	public async Task ReportAPositionCoveringOnlyWhatAHandlerReturnedFor()
	{
		var store = A.Fake<IDynamoDbCdcStateStore>();
		await using var processor = CreateProcessor(store);

		var before = await processor.GetCurrentPositionAsync(TestContext.Current.CancellationToken);
		before.ShardPositions.ShouldNotContainKey(
			ShardId, "nothing has been handled yet, so no shard position should exist.");

		_ = await processor.ProcessBatchAsync(
			(_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

		var after = await processor.GetCurrentPositionAsync(TestContext.Current.CancellationToken);
		after.ShardPositions.ShouldContainKeyAndValue(
			ShardId,
			HandledSequenceNumber,
			"the reported position must name the sequence number of the record the handler returned for. "
			+ "That is why confirming it is always safe: it can never name a change no handler saw.");
	}

	private static DynamoDbCdcProcessor CreateProcessor(IDynamoDbCdcStateStore store)
	{
		var streams = A.Fake<IAmazonDynamoDBStreams>();

		_ = A.CallTo(() => streams.DescribeStreamAsync(
				A<DescribeStreamRequest>._, A<CancellationToken>._))
			.Returns(new DescribeStreamResponse
			{
				StreamDescription = new StreamDescription
				{
					StreamArn = StreamArn,
					StreamStatus = StreamStatus.ENABLED,
					Shards =
					[
						new Shard
						{
							ShardId = ShardId,
							SequenceNumberRange = new SequenceNumberRange { StartingSequenceNumber = "100000000003741442500" },
						},
					],
				},
			});

		_ = A.CallTo(() => streams.GetShardIteratorAsync(
				A<GetShardIteratorRequest>._, A<CancellationToken>._))
			.Returns(new GetShardIteratorResponse { ShardIterator = "iterator-1" });

		// One record on the first call, then nothing. A fake that returned the same record forever would
		// make a bounded loop look like progress and might never terminate.
		var served = false;
		_ = A.CallTo(() => streams.GetRecordsAsync(A<GetRecordsRequest>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				if (served)
				{
					return new GetRecordsResponse { Records = [], NextShardIterator = null };
				}

				served = true;
				return new GetRecordsResponse
				{
					NextShardIterator = "iterator-2",
					Records =
					[
						new Amazon.DynamoDBStreams.Model.Record
						{
							EventName = OperationType.INSERT,
							Dynamodb = new StreamRecord
							{
								SequenceNumber = HandledSequenceNumber,
								Keys = new Dictionary<string, AttributeValue>
								{
									["id"] = new() { S = "order-1" },
								},
								NewImage = new Dictionary<string, AttributeValue>
								{
									["id"] = new() { S = "order-1" },
								},
							},
						},
					],
				};
			});

		return new DynamoDbCdcProcessor(
			A.Fake<IAmazonDynamoDB>(),
			streams,
			store,
			Options.Create(new DynamoDbCdcOptions
			{
				TableName = "orders",

				// Supplied so the processor never calls DescribeTableAsync to discover it -- the fake
				// dynamo client is present only to satisfy the constructor.
				StreamArn = StreamArn,
				ProcessorName = "position-contract",
				MaxBatchSize = 10,
			}),
			NullLogger<DynamoDbCdcProcessor>.Instance);
	}
}
