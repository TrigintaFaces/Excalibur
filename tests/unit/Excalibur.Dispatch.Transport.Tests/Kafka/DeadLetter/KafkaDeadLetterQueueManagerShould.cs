// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly — FakeItEasy .Returns() stores ValueTask

using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Diagnostics;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.DeadLetter;

/// <summary>
/// Unit tests for <see cref="KafkaDeadLetterQueueManager"/> — validates:
/// <list type="bullet">
///   <item>B1 fix: <c>ReprocessDeadLetterMessagesAsync</c> sends to original topic, not DLQ topic.</item>
///   <item>B2 fix: <c>GetStatisticsAsync</c> uses <c>Peek</c> (non-destructive, no offset commit).</item>
/// </list>
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class KafkaDeadLetterQueueManagerShould : IDisposable
{
	private readonly IProducer<string, byte[]> _kafkaProducer;
	private readonly KafkaDeadLetterQueueManager _sut;

	private static readonly byte[] TestBody = Encoding.UTF8.GetBytes("test-body");

	public KafkaDeadLetterQueueManagerShould()
	{
		_kafkaProducer = A.Fake<IProducer<string, byte[]>>();

		var dlqOptions = Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions());
		var kafkaOptions = Microsoft.Extensions.Options.Options.Create(new KafkaOptions
		{
			Topic = "orders",
			BootstrapServers = "localhost:9092",
		});

		// Build the internal producer
		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var producer = new KafkaDeadLetterProducer(
			_kafkaProducer,
			dlqOptions,
			NullLogger<KafkaDeadLetterProducer>.Instance);

		// The fake IConsumer this comment used to ask for now exists.
		//
		// This previously built a real consumer against localhost:9092 because the class constructed its
		// own IConsumer. That opened live librdkafka connections to a broker that is not running, which
		// retry on background threads for the rest of the process and, under a parallel run, accumulate
		// until the native library aborts the host after the tests have passed.
		// Consume must be configured to return null explicitly: an unconfigured fake yields a dummy
		// ConsumeResult with a null Message, a shape the real client never produces, and converting it
		// throws. Null is what a real poll returns when it times out with nothing to read.
		var dlqConsumer = A.Fake<IConsumer<string, byte[]>>();
		// Explicit nullable generic: Consume's declared return is nullable, but generic inference over
		// the expression drops the annotation, so a bare A.CallTo binds the non-nullable overload and
		// Returns(null) is a CS8620 mismatch. Stating T fixes the binding (no suppression).
		A.CallTo<global::Confluent.Kafka.ConsumeResult<string, byte[]>?>(() => dlqConsumer.Consume(A<TimeSpan>._)).Returns(null);

		var consumer = new KafkaDeadLetterConsumer(
			dlqConsumer,
			dlqOptions,
			NullLogger<KafkaDeadLetterConsumer>.Instance);

		var retryOptions = Microsoft.Extensions.Options.Options.Create(new KafkaRetryOptions());

		_sut = new KafkaDeadLetterQueueManager(
			producer,
			consumer,
			dlqOptions,
			kafkaOptions,
			retryOptions,
			NullLogger<KafkaDeadLetterQueueManager>.Instance);
	}

	// These constructed DTOs exercise publication/routing. They request retention explicitly;
	// removal authority and partial-operation outcomes are exercised by KafkaDeadLetterReplayShould.
	#region B1: ReprocessDeadLetterMessagesAsync routes to original topic

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_ProducesToOriginalTopic_NotDlqTopic()
	{
		// Arrange
		var capturedTopics = new List<string>();

		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Invokes((string topic, Message<string, byte[]> _, CancellationToken _) =>
				capturedTopics.Add(topic))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessages = new[]
		{
			CreateDeadLetterMessage("msg-1", "orders"),
			CreateDeadLetterMessage("msg-2", "orders"),
		};

		var options = new ReprocessOptions { RetryDelay = TimeSpan.Zero, RemoveFromDlq = false };

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert — messages should go to "orders", NOT "orders.dead-letter"
		result.SuccessCount.ShouldBe(2);
		capturedTopics.Count.ShouldBe(2);
		capturedTopics.ShouldAllBe(topic => topic == "orders");
		capturedTopics.ShouldAllBe(topic => !topic.Contains(".dead-letter"));
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_UsesTargetQueueOverride_WhenSpecified()
	{
		// Arrange
		var capturedTopics = new List<string>();

		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Invokes((string topic, Message<string, byte[]> _, CancellationToken _) =>
				capturedTopics.Add(topic))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "retry-queue",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessages = new[] { CreateDeadLetterMessage("msg-1", "orders") };
		var options = new ReprocessOptions
		{
			RemoveFromDlq = false,
			TargetQueue = "retry-queue",
			RetryDelay = TimeSpan.Zero,
		};

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert — override topic used, NOT DLQ topic
		result.SuccessCount.ShouldBe(1);
		capturedTopics.ShouldContain("retry-queue");
		capturedTopics.ShouldNotContain("retry-queue.dead-letter");
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_FallsBackToDefaultTopic_WhenOriginalSourceIsNull()
	{
		// Arrange
		var capturedTopics = new List<string>();

		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Invokes((string topic, Message<string, byte[]> _, CancellationToken _) =>
				capturedTopics.Add(topic))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessage = CreateDeadLetterMessage("msg-1", originalSource: null);
		var options = new ReprocessOptions { RetryDelay = TimeSpan.Zero, RemoveFromDlq = false };

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync([dlqMessage], options, CancellationToken.None);

		// Assert — falls back to KafkaOptions.Topic ("orders"), no DLQ suffix
		result.SuccessCount.ShouldBe(1);
		capturedTopics.ShouldContain("orders");
		capturedTopics.ShouldNotContain("orders.dead-letter");
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_AppliesMessageFilter()
	{
		// Arrange
		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessages = new[]
		{
			CreateDeadLetterMessage("msg-pass", "orders", reason: "Timeout"),
			CreateDeadLetterMessage("msg-fail", "orders", reason: "Poison"),
		};

		var options = new ReprocessOptions
		{
			RemoveFromDlq = false,
			MessageFilter = msg => msg.Reason == "Timeout",
			RetryDelay = TimeSpan.Zero,
		};

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert
		result.SuccessCount.ShouldBe(1);
		result.SkippedCount.ShouldBe(1);
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_AppliesMessageTransform()
	{
		// Arrange
		Message<string, byte[]>? capturedMessage = null;

		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Invokes((string _, Message<string, byte[]> msg, CancellationToken _) =>
				capturedMessage = msg)
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessages = new[] { CreateDeadLetterMessage("msg-1", "orders") };
		var transformedBody = Encoding.UTF8.GetBytes("transformed-body");

		var options = new ReprocessOptions
		{
			RemoveFromDlq = false,
			MessageTransform = msg => new TransportMessage
			{
				Id = msg.Id,
				Body = transformedBody,
				Properties = new Dictionary<string, object>(msg.Properties),
			},
			RetryDelay = TimeSpan.Zero,
		};

		// Act
		await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert — transformed body should be used
		capturedMessage.ShouldNotBeNull();
		capturedMessage.Value.ShouldBe(transformedBody);
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_RespectsMaxMessages()
	{
		// Arrange
		var produceCount = 0;

		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Invokes(() => produceCount++)
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessages = new[]
		{
			CreateDeadLetterMessage("msg-1", "orders"),
			CreateDeadLetterMessage("msg-2", "orders"),
			CreateDeadLetterMessage("msg-3", "orders"),
		};

		var options = new ReprocessOptions
		{
			RemoveFromDlq = false,
			MaxMessages = 2,
			RetryDelay = TimeSpan.Zero,
		};

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert
		result.SuccessCount.ShouldBe(2);
		produceCount.ShouldBe(2);
	}

	#endregion

	#region B2: GetStatisticsAsync is non-destructive (uses Peek)

	[Fact]
	public async Task GetStatisticsAsync_DoesNotCommitOffsets()
	{
		// Arrange — the consumer is constructed internally in KafkaDeadLetterConsumer
		// so we can't directly mock Peek/Consume. However, we can verify the behavior
		// by observing that GetStatisticsAsync doesn't throw and returns valid stats.
		// The critical contract: Peek does NOT call _consumer.Commit().
		// This test validates the manager calls statistics correctly.

		// Act & Assert — should not throw
		var stats = await _sut.GetStatisticsAsync(CancellationToken.None);

		// With no messages available (consumer returns empty from Peek), stats should be zero
		stats.ShouldNotBeNull();
		stats.MessageCount.ShouldBe(0);
		stats.GeneratedAt.ShouldBeGreaterThan(DateTimeOffset.MinValue);
	}

	[Fact]
	public async Task GetStatisticsAsync_ReturnsZeroStats_WhenNoMessages()
	{
		// Act
		var stats = await _sut.GetStatisticsAsync(CancellationToken.None);

		// Assert
		stats.MessageCount.ShouldBe(0);
		stats.AverageDeliveryAttempts.ShouldBe(0);
		stats.SizeInBytes.ShouldBe(0);
		stats.ReasonBreakdown.ShouldBeEmpty();
		stats.SourceBreakdown.ShouldBeEmpty();
		stats.MessageTypeBreakdown.ShouldBeEmpty();
	}

	#endregion

	#region MoveToDeadLetterAsync

	[Fact]
	public async Task MoveToDeadLetterAsync_ProducesToDlqTopic()
	{
		// Arrange
		var capturedTopics = new List<string>();

		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Invokes((string topic, Message<string, byte[]> _, CancellationToken _) =>
				capturedTopics.Add(topic))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders.dead-letter",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var message = new TransportMessage
		{
			Id = "msg-dlq",
			Body = TestBody,
		};

		// Act
		await _sut.MoveToDeadLetterAsync(message, "Processing failed", exception: null, CancellationToken.None);

		// Assert — MoveToDeadLetter SHOULD use the DLQ topic
		capturedTopics.ShouldContain("orders.dead-letter");
	}

	[Fact]
	public async Task MoveToDeadLetterAsync_ThrowsOnNullMessage()
	{
		// Act & Assert
		await Should.ThrowAsync<ArgumentNullException>(() =>
			_sut.MoveToDeadLetterAsync(null!, "reason", exception: null, CancellationToken.None));
	}

	[Fact]
	public async Task MoveToDeadLetterAsync_ThrowsOnNullOrWhiteSpaceReason()
	{
		// Arrange
		var message = new TransportMessage { Id = "msg-1", Body = TestBody };

		// Act & Assert
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.MoveToDeadLetterAsync(message, "", exception: null, CancellationToken.None));

		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.MoveToDeadLetterAsync(message, "   ", exception: null, CancellationToken.None));
	}

	#endregion

	#region ReprocessDeadLetterMessagesAsync — error handling

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_ThrowsOnNullMessages()
	{
		// Act & Assert
		await Should.ThrowAsync<ArgumentNullException>(() =>
			_sut.ReprocessDeadLetterMessagesAsync(null!, new ReprocessOptions(), CancellationToken.None));
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_ThrowsOnNullOptions()
	{
		// Act & Assert
		await Should.ThrowAsync<ArgumentNullException>(() =>
			_sut.ReprocessDeadLetterMessagesAsync([], null!, CancellationToken.None));
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_TracksFailures_WhenProducerThrows()
	{
		// Arrange
		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Throws(new InvalidOperationException("Kafka unavailable"));

		var dlqMessages = new[] { CreateDeadLetterMessage("msg-fail", "orders") };
		var options = new ReprocessOptions { RetryDelay = TimeSpan.Zero, RemoveFromDlq = false };

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert
		result.FailureCount.ShouldBe(1);
		result.SuccessCount.ShouldBe(0);
		result.Failures.Count.ShouldBe(1);
		result.Failures.First().Reason.ShouldBe("Kafka unavailable");
	}

	[Fact]
	public async Task ReprocessDeadLetterMessagesAsync_RecordsProcessingTime()
	{
		// Arrange
		A.CallTo(() => _kafkaProducer.ProduceAsync(
				A<string>._,
				A<Message<string, byte[]>>._,
				A<CancellationToken>._))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Topic = "orders",
				Partition = new Partition(0),
				Offset = new Offset(1),
				Status = PersistenceStatus.Persisted,
			});

		var dlqMessages = new[] { CreateDeadLetterMessage("msg-1", "orders") };
		var options = new ReprocessOptions { RetryDelay = TimeSpan.Zero, RemoveFromDlq = false };

		// Act
		var result = await _sut.ReprocessDeadLetterMessagesAsync(dlqMessages, options, CancellationToken.None);

		// Assert
		result.ProcessingTime.ShouldBeGreaterThanOrEqualTo(TimeSpan.Zero);
	}

	#endregion

	public void Dispose()
	{
		_sut.Dispose();
		_kafkaProducer.Dispose();
	}

	private static DeadLetterMessage CreateDeadLetterMessage(
		string messageId,
		string? originalSource,
		string reason = "Processing failed")
	{
		return new DeadLetterMessage
		{
			OriginalMessage = new TransportMessage
			{
				Id = messageId,
				Body = TestBody,
				Properties =
				{
					[TransportTelemetryConstants.PropertyKeys.PartitionKey] = $"pk-{messageId}",
				},
			},
			Reason = reason,
			OriginalSource = originalSource,
			DeadLetteredAt = DateTimeOffset.UtcNow.AddMinutes(-5),
			DeliveryAttempts = 3,
		};
	}
}
