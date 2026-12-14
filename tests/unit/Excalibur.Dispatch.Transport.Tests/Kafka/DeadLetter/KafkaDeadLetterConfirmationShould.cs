// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.DeadLetter;

/// <summary>Confirmation evidence must precede source settlement; the native producer is the fault seam.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterConfirmationShould
{
	private const string Topic = "orders";
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task ContinueContainerCleanupAfterOwnedNativeDisposalFails(bool asynchronous, bool loggingThrows)
	{
		var business = A.Fake<IProducer<string, byte[]>>();
		var owned = A.Fake<IProducer<string, byte[]>>();
		var failure = new InvalidOperationException("private native disposal failed");
		A.CallTo(() => owned.Dispose()).Throws(failure);
		var logger = new CleanupLogger(loggingThrows);
		var services = new ServiceCollection();
		services.AddSingleton<IProducer<string, byte[]>>(_ => business);
		services.AddSingleton(_ => KafkaDeadLetterProducerFactory.CreateOwned(
			Microsoft.Extensions.Options.Options.Create(new KafkaOptions { RequireTls = false }),
			Microsoft.Extensions.Options.Options.Create(new KafkaCloudEventOptions()),
			Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions()),
			logger, config => owned));
		await using var provider = services.BuildServiceProvider();

		// Actual DI capture order makes the private writer dispose first. A thrown cleanup failure
		// would prevent the container from reaching the independently owned business producer.
		provider.GetRequiredService<IProducer<string, byte[]>>().ShouldBeSameAs(business);
		var writer = provider.GetRequiredService<KafkaDeadLetterProducer>();
		Exception? teardownFailure = null;
		try
		{
			if (asynchronous)
			{
				await provider.DisposeAsync().AsTask().WaitAsync(Deadline, CancellationToken.None);
			}
			else
			{
				provider.Dispose();
			}
		}
		catch (Exception exception)
		{
			teardownFailure = exception;
		}

		// Repeating wrapper cleanup must neither retry the native failure nor repeat diagnostics.
		writer.Dispose();
		teardownFailure.ShouldBeNull("private cleanup and its diagnostics must not abort actual DI teardown");
		A.CallTo(() => owned.Dispose()).MustHaveHappenedOnceExactly();
		A.CallTo(() => business.Dispose()).MustHaveHappenedOnceExactly();
		logger.Attempts.ShouldBe(1, "an enabled logger must observe the actual native cleanup failure");
		logger.ObservedFailure.ShouldBeSameAs(failure);
	}

	[Theory]
	[InlineData(false, PersistenceStatus.NotPersisted)]
	[InlineData(false, PersistenceStatus.PossiblyPersisted)]
	[InlineData(false, PersistenceStatus.Persisted)]
	[InlineData(false, (PersistenceStatus)999)]
	[InlineData(true, PersistenceStatus.NotPersisted)]
	[InlineData(true, PersistenceStatus.PossiblyPersisted)]
	[InlineData(true, PersistenceStatus.Persisted)]
	[InlineData(true, (PersistenceStatus)999)]
	public async Task AcceptOnlyAnExplicitPersistedResultFromEitherWriter(bool reprocess, PersistenceStatus status)
	{
		using var fixture = new DlqFixture();
		fixture.Publish = (topic, _, _) => Task.FromResult(Delivered(topic, status));
		var operation = WriteAsync(fixture.Writer, reprocess, CancellationToken.None);
		if (status == PersistenceStatus.Persisted)
		{
			(await operation).ShouldBe($"{(reprocess ? Topic : Topic + ".dead-letter")}:0:42");
		}
		else
		{
			var refused = await CaptureAsync(operation);
			refused.ShouldNotBeNull("a completed native task is not a confirmed copy");
			KafkaPoisonRecordRouter.IsPermanent(refused).ShouldBeFalse("unknown acknowledgement cannot authorize permanent discard");
		}
		fixture.Attempts.ShouldHaveSingleItem().Body.ShouldBe("payload");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveTheActualNativeFailureFromEitherWriter(bool reprocess)
	{
		using var fixture = new DlqFixture();
		var failure = NativeFailure(ErrorCode.TopicAuthorizationFailed);
		fixture.Publish = (_, _, _) => Task.FromException<DeliveryResult<string, byte[]>>(failure);
		(await CaptureAsync(WriteAsync(fixture.Writer, reprocess, CancellationToken.None))).ShouldBeSameAs(failure);
		fixture.Attempts.Count.ShouldBe(1);
	}

	[Theory]
	[InlineData(ErrorCode.MsgSizeTooLarge)]
	[InlineData(ErrorCode.TopicAuthorizationFailed)]
	public async Task PreserveTheNativeFailureAndItsClassificationWhenFailureLoggingThrows(ErrorCode code)
	{
		var logger = new ThrowingLogger();
		using var fixture = new DlqFixture(logger);
		var failure = NativeFailure(code);
		fixture.Publish = (_, _, _) => Task.FromException<DeliveryResult<string, byte[]>>(failure);
		var observed = await CaptureAsync(fixture.Manager.MoveToDeadLetterAsync(
			new TransportMessage { Id = "original", Body = new byte[] { 1 } }, "failure", null, CancellationToken.None));
		logger.Attempts.ShouldBe(1, "the failing diagnostic must actually execute");
		observed.ShouldBeSameAs(failure);
		KafkaPoisonRecordRouter.IsPermanent(observed).ShouldBe(code == ErrorCode.MsgSizeTooLarge);
		fixture.Attempts.Count.ShouldBe(1);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveNativeCancellationAndItsRequestedTokenFromEitherWriter(bool reprocess)
	{
		using var fixture = new DlqFixture();
		using var canceled = new CancellationTokenSource();
		await canceled.CancelAsync();
		CancellationToken observed = default;
		fixture.Publish = (_, _, token) =>
		{
			observed = token;
			return Task.FromCanceled<DeliveryResult<string, byte[]>>(token);
		};
		var operation = WriteAsync(fixture.Writer, reprocess, canceled.Token);
		var failure = await CaptureAsync(operation);
		failure.ShouldBeAssignableTo<OperationCanceledException>().CancellationToken.ShouldBe(canceled.Token);
		operation.IsCanceled.ShouldBeTrue();
		observed.ShouldBe(canceled.Token);
		fixture.Attempts.Count.ShouldBe(1);
	}

	[Theory]
	[InlineData(PersistenceStatus.NotPersisted)]
	[InlineData(PersistenceStatus.PossiblyPersisted)]
	public async Task KeepAnUnconfirmedEarlierCopyOwedThenCloseOnlyItsHole(PersistenceStatus status)
	{
		using var fixture = new DlqFixture(DlqRecord(10), DlqRecord(11));
		fixture.Publish = (topic, message, _) => Task.FromResult(Delivered(topic,
			Encoding.UTF8.GetString(message.Value) == "body-10" ? status : PersistenceStatus.Persisted));
		var messages = await fixture.Manager.GetDeadLetterMessagesAsync(2, CancellationToken.None);
		messages.Count.ShouldBe(2);
		var result = await fixture.Manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);

		fixture.Attempts.Select(attempt => attempt.Body).ShouldBe(["body-10", "body-11"]);
		fixture.Commits.ShouldBeEmpty("a confirmed later copy cannot cross an unconfirmed earlier one");
		result.SuccessCount.ShouldBe(0);
		result.FailureCount.ShouldBe(2, "later publication exists but its source removal is also unconfirmed");
		fixture.Publish = (topic, _, _) => Task.FromResult(Delivered(topic, PersistenceStatus.Persisted));
		var completed = await fixture.Manager.ReprocessDeadLetterMessagesAsync([messages[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, CancellationToken.None);
		completed.SuccessCount.ShouldBe(1);
		completed.FailureCount.ShouldBe(0);
		fixture.Commits.Last().Offset.Value.ShouldBe(12);
		fixture.Attempts.Select(attempt => attempt.Body).ShouldBe(["body-10", "body-11", "body-10"],
			"this request retries only the hole, not the already published later record");
		result.SuccessCount.ShouldBe(0);
	}

	[Theory]
	[InlineData(false, PersistenceStatus.NotPersisted)]
	[InlineData(false, PersistenceStatus.PossiblyPersisted)]
	[InlineData(true, PersistenceStatus.NotPersisted)]
	[InlineData(true, PersistenceStatus.PossiblyPersisted)]
	public async Task ReceiverKeepsRejectedOrPoisonRecordsUntilAConfirmedRetry(bool poison, PersistenceStatus status)
	{
		using var fixture = new DlqFixture();
		await using var source = new SourceHarness(fixture.Manager, poison);
		fixture.Publish = (topic, _, _) => Task.FromResult(Delivered(topic, status));
		var receiver = source.Receiver();
		if (poison)
		{
			(await CaptureAsync(receiver.ReceiveAsync(1, CancellationToken.None))).ShouldNotBeNull();
		}
		else
		{
			var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
			message.DeliveryId.ShouldNotBeNullOrWhiteSpace("the receiver receipt identifier is opaque");
			message.MessageId.ShouldBe("orders:0:10");
			message.ProviderData["kafka.topic"].ShouldBe(Topic);
			message.ProviderData["kafka.partition"].ShouldBe(0);
			message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey].ShouldBe(10L);
			message.PartitionKey.ShouldBe("identity-10");
			message.Body.ToArray().ShouldBe(Encoding.UTF8.GetBytes("ok"));
			(await CaptureAsync(receiver.RejectAsync(message, "rejected", false, CancellationToken.None)))
				.ShouldBeOfType<TransportSettlementException>();
			source.AssertOwed();
			fixture.Publish = (topic, _, _) => Task.FromResult(Delivered(topic, PersistenceStatus.Persisted));
			await receiver.RejectAsync(message, "retry", false, CancellationToken.None);
		}
		if (poison)
		{
			source.AssertOwed();
			fixture.Publish = (topic, _, _) => Task.FromResult(Delivered(topic, PersistenceStatus.Persisted));
			(await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldBeEmpty();
		}
		source.AssertSettled();
		fixture.Attempts.Count.ShouldBe(2);
		fixture.Attempts.Select(attempt => attempt.Body).Distinct().Count().ShouldBe(1);
	}

	[Theory]
	[InlineData(false, PersistenceStatus.NotPersisted)]
	[InlineData(false, PersistenceStatus.PossiblyPersisted)]
	[InlineData(true, PersistenceStatus.NotPersisted)]
	[InlineData(true, PersistenceStatus.PossiblyPersisted)]
	public async Task SubscriberReplaysTheSameRejectedOrPoisonRecordBeforeCommitting(bool poison, PersistenceStatus status)
	{
		using var fixture = new DlqFixture();
		await using var source = new SourceHarness(fixture.Manager, poison);
		var positionsAtCopy = new List<long?>();
		fixture.Publish = (topic, _, _) =>
		{
			positionsAtCopy.Add(source.Position());
			return Task.FromResult(Delivered(topic, positionsAtCopy.Count == 1 ? status : PersistenceStatus.Persisted));
		};
		await source.RunSubscriberAsync();
		positionsAtCopy.Count.ShouldBe(2, "the first unconfirmed attempt must cause an actual same-record retry");
		positionsAtCopy.ShouldAllBe(position => position == null || position <= 10);
		source.AssertSettled();
		if (poison) source.DeliveredIds.ShouldBeEmpty();
		else source.DeliveredIds.ShouldBe(["orders:0:10", "orders:0:10"]);
		fixture.Attempts.Select(attempt => attempt.Body).Distinct().Count().ShouldBe(1);
	}

	[Theory]
	[InlineData("not-persisted")]
	[InlineData("possibly-persisted")]
	[InlineData("transient")]
	[InlineData("canceled")]
	[InlineData("permanent")]
	[InlineData("persisted")]
	public async Task ReceiverDistinguishesAnUnconfirmedTombstoneFromAnExplicitSizeDiscard(string outcome)
	{
		using var fixture = new DlqFixture();
		await using var source = new SourceHarness(fixture.Manager, poison: true);
		using var canceled = new CancellationTokenSource();
		await canceled.CancelAsync();
		var transient = NativeFailure(ErrorCode.TopicAuthorizationFailed);
		fixture.Publish = (topic, message, _) => message.Value.Length != 0
			? Task.FromException<DeliveryResult<string, byte[]>>(NativeFailure(ErrorCode.MsgSizeTooLarge))
			: TombstoneResult(topic, outcome, transient, canceled.Token);
		var receiver = source.Receiver();
		var operation = receiver.ReceiveAsync(1, CancellationToken.None);
		var failure = await CaptureAsync(operation);
		fixture.Attempts.Count.ShouldBe(2, "the full copy must first be genuinely size-refused");
		fixture.Attempts[0].Body.Length.ShouldBeGreaterThan(0);
		fixture.Attempts[1].Body.ShouldBeEmpty();
		if (outcome is "permanent" or "persisted")
		{
			failure.ShouldBeNull();
			source.AssertSettled();
			return;
		}
		failure.ShouldNotBeNull("an uncertain tombstone is not the deliberate double-size-refusal policy");
		if (outcome == "transient") failure.ShouldBeSameAs(transient);
		if (outcome == "canceled")
		{
			failure.ShouldBeAssignableTo<OperationCanceledException>().CancellationToken.ShouldBe(canceled.Token);
			operation.IsCanceled.ShouldBeTrue();
		}
		source.AssertOwed();
		fixture.Publish = (topic, message, _) => message.Value.Length != 0
			? Task.FromException<DeliveryResult<string, byte[]>>(NativeFailure(ErrorCode.MsgSizeTooLarge))
			: Task.FromResult(Delivered(topic, PersistenceStatus.Persisted));
		(await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldBeEmpty();
		source.AssertSettled();
		fixture.Attempts.Count.ShouldBe(4);
	}

	[Theory]
	[InlineData("not-persisted")]
	[InlineData("possibly-persisted")]
	[InlineData("transient")]
	[InlineData("permanent")]
	[InlineData("persisted")]
	public async Task SubscriberRequiresAConfirmedTombstoneOrItsOwnPermanentSizeRefusal(string outcome)
	{
		using var fixture = new DlqFixture();
		await using var source = new SourceHarness(fixture.Manager, poison: true);
		var tombstonePositions = new List<long?>();
		fixture.Publish = (topic, message, _) =>
		{
			if (message.Value.Length != 0)
				return Task.FromException<DeliveryResult<string, byte[]>>(NativeFailure(ErrorCode.MsgSizeTooLarge));
			tombstonePositions.Add(source.Position());
			return TombstoneResult(topic, tombstonePositions.Count == 1 ? outcome : "persisted",
				NativeFailure(ErrorCode.TopicAuthorizationFailed), CancellationToken.None);
		};
		await source.RunSubscriberAsync();
		var expectedCopies = outcome is "permanent" or "persisted" ? 2 : 4;
		fixture.Attempts.Count.ShouldBe(expectedCopies);
		tombstonePositions.ShouldAllBe(position => position == null || position <= 10);
		source.DeliveredIds.ShouldBeEmpty("a poison record must never reach the user handler");
		source.AssertSettled();
	}

	private static Task<DeliveryResult<string, byte[]>> TombstoneResult(string topic, string outcome, Exception transient, CancellationToken canceled) =>
		outcome switch
		{
			"not-persisted" => Task.FromResult(Delivered(topic, PersistenceStatus.NotPersisted)),
			"possibly-persisted" => Task.FromResult(Delivered(topic, PersistenceStatus.PossiblyPersisted)),
			"transient" => Task.FromException<DeliveryResult<string, byte[]>>(transient),
			"canceled" => Task.FromCanceled<DeliveryResult<string, byte[]>>(canceled),
			"permanent" => Task.FromException<DeliveryResult<string, byte[]>>(NativeFailure(ErrorCode.MsgSizeTooLarge)),
			"persisted" => Task.FromResult(Delivered(topic, PersistenceStatus.Persisted)),
			_ => throw new ArgumentOutOfRangeException(nameof(outcome)),
		};

	private static Task<string> WriteAsync(KafkaDeadLetterProducer writer, bool reprocess, CancellationToken cancellationToken)
	{
		var message = new TransportMessage { Id = "input", Body = Encoding.UTF8.GetBytes("payload") };
		return reprocess ? writer.ProduceToOriginalTopicAsync(message, Topic, cancellationToken)
			: writer.ProduceAsync(message, Topic, "failed", 1, cancellationToken);
	}

	private static async Task<Exception?> CaptureAsync(Task task)
	{
		try { await task.WaitAsync(Deadline, CancellationToken.None); return null; }
		catch (Exception exception) when (exception is not TimeoutException) { return exception; }
	}

	private static DeliveryResult<string, byte[]> Delivered(string topic, PersistenceStatus status) => new()
	{
		Topic = topic, Partition = new Partition(0), Offset = new Offset(42), Status = status,
	};

	private static ProduceException<string, byte[]> NativeFailure(ErrorCode code) =>
		new(new Error(code, "injected native refusal"), new DeliveryResult<string, byte[]>());

	private static KafkaRecord DlqRecord(long offset) => new()
	{
		Topic = Topic + ".dead-letter", Partition = new Partition(0), Offset = new Offset(offset),
		Message = new Message<string, byte[]>
		{
			Key = "key", Value = Encoding.UTF8.GetBytes($"body-{offset}"),
			Headers = new Headers { { "dlq_original_topic", Encoding.UTF8.GetBytes(Topic) } },
		},
	};

	private sealed class DlqFixture : IDisposable
	{
		internal DlqFixture(params KafkaRecord[] records) : this(NullLogger<KafkaDeadLetterQueueManager>.Instance, records)
		{
		}

		internal DlqFixture(ILogger<KafkaDeadLetterQueueManager> logger, params KafkaRecord[] records)
		{
			var nativeReader = A.Fake<IConsumer<string, byte[]>>();
			var pending = new Queue<KafkaRecord>(records);
			var assignment = new List<TopicPartition>();
			A.CallTo<KafkaRecord?>(() => nativeReader.Consume(A<TimeSpan>._))
				.ReturnsLazily(() => pending.TryDequeue(out var record) ? record : null);
			A.CallTo(() => nativeReader.Assignment).ReturnsLazily(() => [.. assignment]);
			var options = Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions { ConsumeTimeout = TimeSpan.FromMilliseconds(1) });
			var reader = new KafkaDeadLetterConsumer(nativeReader, options, NullLogger<KafkaDeadLetterConsumer>.Instance);
			A.CallTo(() => nativeReader.Subscribe(A<string>._)).Invokes(() =>
			{
				var partition = new TopicPartition(Topic + ".dead-letter", new Partition(0));
				reader.OnPartitionsAssigned([partition]);
				assignment.Add(partition);
			});
			A.CallTo(() => nativeReader.Commit(A<IEnumerable<TopicPartitionOffset>>._))
				.Invokes((IEnumerable<TopicPartitionOffset> offsets) => Commits.AddRange(offsets));
			NativeProducer = A.Fake<IProducer<string, byte[]>>();
			A.CallTo(() => NativeProducer.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._))
				.ReturnsLazily((string topic, Message<string, byte[]> message, CancellationToken token) =>
				{
					Attempts.Add((topic, Encoding.UTF8.GetString(message.Value)));
					return Publish(topic, message, token);
				});
			Writer = new KafkaDeadLetterProducer(NativeProducer, options, NullLogger<KafkaDeadLetterProducer>.Instance);
			Manager = new KafkaDeadLetterQueueManager(Writer, reader, options,
				Microsoft.Extensions.Options.Options.Create(new KafkaOptions { Topic = Topic, BootstrapServers = "unit-only" }),
				Microsoft.Extensions.Options.Options.Create(new KafkaRetryOptions()), logger);
		}

		internal IProducer<string, byte[]> NativeProducer { get; }
		internal KafkaDeadLetterProducer Writer { get; }
		internal KafkaDeadLetterQueueManager Manager { get; }
		internal List<(string Topic, string Body)> Attempts { get; } = [];
		internal List<TopicPartitionOffset> Commits { get; } = [];
		internal Func<string, Message<string, byte[]>, CancellationToken, Task<DeliveryResult<string, byte[]>>> Publish { get; set; } =
			static (topic, _, _) => Task.FromResult(Delivered(topic, PersistenceStatus.Persisted));

		public void Dispose()
		{
			Manager.Dispose();
			// The explicitly supplied native producer is borrowed by the wrapper and owned by this fixture.
			if ((object)Writer is IDisposable disposable) disposable.Dispose();
			NativeProducer.Dispose();
		}
	}

	private sealed class SourceHarness : IAsyncDisposable
	{
		private readonly IConsumer<string, byte[]> _native = A.Fake<IConsumer<string, byte[]>>();
		private readonly KafkaPartitionProgress _progress = new();
		private readonly KafkaPoisonRecordRouter _router;
		private readonly CancellationTokenSource _stop = new(Deadline);
		private readonly TopicPartition _partition = new(Topic, new Partition(0));
		private KafkaTransportReceiver? _receiver;
		private KafkaTransportSubscriber? _subscriber;

		internal SourceHarness(IDeadLetterQueueManager manager, bool poison)
		{
			var record = new KafkaRecord
			{
				Topic = Topic, Partition = new Partition(0), Offset = new Offset(10),
				Message = new Message<string, byte[]> { Key = "identity-10", Value = Encoding.UTF8.GetBytes(poison ? "oversize" : "ok") },
			};
			var pending = true;
			A.CallTo<KafkaRecord?>(() => _native.Consume(A<TimeSpan>._)).ReturnsLazily(() =>
			{
				if (!pending) return null;
				pending = false;
				return record;
			});
			A.CallTo(() => _native.Seek(A<TopicPartitionOffset>._)).Invokes((TopicPartitionOffset offset) =>
			{
				offset.TopicPartition.ShouldBe(_partition);
				offset.Offset.Value.ShouldBe(10);
				pending = true;
			});
			A.CallTo(() => _native.Commit(A<IEnumerable<TopicPartitionOffset>>._)).Invokes((IEnumerable<TopicPartitionOffset> offsets) =>
			{
				Commits.AddRange(offsets.Select(offset => offset.Offset.Value));
				if (Commits.Contains(11)) _stop.Cancel();
			});
			_progress.OnPartitionsAssigned([_partition]);
			_router = new KafkaPoisonRecordRouter(manager, null, Topic, NullLogger.Instance);
		}

		internal List<long> Commits { get; } = [];
		internal List<string> DeliveredIds { get; } = [];
		internal long? Position() => _progress.TryGetPosition(_partition, out var position) ? position : null;
		internal KafkaTransportReceiver Receiver() => _receiver ??=
			new KafkaTransportReceiver(_native, Topic, NullLogger<KafkaTransportReceiver>.Instance, 4, false, _progress, _router);

		internal async Task RunSubscriberAsync()
		{
			_subscriber = new KafkaTransportSubscriber(_native, Topic, NullLogger<KafkaTransportSubscriber>.Instance, 4, false, _progress, _router);
			await _subscriber.SubscribeAsync((message, _) =>
			{
				DeliveredIds.Add(message.DeliveryId);
				return Task.FromResult(MessageAction.Reject);
			}, _stop.Token).WaitAsync(Deadline, CancellationToken.None);
			Commits.ShouldContain(11L, "the bounded subscription must stop after confirmed progress, not merely its deadline");
		}

		internal void AssertOwed()
		{
			Commits.ShouldBeEmpty();
			var position = Position();
			(position is null || position <= 10).ShouldBeTrue();
		}

		internal void AssertSettled()
		{
			Position().ShouldBe(11);
			Commits.ShouldContain(11L);
		}

		public async ValueTask DisposeAsync()
		{
			await _stop.CancelAsync();
			if (_receiver is not null) await _receiver.DisposeAsync();
			if (_subscriber is not null) await _subscriber.DisposeAsync();
			// The receiver borrows its native client; the direct subscriber constructor owns its client.
			if (_subscriber is null) _native.Dispose();
			_stop.Dispose();
		}
	}

	private sealed class CleanupLogger(bool throws) : ILogger<KafkaDeadLetterProducer>
	{
		internal int Attempts { get; private set; }
		internal Exception? ObservedFailure { get; private set; }
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			Attempts++;
			ObservedFailure = exception;
			if (throws) throw new InvalidOperationException("injected cleanup diagnostic failure");
		}
	}

	private sealed class ThrowingLogger : ILogger<KafkaDeadLetterQueueManager>
	{
		internal int Attempts { get; private set; }
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			Attempts++;
			throw new InvalidOperationException("injected diagnostic failure");
		}
	}
}
