// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.DeadLetter;

/// <summary>Observable replay and publication outcomes through the real DLQ manager and consumer.</summary>
/// <remarks>The native client is the fault seam. Successful copies explicitly report Persisted;
/// producer persistence-status policy is a separate contract from this prefix/replay regression.</remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterReplayShould
{
	private const string Topic = "orders.dead-letter";

	[Theory]
	[InlineData("publication-failure")]
	[InlineData("filter")]
	[InlineData("subset")]
	public async Task PreserveAnEarlierOwedRecordUntilItsOwnSuccessfulPublication(string cause)
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		messages.Count.ShouldBe(2);
		fixture.FailPublication = cause == "publication-failure" ? static body => body == "body-0-10" : null;
		var options = new ReprocessOptions { RetryDelay = TimeSpan.Zero };
		if (cause == "filter") options.MessageFilter = message => message != messages[0];
		IReadOnlyList<DeadLetterMessage> selected = cause == "subset" ? [messages[1]] : messages;

		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(selected, options, CancellationToken.None);

		fixture.Published.ShouldHaveSingleItem().ShouldBe("body-0-11");
		fixture.Commits.ShouldBeEmpty("publication of offset 11 cannot remove owed offset 10");
		result.SuccessCount.ShouldBe(0, "the destination copy exists but source removal is not confirmed");
		result.FailureCount.ShouldBe(cause == "publication-failure" ? 2 : 1);
		result.SkippedCount.ShouldBe(cause == "filter" ? 1 : 0);
		result.TotalCount.ShouldBe(cause == "subset" ? 1 : 2);

		fixture.FailPublication = null;
		var closed = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		closed.SuccessCount.ShouldBe(1);
		fixture.Commits.Last().Offset.Value.ShouldBe(12);
		fixture.Published.ShouldBe(["body-0-11", "body-0-10"], "closing a hole retries the earned commit, not the later publication");
		result.SuccessCount.ShouldBe(0, "later progress cannot rewrite a historical operation result");
	}

	[Fact]
	public async Task RetainedPublicationDoesNotAuthorizeALaterRecordToCrossIt()
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		var retained = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[0]],
			new ReprocessOptions { RemoveFromDlq = false, RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		retained.SuccessCount.ShouldBe(1);
		fixture.Published.ShouldHaveSingleItem().ShouldBe("body-0-10");
		fixture.Commits.ShouldBeEmpty("RemoveFromDlq=false is an explicit retention request");

		var later = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[1]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		later.FailureCount.ShouldBe(1);
		fixture.Commits.ShouldBeEmpty();
	}

	[Theory]
	[InlineData("get")]
	[InlineData("peek")]
	[InlineData("statistics")]
	public async Task ReplayUnsettledSnapshotsOnTheSameManager(string read)
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var first = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		first.Count.ShouldBe(2);
		MemoryMarshal.TryGetArray(first[0].OriginalMessage.Body, out var buffer).ShouldBeTrue();
		buffer.Count.ShouldBeGreaterThan(0);
		buffer.Array.ShouldNotBeNull();
		buffer.Array[buffer.Offset] = (byte)'X';
		first[0].OriginalMessage.Body.Span[0].ShouldBe((byte)'X', "this concrete DTO path must actually expose the mutated byte");
		first[0].OriginalMessage.Body = new byte[] { 99 };
		first[0].Metadata["kafka_offset"] = "999";
		if (read == "statistics")
		{
			var statistics = await fixture.Manager.GetStatisticsAsync(CancellationToken.None);
			statistics.MessageCount.ShouldBe(2, "a sampled inventory cannot forget records merely because they were read");
		}
		var replay = read == "peek"
			? fixture.Reader.Peek(Topic, 2, CancellationToken.None)
			: await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		replay.Count.ShouldBe(2);
		replay[0].ShouldNotBeSameAs(first[0]);
		replay[0].Metadata["kafka_offset"].ShouldBe("10");
		Encoding.UTF8.GetString(replay[0].OriginalMessage.Body.Span).ShouldBe("body-0-10");
		fixture.Commits.ShouldBeEmpty();
	}

	[Fact]
	public async Task PublishImportedDtoButReportRemovalWithoutAuthorityAsOneFailure()
	{
		using var fixture = new Fixture();
		var imported = new DeadLetterMessage
		{
			OriginalMessage = new TransportMessage { Id = "imported", Body = Encoding.UTF8.GetBytes("imported-body") },
			OriginalSource = "orders",
			Metadata = new Dictionary<string, string> { ["kafka_topic"] = Topic, ["kafka_partition"] = "0", ["kafka_offset"] = "999" },
		};
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync([imported],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.Published.ShouldHaveSingleItem().ShouldBe("imported-body");
		fixture.Commits.ShouldBeEmpty("arbitrary coordinates are not source custody");
		result.SuccessCount.ShouldBe(0);
		result.FailureCount.ShouldBe(1);
		result.TotalCount.ShouldBe(1);
		var failure = result.Failures.ShouldHaveSingleItem();
		failure.Message.ShouldBeSameAs(imported);
		failure.Reason.ShouldContain("copy may exist", Case.Insensitive);
		failure.Reason.ShouldContain("removal was not confirmed", Case.Insensitive);
	}

	[Fact]
	public async Task PublishImportedDtoSuccessfullyWhenRemovalWasNotRequested()
	{
		using var fixture = new Fixture();
		var imported = new DeadLetterMessage
		{
			OriginalMessage = new TransportMessage { Id = "imported", Body = Encoding.UTF8.GetBytes("imported-body") },
		};
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync([imported],
			new ReprocessOptions { RemoveFromDlq = false, RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.Published.ShouldHaveSingleItem().ShouldBe("imported-body");
		result.SuccessCount.ShouldBe(1);
		result.FailureCount.ShouldBe(0);
		fixture.Commits.ShouldBeEmpty();
	}

	[Fact]
	public async Task CaptureEverySelectedReceiptBeforeAnyUserCallbackMutatesAnotherDto()
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		var callbackCount = 0;
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions
			{
				RetryDelay = TimeSpan.Zero,
				MessageFilter = _ =>
				{
					if (++callbackCount == 1) messages[1].Metadata["kafka_offset"] = "999";
					return true;
				},
			}, CancellationToken.None);
		callbackCount.ShouldBe(2);
		fixture.Published.Count.ShouldBe(2);
		fixture.Commits.Last().Offset.Value.ShouldBe(12, "a callback cannot change another candidate's captured source coordinates");
		result.SuccessCount.ShouldBe(2);
		result.TotalCount.ShouldBe(2);
	}

	[Fact]
	public async Task ClassifyReorderedSuccessfulRecordsAfterTheirWholePrefixIsCommitted()
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[1], messages[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.Published.ShouldBe(["body-0-11", "body-0-10"]);
		fixture.Commits.Last().Offset.Value.ShouldBe(12);
		result.SuccessCount.ShouldBe(2);
		result.FailureCount.ShouldBe(0);
		result.TotalCount.ShouldBe(2);
	}

	[Fact]
	public async Task CommitObservedSparseOffsetsWithoutInventingAnUnseenHole()
	{
		using var fixture = new Fixture(Record(10), Record(14));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.Published.Count.ShouldBe(2);
		fixture.Commits.Last().Offset.Value.ShouldBe(15);
		result.SuccessCount.ShouldBe(2);
	}

	[Fact]
	public async Task AdvanceAnIndependentPartitionWhileAnotherHasAHole()
	{
		using var fixture = new Fixture(Record(10), Record(11), Record(20, 1));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(3, CancellationToken.None);
		messages.Count.ShouldBe(3);
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[1], messages[2]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.Published.ShouldBe(["body-0-11", "body-1-20"]);
		fixture.Commits.ShouldHaveSingleItem().ShouldBe(new TopicPartitionOffset(Topic, new Partition(1), new Offset(21)));
		result.SuccessCount.ShouldBe(1);
		result.FailureCount.ShouldBe(1);
		result.Failures.ShouldHaveSingleItem().Message.ShouldBeSameAs(messages[1]);

		var completed = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		completed.SuccessCount.ShouldBe(1);
		fixture.Commits.Last().ShouldBe(new TopicPartitionOffset(Topic, new Partition(0), new Offset(12)));
		fixture.Published.ShouldBe(["body-0-11", "body-1-20", "body-0-10"]);
	}

	[Theory]
	[InlineData("clone")]
	[InlineData("missing")]
	[InlineData("foreign")]
	public async Task BindRemovalToCurrentIssuerAuthorityWhileKeepingDtosPublishable(string authority)
	{
		using var issuer = new Fixture(Record(10));
		using var other = new Fixture();
		var original = (await issuer.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
		var clone = new DeadLetterMessage
		{
			OriginalMessage = new TransportMessage { Id = original.OriginalMessage.Id, Body = original.OriginalMessage.Body.ToArray() },
			OriginalSource = original.OriginalSource,
			Metadata = authority == "missing" ? [] : new Dictionary<string, string>(original.Metadata),
		};
		var owner = authority == "foreign" ? other : issuer;
		var result = await owner.Manager.ReprocessDeadLetterMessagesAsync([clone],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		owner.Published.ShouldBe(["body-0-10"]);
		result.TotalCount.ShouldBe(1);
		if (authority == "clone")
		{
			result.SuccessCount.ShouldBe(1);
			owner.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		}
		else
		{
			result.FailureCount.ShouldBe(1);
			result.Failures.ShouldHaveSingleItem().Reason.ShouldContain("removal was not confirmed", Case.Insensitive);
			owner.Commits.ShouldBeEmpty();
		}
	}

	[Fact]
	public async Task TreatEachExplicitRequestAsANewPublicationEvenAfterTheReceiptWasRemoved()
	{
		using var fixture = new Fixture(Record(10));
		var message = (await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
		var first = await fixture.Manager.ReprocessDeadLetterMessagesAsync([message],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		first.SuccessCount.ShouldBe(1);
		var repeated = await fixture.Manager.ReprocessDeadLetterMessagesAsync([message],
			new ReprocessOptions
			{
				RemoveFromDlq = false, RetryDelay = TimeSpan.Zero, TargetQueue = "another-destination",
				MessageTransform = _ => new TransportMessage { Id = "edited", Body = Encoding.UTF8.GetBytes("edited-body") },
			}, CancellationToken.None);
		repeated.SuccessCount.ShouldBe(1);
		fixture.Published.ShouldBe(["body-0-10", "edited-body"]);
		fixture.PublishedTopics.ShouldBe(["orders", "another-destination"]);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
	}

	[Theory]
	[InlineData("filter")]
	[InlineData("transform")]
	[InlineData("publication")]
	public async Task PermitNativeReadReentryFromEveryUserCodeBoundary(string boundary)
	{
		using var fixture = new Fixture(Record(10));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		var reentries = 0;
		using var completed = new ManualResetEventSlim();
		var signalGate = new object();
		var signalClosed = false;
		Task? worker = null;
		Task StartReentry()
		{
			worker = Task.Run(() =>
			{
				try
				{
					var replay = fixture.Reader.Peek(Topic, 1, CancellationToken.None);
					replay.ShouldHaveSingleItem().OriginalMessage.Id.ShouldBe(messages[0].OriginalMessage.Id);
					Interlocked.Increment(ref reentries);
				}
				finally
				{
					lock (signalGate)
					{
						if (!signalClosed) completed.Set();
					}
				}
			}, CancellationToken.None);
			return worker;
		}
		void ReenterSynchronously()
		{
			_ = StartReentry();
			completed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue(
				"a different thread must pass the native gate before the synchronous callback returns");
		}
		var options = new ReprocessOptions { RetryDelay = TimeSpan.Zero };
		if (boundary == "filter")
		{
			options.MessageFilter = _ => { ReenterSynchronously(); return true; };
		}
		else if (boundary == "transform")
		{
			options.MessageTransform = message => { ReenterSynchronously(); return message; };
		}
		else
		{
			fixture.BeforePublication = _ => StartReentry().WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
		}
		try
		{
			var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages, options, CancellationToken.None);
			result.SuccessCount.ShouldBe(1);
			reentries.ShouldBe(1, "the callback must actually cross the native gate from a different thread");
			fixture.Published.ShouldBe(["body-0-10"]);
		}
		finally
		{
			try
			{
				if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
			}
			finally
			{
				// If a broken implementation outlives the bounded drain, its eventual callback cannot
				// Set a disposed signal. The tracked worker is awaited after user code releases its gate.
				lock (signalGate) signalClosed = true;
			}
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task KeepUnrevokedPartitionCustodyWhileRejectingTheOldPartitionReceipt(bool lost)
	{
		using var fixture = new Fixture(Record(10), Record(20, 1));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		fixture.Revoke([new TopicPartition(Topic, 0)], lost);
		fixture.Commits.ShouldBeEmpty("neither a lost partition nor an ordinary revoke may commit an owed record");
		var replay = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		replay.ShouldHaveSingleItem().OriginalMessage.Id.ShouldBe(messages[1].OriginalMessage.Id);
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[0], replay[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.Published.ShouldBe(["body-0-10", "body-1-20"]);
		result.SuccessCount.ShouldBe(1);
		result.FailureCount.ShouldBe(1);
		result.Failures.ShouldHaveSingleItem().Message.ShouldBeSameAs(messages[0]);
		fixture.Commits.ShouldHaveSingleItem().ShouldBe(new TopicPartitionOffset(Topic, new Partition(1), new Offset(21)));
	}

	[Fact]
	public async Task RefuseALatePublicationFromThePreviousAssignmentWithoutBlockingItsSuccessor()
	{
		using var fixture = new Fixture(Record(10));
		var old = (await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		fixture.BeforePublication = async _ => { entered.TrySetResult(); await release.Task; };
		var pending = fixture.Manager.ReprocessDeadLetterMessagesAsync([old],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		try
		{
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
			fixture.Revoke([new TopicPartition(Topic, 0)], lost: true);
			fixture.Assign([new TopicPartition(Topic, 0)]);
			fixture.Enqueue(Record(10));
			var current = (await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
			current.OriginalMessage.Id.ShouldBe(old.OriginalMessage.Id);
			release.TrySetResult();
			var stale = await pending.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
			stale.FailureCount.ShouldBe(1);
			fixture.Commits.ShouldBeEmpty();
			fixture.BeforePublication = null;
			var completed = await fixture.Manager.ReprocessDeadLetterMessagesAsync([current],
				new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
			completed.SuccessCount.ShouldBe(1);
			fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
			fixture.Published.ShouldBe(["body-0-10", "body-0-10"], "each explicit caller request publishes once");
		}
		finally
		{
			release.TrySetResult();
			await pending.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
		}
	}

	[Fact]
	public async Task RetainTheRecordWhenCancellationArrivesAfterTheNativeRead()
	{
		using var cancellation = new CancellationTokenSource();
		using var fixture = new Fixture();
		fixture.Enqueue(() => CancelAfterNativeRead(cancellation, Record(10)));
		var canceled = Should.Throw<OperationCanceledException>(() => fixture.Reader.Consume(Topic, 1, cancellation.Token));
		canceled.CancellationToken.ShouldBe(cancellation.Token);
		fixture.ConsumeCalls.ShouldBe(1);
		fixture.Commits.ShouldBeEmpty();
		var replay = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		replay.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("10");
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(replay,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		result.SuccessCount.ShouldBe(1);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
	}

	[Fact]
	public async Task PreserveMalformedWireCustodyUntilExplicitRawPurge()
	{
		var malformed = Record(10);
		malformed.Message.Headers.Add("dlq_attempt_count", Encoding.UTF8.GetBytes("not-an-integer"));
		using var fixture = new Fixture(malformed, Record(11));
		Should.Throw<FormatException>(() => fixture.Reader.Consume(Topic, 2, CancellationToken.None));
		fixture.Commits.ShouldBeEmpty();
		fixture.Published.ShouldBeEmpty();
		(await fixture.Manager.PurgeAllTenantsDeadLetterQueueAsync(CancellationToken.None)).ShouldBe(2);
		fixture.Commits.Last().Offset.Value.ShouldBe(12);
		(await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None)).ShouldBeEmpty();
	}

	[Fact]
	public async Task PreserveNativeDeserializationFaultCoordinatesUntilExplicitRawPurge()
	{
		var raw = new global::Confluent.Kafka.ConsumeResult<byte[], byte[]>
		{
			Topic = Topic, Partition = new Partition(0), Offset = new Offset(10),
			Message = new Message<byte[], byte[]> { Key = [0xff], Value = Encoding.UTF8.GetBytes("unreadable-key"), Headers = [] },
		};
		var failure = new ConsumeException(raw, new Error(ErrorCode.Local_KeyDeserialization));
		using var fixture = new Fixture();
		fixture.Enqueue(() => throw failure);
		fixture.Enqueue(Record(11));
		Should.Throw<ConsumeException>(() => fixture.Reader.Consume(Topic, 2, CancellationToken.None)).ShouldBeSameAs(failure);
		fixture.Commits.ShouldBeEmpty();
		(await fixture.Manager.PurgeAllTenantsDeadLetterQueueAsync(CancellationToken.None)).ShouldBe(2);
		fixture.Commits.Last().Offset.Value.ShouldBe(12);
		fixture.Published.ShouldBeEmpty();
	}

	[Fact]
	public async Task ReuseRetainedSnapshotsAtTheCountLimitAndAdmitAgainAfterSettlement()
	{
		using var fixture = new Fixture(new KafkaDeadLetterOptions
		{
			MaxTrackedRecords = 2, MaxRetainedBytes = 8192, MaxRetainedRecordBytes = 2048, ConsumeTimeout = TimeSpan.FromMilliseconds(1),
		}, Record(10), Record(11), Record(12));
		var first = await fixture.Manager.GetDeadLetterMessagesAsync(10, CancellationToken.None);
		first.Count.ShouldBe(2);
		fixture.ConsumeCalls.ShouldBe(2, "reserve capacity before fetching the third native record");
		for (var i = 0; i < 4; i++)
		{
			var replay = await fixture.Manager.GetDeadLetterMessagesAsync(10, CancellationToken.None);
			replay.Count.ShouldBe(2);
			replay[0].ShouldNotBeSameAs(first[0]);
			replay[0].Metadata.OrderBy(pair => pair.Key).ShouldBe(first[0].Metadata.OrderBy(pair => pair.Key));
			fixture.ConsumeCalls.ShouldBe(2);
		}
		var retained = await fixture.Manager.ReprocessDeadLetterMessagesAsync([first[0]],
			new ReprocessOptions { RemoveFromDlq = false, RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		retained.SuccessCount.ShouldBe(1);
		(await fixture.Manager.GetDeadLetterMessagesAsync(10, CancellationToken.None)).Count.ShouldBe(2);
		fixture.ConsumeCalls.ShouldBe(2);
		var behindHole = await fixture.Manager.ReprocessDeadLetterMessagesAsync([first[1]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		behindHole.FailureCount.ShouldBe(1);
		(await fixture.Manager.GetDeadLetterMessagesAsync(10, CancellationToken.None)).Count.ShouldBe(2);
		fixture.ConsumeCalls.ShouldBe(2, "terminal work behind a hole still owns its record capacity");
		var complete = await fixture.Manager.ReprocessDeadLetterMessagesAsync([first[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		complete.SuccessCount.ShouldBe(1);
		(await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("12");
		fixture.ConsumeCalls.ShouldBe(3);
	}

	[Fact]
	public async Task ReserveMaximumRecordBytesBeforeFetchingMoreNativeWork()
	{
		using var fixture = new Fixture(new KafkaDeadLetterOptions
		{
			MaxTrackedRecords = 10, MaxRetainedBytes = 2048, MaxRetainedRecordBytes = 2048, ConsumeTimeout = TimeSpan.FromMilliseconds(1),
		}, Record(10), Record(11));
		var first = await fixture.Manager.GetDeadLetterMessagesAsync(10, CancellationToken.None);
		first.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("10");
		fixture.ConsumeCalls.ShouldBe(1, "one retained record leaves less than a full maximum-record reservation");
		var complete = await fixture.Manager.ReprocessDeadLetterMessagesAsync(first,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		complete.SuccessCount.ShouldBe(1);
		(await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("11");
		fixture.ConsumeCalls.ShouldBe(2);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseOversizeBodyOrEmptyValuedHeaderStateAndStillPermitRawPurge(bool emptyHeaders)
	{
		var oversized = Record(10);
		if (emptyHeaders)
		{
			for (var i = 0; i < 64; i++) oversized.Message.Headers.Add($"header-{i:D3}-with-a-long-owned-name", []);
		}
		else
		{
			oversized.Message.Value = new byte[2048];
		}
		using var fixture = new Fixture(new KafkaDeadLetterOptions
		{
			MaxTrackedRecords = 1, MaxRetainedBytes = 4096, MaxRetainedRecordBytes = 1024, ConsumeTimeout = TimeSpan.FromMilliseconds(1),
		}, oversized, Record(11));
		Should.Throw<InvalidOperationException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None));
		fixture.ConsumeCalls.ShouldBe(1);
		fixture.Commits.ShouldBeEmpty();
		Should.Throw<InvalidOperationException>(() => fixture.Reader.Peek(Topic, 1, CancellationToken.None));
		fixture.ConsumeCalls.ShouldBe(1, "the retained fault occupies the one record slot");
		(await fixture.Manager.PurgeAllTenantsDeadLetterQueueAsync(CancellationToken.None)).ShouldBe(2);
		fixture.Commits.Last().Offset.Value.ShouldBe(12);
		fixture.Published.ShouldBeEmpty();
	}

	[Fact]
	public async Task RetryAnEarnedCommitOnceWithoutRepeatingPublication()
	{
		using var fixture = new Fixture(Record(10));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		fixture.CommitAction = _ => throw new KafkaException(new Error(ErrorCode.Local_State, "injected commit refusal"));
		var failed = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		failed.FailureCount.ShouldBe(1);
		fixture.Published.ShouldBe(["body-0-10"]);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		fixture.UnsubscribeCalls.ShouldBe(0);
		fixture.CommitAction = null;
		(await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldBeEmpty();
		fixture.Commits.Count.ShouldBe(2);
		fixture.Commits[1].ShouldBe(fixture.Commits[0]);
		fixture.Published.ShouldBe(["body-0-10"]);
		fixture.UnsubscribeCalls.ShouldBe(0, "one successful immutable retry does not require tenure retirement");
		failed.SuccessCount.ShouldBe(0);
		fixture.Enqueue(Record(11));
		var next = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		next.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("11");
		(await fixture.Manager.ReprocessDeadLetterMessagesAsync(next,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).SuccessCount.ShouldBe(1);
	}

	[Fact]
	public async Task ConfirmOnlySuccessfulConstituentPartitionsOfAPartialCommit()
	{
		using var fixture = new Fixture(Record(10), Record(20, 1));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		fixture.CommitAction = positions => throw new TopicPartitionOffsetException(
			positions.Select(position => new TopicPartitionOffsetError(position,
				new Error(position.Partition.Value == 0 ? ErrorCode.NoError : ErrorCode.Local_State))).ToList());
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		result.SuccessCount.ShouldBe(1);
		result.FailureCount.ShouldBe(1);
		result.TotalCount.ShouldBe(2);
		result.Failures.ShouldHaveSingleItem().Message.ShouldBeSameAs(messages[1]);
		fixture.Published.ShouldBe(["body-0-10", "body-1-20"]);
		fixture.Commits.Count.ShouldBe(2);
		fixture.CommitAction = null;
		(await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None)).ShouldBeEmpty();
		fixture.Commits.Count.ShouldBe(3, "the confirmed constituent must be pruned even though its sibling failed");
		fixture.Commits[2].ShouldBe(new TopicPartitionOffset(Topic, new Partition(1), new Offset(21)));
		fixture.Published.Count.ShouldBe(2);
		result.SuccessCount.ShouldBe(1, "retry progress cannot mutate the original classification");
	}

	[Fact]
	public async Task RefuseAnUnrequestedSuccessfulOffsetInAPartialCommitResponse()
	{
		using var fixture = new Fixture(Record(10), Record(20, 1));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		fixture.CommitAction = _ => throw new TopicPartitionOffsetException(
			[new TopicPartitionOffsetError(new TopicPartitionOffset(Topic, new Partition(0), new Offset(999)), new Error(ErrorCode.NoError)),
			 new TopicPartitionOffsetError(new TopicPartitionOffset(Topic, new Partition(1), new Offset(21)), new Error(ErrorCode.Local_State))]);
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		result.SuccessCount.ShouldBe(0);
		result.FailureCount.ShouldBe(2);
		fixture.CommitAction = null;
		(await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None)).ShouldBeEmpty();
		fixture.Commits.Skip(2).OrderBy(position => position.Partition.Value).ShouldBe(
			[new TopicPartitionOffset(Topic, new Partition(0), new Offset(11)), new TopicPartitionOffset(Topic, new Partition(1), new Offset(21))]);
		fixture.Published.Count.ShouldBe(2);
	}

	[Fact]
	public async Task PreserveCallbackFailureWhenCleanupCommitAlsoFails()
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		var original = new InvalidOperationException("caller callback failure");
		fixture.CommitAction = _ => throw new KafkaException(new Error(ErrorCode.Local_State, "cleanup failure"));
		var call = fixture.Manager.ReprocessDeadLetterMessagesAsync(messages, new ReprocessOptions
		{
			RetryDelay = TimeSpan.Zero, MessageFilter = message => message == messages[0] ? true : throw original,
		}, CancellationToken.None);
		(await Should.ThrowAsync<InvalidOperationException>(call)).ShouldBeSameAs(original);
		fixture.Published.ShouldBe(["body-0-10"]);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		fixture.CommitAction = null;
	}

	[Fact]
	public async Task PreserveCancellationWhenCleanupCommitAlsoFails()
	{
		using var cancellation = new CancellationTokenSource();
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		fixture.BeforePublication = async body =>
		{
			if (body == "body-0-11")
			{
				await cancellation.CancelAsync();
				throw new OperationCanceledException(cancellation.Token);
			}
		};
		fixture.CommitAction = _ => throw new KafkaException(new Error(ErrorCode.Local_State, "cleanup failure"));
		var call = fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellation.Token);
		OperationCanceledException? observed = null;
		try { await call; }
		catch (OperationCanceledException exception) { observed = exception; }
		observed.ShouldNotBeNull();
		observed.CancellationToken.ShouldBe(cancellation.Token);
		call.IsCanceled.ShouldBeTrue();
		fixture.Published.ShouldBe(["body-0-10"]);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		fixture.CommitAction = null;
	}

	[Fact]
	public async Task RetainOnlyBoundedFaultCustodyWithoutKeepingTheNativeExceptionPayloadAlive()
	{
		using var fixture = new Fixture(new KafkaDeadLetterOptions
		{
			MaxTrackedRecords = 1, MaxRetainedBytes = 4096, MaxRetainedRecordBytes = 1024, ConsumeTimeout = TimeSpan.FromMilliseconds(1),
		});
		var payload = IssueLargeNativeFault(fixture);
		for (var i = 0; i < 3; i++)
		{
			GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
			GC.WaitForPendingFinalizers();
		}
		PayloadIsAlive(payload).ShouldBeFalse("bounded fault custody must not root the original exception's large ConsumerRecord array");
		(await fixture.Manager.PurgeAllTenantsDeadLetterQueueAsync(CancellationToken.None)).ShouldBe(1);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		GC.KeepAlive(fixture.Reader);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static WeakReference<byte[]> IssueLargeNativeFault(Fixture fixture)
	{
		var payload = new byte[8 * 1024 * 1024];
		var weak = new WeakReference<byte[]>(payload);
		var failure = new ConsumeException(new global::Confluent.Kafka.ConsumeResult<byte[], byte[]>
		{
			Topic = Topic, Partition = new Partition(0), Offset = new Offset(10),
			Message = new Message<byte[], byte[]> { Key = [0xff], Value = payload, Headers = [] },
		}, new Error(ErrorCode.Local_KeyDeserialization));
		// Only the one-shot queue captures this exception. It is empty before this helper returns;
		// the fake's persistent return delegate captures the queue, never the raw fault itself.
		fixture.Enqueue(() => throw failure);
		Should.Throw<ConsumeException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None)).ShouldBeSameAs(failure);
		fixture.Commits.ShouldBeEmpty();
		fixture.ClearNativeCallHistory();
		return weak;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool PayloadIsAlive(WeakReference<byte[]> payload) => payload.TryGetTarget(out _);

	[Theory]
	[InlineData("failed-release")]
	[InlineData("timed-out-release")]
	[InlineData("retiring-buffer")]
	public async Task RetireOnlyAfterASecondCommitFailureAndResumeFromFreshNativeCursor(string interruption)
	{
		using var fixture = new Fixture(new KafkaDeadLetterOptions
		{
			MaxTrackedRecords = 1, MaxRetainedBytes = 4096, MaxRetainedRecordBytes = 1024, ConsumeTimeout = TimeSpan.FromMilliseconds(25),
		}, Record(10));
		var old = (await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
		fixture.CommitAction = _ => throw new KafkaException(new Error(ErrorCode.Local_State, "commit unavailable"));
		(await fixture.Manager.ReprocessDeadLetterMessagesAsync([old],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).FailureCount.ShouldBe(1);
		fixture.Commits.Count.ShouldBe(1);
		fixture.UnsubscribeCalls.ShouldBe(0);
		fixture.UnsubscribeAction = interruption == "failed-release"
			? () => throw new KafkaException(new Error(ErrorCode.Local_Fail, "release unavailable"))
			: static () => { };
		if (interruption == "retiring-buffer")
		{
			fixture.Enqueue(Record(11));
			fixture.Enqueue(() => { fixture.RevokeAll(lost: false); return null; });
		}
		fixture.SubscribeAction = () => fixture.ReplaceNativeCursor(Record(10));
		IReadOnlyList<DeadLetterMessage>? fresh = null;
		if (interruption == "failed-release")
		{
			Should.Throw<KafkaException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None));
		}
		else if (interruption == "timed-out-release")
		{
			Should.Throw<TimeoutException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None))
				.Message.ShouldContain("still retiring");
		}
		else
		{
			fresh = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		}
		fixture.Commits.Count.ShouldBe(2, "exactly one immutable retry precedes retirement; callbacks never recursively commit");
		fixture.Commits[1].ShouldBe(fixture.Commits[0]);
		fixture.Published.ShouldBe(["body-0-10"]);
		fixture.CommitAction = null;
		if (fresh is null)
		{
			// A successful Unsubscribe return alone was insufficient; only this observed release opens rejoin.
			fixture.UnsubscribeAction = null;
			fixture.RevokeAll(lost: false);
			fresh = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		}
		fresh.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("10", "rejoin must use the fresh broker cursor, not retiring offset11");
		fixture.SubscribeCalls.ShouldBe(2);
		var stale = await fixture.Manager.ReprocessDeadLetterMessagesAsync([old],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		stale.FailureCount.ShouldBe(1);
		fixture.Commits.Count.ShouldBe(2);
		var completed = await fixture.Manager.ReprocessDeadLetterMessagesAsync(fresh,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		completed.SuccessCount.ShouldBe(1);
		fixture.Commits.Last().Offset.Value.ShouldBe(11);
		fixture.Published.ShouldBe(["body-0-10", "body-0-10", "body-0-10"], "only the three explicit requests may publish");
	}

	[Fact]
	public async Task NeverRetryAnEarnedPrefixAfterItsAssignmentWasInvalidated()
	{
		using var fixture = new Fixture(Record(10));
		var old = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		fixture.CommitAction = _ => throw new KafkaException(new Error(ErrorCode.Local_State));
		(await fixture.Manager.ReprocessDeadLetterMessagesAsync(old,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).FailureCount.ShouldBe(1);
		fixture.Revoke([new TopicPartition(Topic, 0)], lost: true);
		fixture.CommitAction = null;
		fixture.SubscribeAction = () => fixture.ReplaceNativeCursor(Record(10));
		var fresh = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		fixture.Commits.Count.ShouldBe(1, "generation loss invalidates even an already-earned retry request");
		fresh.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("10");
		(await fixture.Manager.ReprocessDeadLetterMessagesAsync(fresh,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).SuccessCount.ShouldBe(1);
		fixture.Commits.Count.ShouldBe(2);
	}

	[Fact]
	public async Task PreserveTheProducerFailureWhenErrorLoggingAndPrefixCommitAlsoFail()
	{
		using var fixture = new Fixture(Record(10), Record(11));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		var original = new InvalidOperationException("original publication failure");
		fixture.PublicationException = original;
		fixture.FailPublication = body => body == "body-0-11";
		fixture.ManagerLogger.ThrowOnError = true;
		fixture.CommitAction = _ => throw new KafkaException(new Error(ErrorCode.Local_State, "commit cleanup failure"));
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		fixture.ManagerLogger.ErrorAttempts.ShouldBe(1, "the enabled logger must actually throw at the failure-reporting boundary");
		result.SuccessCount.ShouldBe(0);
		result.FailureCount.ShouldBe(2);
		result.Failures.Single(failure => ReferenceEquals(failure.Message, messages[1])).Exception.ShouldBeSameAs(original);
		fixture.Published.ShouldBe(["body-0-10"]);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		fixture.CommitAction = null;
	}

	[Theory]
	[InlineData(ErrorCode.Local_KeyDeserialization)]
	[InlineData(ErrorCode.Local_ValueDeserialization)]
	public async Task BarLaterDeliveryAfterAnUnpositionedDecodeFaultUntilObservedRetirement(ErrorCode code)
	{
		using var fixture = new Fixture(new KafkaDeadLetterOptions { ConsumeTimeout = TimeSpan.FromMilliseconds(25) });
		var failure = new ConsumeException(new global::Confluent.Kafka.ConsumeResult<byte[], byte[]>
		{
			Topic = Topic, Partition = new Partition(0), Offset = Offset.Unset,
			Message = new Message<byte[], byte[]> { Key = [0xff], Value = [0xff], Headers = [] },
		}, new Error(code));
		fixture.Enqueue(() => throw failure);
		fixture.Enqueue(Record(11));
		Should.Throw<ConsumeException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None)).ShouldBeSameAs(failure);
		fixture.Commits.ShouldBeEmpty();
		fixture.UnsubscribeAction = static () => { };
		Should.Throw<TimeoutException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None))
			.Message.ShouldContain("still retiring");
		fixture.ConsumeCalls.ShouldBeGreaterThan(1, "the later native buffer must actually be observed during held retirement");
		fixture.UnsubscribeCalls.ShouldBe(1);
		fixture.Published.ShouldBeEmpty();
		fixture.Commits.ShouldBeEmpty("an unknown source hole cannot authorize a later checkpoint");

		fixture.RevokeAll(lost: true);
		fixture.UnsubscribeAction = null;
		fixture.SubscribeAction = () => fixture.ReplaceNativeCursor(Record(10));
		var replay = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		replay.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("10");
		fixture.SubscribeCalls.ShouldBe(2);
		(await fixture.Manager.ReprocessDeadLetterMessagesAsync(replay,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).SuccessCount.ShouldBe(1);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		fixture.Published.ShouldBe(["body-0-10"]);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task HonorTheInitialRemovalChoiceWhenACallbackMutatesTheOptions(bool initialRemove)
	{
		using var fixture = new Fixture(Record(10));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		var callbacks = 0;
		var options = new ReprocessOptions { RemoveFromDlq = initialRemove, RetryDelay = TimeSpan.Zero };
		options.MessageFilter = _ => { callbacks++; options.RemoveFromDlq = !initialRemove; return true; };
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages, options, CancellationToken.None);
		callbacks.ShouldBe(1);
		options.RemoveFromDlq.ShouldBe(!initialRemove);
		result.SuccessCount.ShouldBe(1);
		result.FailureCount.ShouldBe(0);
		fixture.Published.ShouldBe(["body-0-10"]);
		if (initialRemove) fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
		else fixture.Commits.ShouldBeEmpty("a callback cannot turn an explicit retention request into source removal");
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task AcceptTheExactAccountedRecordLimitAndRefuseOneAdditionalPayloadByte(int extraBytes)
	{
		const int maximum = 1024;
		// Pin the current internal accounting boundary:512 fixed bytes plus UTF-16 topic bytes.
		// Empty key/headers keep this a single M versus M+1 comparison, independent of header policy.
		var bodyLength = maximum - 512 - (2 * Topic.Length);
		var raw = Record(10);
		raw.Message.Key = string.Empty;
		raw.Message.Headers = [];
		raw.Message.Value = new byte[bodyLength + extraBytes];
		using var fixture = new Fixture(new KafkaDeadLetterOptions
		{
			MaxTrackedRecords = 1, MaxRetainedBytes = maximum, MaxRetainedRecordBytes = maximum, ConsumeTimeout = TimeSpan.FromMilliseconds(1),
		}, raw);
		if (extraBytes == 0)
		{
			var accepted = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
			accepted.ShouldHaveSingleItem().OriginalMessage.Body.Length.ShouldBe(bodyLength);
			raw.Message.Value[0] = 0x42;
			var replay = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
			replay.ShouldHaveSingleItem().OriginalMessage.Body.Span[0].ShouldBe((byte)0);
			(await fixture.Manager.ReprocessDeadLetterMessagesAsync(replay,
				new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).SuccessCount.ShouldBe(1);
		}
		else
		{
			Should.Throw<InvalidOperationException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None));
			fixture.Commits.ShouldBeEmpty();
			(await fixture.Manager.PurgeAllTenantsDeadLetterQueueAsync(CancellationToken.None)).ShouldBe(1);
			fixture.Published.ShouldBeEmpty();
		}
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
	}

	[Fact]
	public async Task RefuseAnUnrepresentableNextOffsetWithoutWrappingAndRecoverAtAFreshCursor()
	{
		using var fixture = new Fixture(Record(long.MaxValue));
		Should.Throw<InvalidOperationException>(() => fixture.Reader.Consume(Topic, 1, CancellationToken.None))
			.Message.ShouldContain("usable current-assignment position");
		fixture.Commits.ShouldBeEmpty();
		fixture.Published.ShouldBeEmpty();
		fixture.SubscribeAction = () => fixture.ReplaceNativeCursor(Record(10));
		var fresh = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		fresh.ShouldHaveSingleItem().Metadata["kafka_offset"].ShouldBe("10");
		fixture.SubscribeCalls.ShouldBe(2);
		(await fixture.Manager.ReprocessDeadLetterMessagesAsync(fresh,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None)).SuccessCount.ShouldBe(1);
		fixture.Commits.ShouldHaveSingleItem().Offset.Value.ShouldBe(11);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PermitCrossThreadReentryBeforeSubscriptionOrDisposalLoggingReturns(bool stopping)
	{
		await using var logger = new ReentrantReaderLogger(stopping);
		using var fixture = new Fixture(new KafkaDeadLetterOptions { ConsumeTimeout = TimeSpan.FromMilliseconds(1) }, logger, Record(10));
		logger.Read = () => fixture.Reader.Peek(Topic, 1, CancellationToken.None);
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(1, CancellationToken.None);
		messages.ShouldHaveSingleItem().OriginalMessage.Id.ShouldBe($"{Topic}:0:10");
		if (stopping) fixture.Dispose();
		await logger.DrainAsync();
		logger.Attempts.ShouldBe(1, "the enabled subscription/stopped logging path must actually execute");
		logger.CompletedWithinCallback.ShouldBeTrue("ILogger.Log must not hold the native operation gate while invoking user code");
	}

	private static KafkaRecord CancelAfterNativeRead(CancellationTokenSource cancellation, KafkaRecord record)
	{
		// Native Consume is synchronous; its return boundary is the cancellation fault seam.
		cancellation.Cancel();
		return record;
	}

	private static KafkaRecord Record(long offset, int partition = 0) => new()
	{
		Topic = Topic,
		Partition = new Partition(partition),
		Offset = new Offset(offset),
		Message = new Message<string, byte[]>
		{
			Key = $"key-{partition}-{offset}",
			Value = Encoding.UTF8.GetBytes($"body-{partition}-{offset}"),
			Headers = new Headers { { "dlq_original_topic", Encoding.UTF8.GetBytes("orders") } },
			Timestamp = new Timestamp(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
		},
	};

	private sealed class Fixture : IDisposable
	{
		private readonly Queue<Func<KafkaRecord?>> _polls = new();
		private readonly List<TopicPartition> _assignment = [];
		[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
			Justification = "Ownership transfers to Reader. Fixture.Dispose calls Manager.Dispose, then Reader.Dispose, then native.Dispose; this borrowed field only clears fake call history.")]
		private readonly IConsumer<string, byte[]> _native;

		internal Fixture(params KafkaRecord[] records)
			: this(new KafkaDeadLetterOptions { ConsumeTimeout = TimeSpan.FromMilliseconds(1) }, records)
		{
		}

		internal Fixture(KafkaDeadLetterOptions settings, params KafkaRecord[] records)
			: this(settings, NullLogger<KafkaDeadLetterConsumer>.Instance, records)
		{
		}

		internal Fixture(KafkaDeadLetterOptions settings, ILogger<KafkaDeadLetterConsumer> readerLogger, params KafkaRecord[] records)
		{
			var native = A.Fake<IConsumer<string, byte[]>>();
			_native = native;
			foreach (var record in records)
			{
				Enqueue(record);
			}
			A.CallTo<KafkaRecord?>(() => native.Consume(A<TimeSpan>._))
				.ReturnsLazily(() =>
				{
					ConsumeCalls++;
					return _polls.Count == 0 ? null : _polls.Dequeue()();
				});
			A.CallTo(() => native.Assignment).ReturnsLazily(() => [.. _assignment]);
			A.CallTo(() => native.Subscribe(A<string>._)).Invokes(() =>
			{
				SubscribeCalls++;
				Assign([new TopicPartition(Topic, 0), new TopicPartition(Topic, 1)]);
				SubscribeAction?.Invoke();
			});
			A.CallTo(() => native.Unsubscribe()).Invokes(() =>
			{
				UnsubscribeCalls++;
				if (UnsubscribeAction is not null)
				{
					UnsubscribeAction();
				}
				else
				{
					Revoke([.. _assignment], lost: false);
				}
			});
			A.CallTo(() => native.Commit(A<IEnumerable<TopicPartitionOffset>>._))
				.Invokes((IEnumerable<TopicPartitionOffset> positions) =>
				{
					var captured = positions.ToArray();
					Commits.AddRange(captured);
					CommitAction?.Invoke(captured);
				});
			var options = Microsoft.Extensions.Options.Options.Create(settings);
			Reader = new KafkaDeadLetterConsumer(native, options, readerLogger);
			var producer = A.Fake<IProducer<string, byte[]>>();
			A.CallTo(() => producer.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._))
				.ReturnsLazily(async (string topic, Message<string, byte[]> message, CancellationToken _) =>
				{
					var body = Encoding.UTF8.GetString(message.Value);
					if (BeforePublication is not null)
					{
						await BeforePublication(body);
					}
					if (FailPublication?.Invoke(body) == true)
					{
						throw PublicationException ?? new InvalidOperationException("injected publication refusal");
					}
					Published.Add(body);
					PublishedTopics.Add(topic);
					return new DeliveryResult<string, byte[]>
					{
						Topic = topic, Partition = new Partition(0), Offset = new Offset(Published.Count), Status = PersistenceStatus.Persisted,
					};
				});
			Manager = new KafkaDeadLetterQueueManager(
				new KafkaDeadLetterProducer(producer, options, NullLogger<KafkaDeadLetterProducer>.Instance), Reader, options,
				Microsoft.Extensions.Options.Options.Create(new KafkaOptions { Topic = "orders", BootstrapServers = "unit-only" }),
				Microsoft.Extensions.Options.Options.Create(new KafkaRetryOptions()), ManagerLogger);
		}

		internal KafkaDeadLetterQueueManager Manager { get; }
		internal KafkaDeadLetterConsumer Reader { get; }
		internal ErrorThrowingLogger<KafkaDeadLetterQueueManager> ManagerLogger { get; } = new();
		internal List<TopicPartitionOffset> Commits { get; } = [];
		internal List<string> Published { get; } = [];
		internal List<string> PublishedTopics { get; } = [];
		internal Func<string, bool>? FailPublication { get; set; }
		internal Exception? PublicationException { get; set; }
		internal Func<string, Task>? BeforePublication { get; set; }
		internal Action<IReadOnlyList<TopicPartitionOffset>>? CommitAction { get; set; }
		internal Action? UnsubscribeAction { get; set; }
		internal Action? SubscribeAction { get; set; }
		internal int ConsumeCalls { get; private set; }
		internal int UnsubscribeCalls { get; private set; }
		internal int SubscribeCalls { get; private set; }
		internal void ClearNativeCallHistory() => Fake.ClearRecordedCalls(_native);
		internal void ReplaceNativeCursor(params KafkaRecord[] records)
		{
			_polls.Clear();
			foreach (var record in records) Enqueue(record);
		}
		internal void RevokeAll(bool lost) => Revoke([.. _assignment], lost);
		internal void Enqueue(KafkaRecord record) => _polls.Enqueue(() => record);
		internal void Enqueue(Func<KafkaRecord?> poll) => _polls.Enqueue(poll);
		internal void Assign(IReadOnlyList<TopicPartition> partitions)
		{
			// The SDK calls the handler before installing the newly assigned partition set.
			Reader.OnPartitionsAssigned(partitions);
			foreach (var partition in partitions)
			{
				if (!_assignment.Contains(partition)) _assignment.Add(partition);
			}
		}
		internal void Revoke(IReadOnlyList<TopicPartition> partitions, bool lost)
		{
			// Retiring partitions remain visible while the SDK invokes its callback.
			Reader.OnPartitionsRevoked(partitions, lost);
			foreach (var partition in partitions) _assignment.Remove(partition);
		}
		public void Dispose() => Manager.Dispose();
	}

	private sealed class ReentrantReaderLogger(bool stopping) : ILogger<KafkaDeadLetterConsumer>, IAsyncDisposable
	{
		private readonly ManualResetEventSlim _completed = new();
		private readonly object _signalGate = new();
		private bool _signalClosed;
		private Task? _worker;
		private int _attempts;

		internal Func<IReadOnlyList<DeadLetterMessage>>? Read { get; set; }
		internal int Attempts => _attempts;
		internal bool CompletedWithinCallback { get; private set; }
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			var expected = stopping ? KafkaEventId.DlqConsumerStopped : KafkaEventId.DlqTopicSubscribed;
			if (eventId.Id != expected || Interlocked.Increment(ref _attempts) != 1) return;
			_worker = Task.Run(() =>
			{
				try
				{
					var read = Read ?? throw new InvalidOperationException("The callback was invoked before its fixture was ready.");
					if (stopping) Should.Throw<ObjectDisposedException>(() => read());
					else read().ShouldHaveSingleItem().OriginalMessage.Id.ShouldBe($"{Topic}:0:10");
				}
				finally
				{
					lock (_signalGate)
					{
						if (!_signalClosed) _completed.Set();
					}
				}
			}, CancellationToken.None);
			// Report outside ILogger: a production diagnostic guard may legitimately swallow logger errors.
			CompletedWithinCallback = _completed.Wait(TimeSpan.FromSeconds(10));
		}

		internal async Task DrainAsync()
		{
			if (_worker is not null) await _worker.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
		}

		public async ValueTask DisposeAsync()
		{
			try { await DrainAsync(); }
			finally
			{
				lock (_signalGate) _signalClosed = true;
				_completed.Dispose();
			}
		}
	}

	private sealed class ErrorThrowingLogger<T> : ILogger<T>
	{
		internal bool ThrowOnError { get; set; }
		internal int ErrorAttempts { get; private set; }
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (ThrowOnError && logLevel >= LogLevel.Error)
			{
				ErrorAttempts++;
				throw new InvalidOperationException("injected diagnostic failure");
			}
		}
	}
}
