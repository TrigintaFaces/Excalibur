// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.Fixtures;
using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// Integration tests for <see cref="KafkaTransportReceiver"/> with a real Kafka container.
/// Uses a shared <see cref="KafkaContainerFixture"/> via xUnit collection to avoid
/// starting a new container per test (which overwhelms Docker).
/// </summary>
[Collection(ContainerCollections.Kafka)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "Kafka")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class KafkaTransportReceiverIntegrationShould
{
	/// <summary>
	/// Maximum time to wait for partition assignment and message delivery.
	/// </summary>
	private static readonly TimeSpan ReceiveTimeout = TestTimeouts.Scale(TimeSpan.FromSeconds(30));

	private readonly KafkaContainerFixture _fixture;

	public KafkaTransportReceiverIntegrationShould(KafkaContainerFixture fixture)
	{
		_fixture = fixture;
	}

	private void EnsureKafkaAvailable() =>
		Assert.SkipUnless(_fixture.DockerAvailable, _fixture.InitializationError ?? "Kafka container not available");

	[Fact]
	public async Task ReceiveMessages_FromPopulatedTopic()
	{
		EnsureKafkaAvailable();

		// Arrange
		var topic = $"test-receive-{Guid.NewGuid():N}";
		var groupId = $"test-group-{Guid.NewGuid():N}";

		// Produce messages with raw Confluent.Kafka producer
		var messageCount = 3;
		using (var producer = BuildProducer())
		{
			for (var i = 0; i < messageCount; i++)
			{
				var headers = new Headers
				{
					{ "content-type", Encoding.UTF8.GetBytes("application/json") },
					{ "message-type", Encoding.UTF8.GetBytes("TestEvent") },
					{ "correlation-id", Encoding.UTF8.GetBytes($"corr-{i}") },
					{ "message-id", Encoding.UTF8.GetBytes($"msg-{i}") },
				};

				await producer.ProduceAsync(topic, new Message<string, byte[]>
				{
					Key = $"key-{i}",
					Value = Encoding.UTF8.GetBytes($"{{\"index\":{i}}}"),
					Headers = headers,
				}).ConfigureAwait(false);
			}

			producer.Flush(TimeSpan.FromSeconds(5));
		}

		// Act - receive via our receiver with polling for partition assignment
		var consumer = BuildConsumer(topic, groupId);
		await using var receiver = CreateReceiver(consumer, topic);

		var received = await ReceiveWithRetryAsync(receiver, messageCount, ReceiveTimeout).ConfigureAwait(false);

		// Assert
		received.Count.ShouldBe(messageCount);

		for (var i = 0; i < messageCount; i++)
		{
			var msg = received[i];
			msg.DeliveryId.ShouldBe($"msg-{i}");
			msg.ContentType.ShouldBe("application/json");
			msg.MessageType.ShouldBe("TestEvent");
			msg.CorrelationId.ShouldBe($"corr-{i}");
			msg.Source.ShouldBe(topic);
			msg.PartitionKey.ShouldBe($"key-{i}");
			msg.Body.ToArray().ShouldNotBeEmpty();

			// Verify provider data
			msg.ProviderData.ShouldContainKey("kafka.topic");
			msg.ProviderData.ShouldContainKey("kafka.partition");
			msg.ProviderData.ShouldContainKey("kafka.offset");
			msg.ProviderData.ShouldContainKey("kafka.receipt_handle");
		}
	}

	[Fact]
	public async Task ReceiveFromEmptyTopic_ReturnsEmptyList()
	{
		EnsureKafkaAvailable();

		// Arrange - create a topic, then consume from "latest" offset so no messages are visible
		var topic = $"test-empty-{Guid.NewGuid():N}";
		var groupId = $"test-group-empty-{Guid.NewGuid():N}";

		// Create topic by producing a message
		using (var producer = BuildProducer())
		{
			await producer.ProduceAsync(topic, new Message<string, byte[]>
			{
				Key = "setup",
				Value = Encoding.UTF8.GetBytes("setup"),
			}).ConfigureAwait(false);
			producer.Flush(TimeSpan.FromSeconds(5));
		}

		// Consume the setup message with a throwaway consumer to ensure topic is stable
		using (var setupConsumer = BuildConsumerRaw(topic, $"setup-{Guid.NewGuid():N}", AutoOffsetReset.Earliest))
		{
			setupConsumer.Subscribe(topic);
			setupConsumer.Consume(TimeSpan.FromSeconds(10));
		}

		// Create a new consumer starting from "latest" - existing messages are already past
		var consumer = BuildConsumerRaw(topic, groupId, AutoOffsetReset.Latest);
		consumer.Subscribe(topic);
		await using var receiver = CreateReceiver(consumer, topic);

		// Act - try to receive; topic exists but has no new messages for this consumer group
		var received = await receiver.ReceiveAsync(10, CancellationToken.None).ConfigureAwait(false);

		// Assert
		received.Count.ShouldBe(0);
	}

	[Fact]
	public async Task ReceiveRespectsCancellationToken()
	{
		EnsureKafkaAvailable();

		// Arrange
		var topic = $"test-cancel-{Guid.NewGuid():N}";
		var groupId = $"test-group-cancel-{Guid.NewGuid():N}";

		// Create topic by producing a message
		using (var producer = BuildProducer())
		{
			await producer.ProduceAsync(topic, new Message<string, byte[]>
			{
				Key = "setup",
				Value = Encoding.UTF8.GetBytes("setup"),
			}).ConfigureAwait(false);
			producer.Flush(TimeSpan.FromSeconds(5));
		}

		var consumer = BuildConsumerRaw(topic, groupId, AutoOffsetReset.Latest);
		consumer.Subscribe(topic);
		await using var receiver = CreateReceiver(consumer, topic);

		using var cts = new CancellationTokenSource();
		cts.Cancel(); // Cancel immediately

		// Act - receive with already-cancelled token should return quickly with empty results
		// The receiver's loop checks cancellationToken.IsCancellationRequested between polls
		var received = await receiver.ReceiveAsync(10, cts.Token).ConfigureAwait(false);

		// Assert - should return without throwing (the receiver checks cancellation gracefully)
		received.Count.ShouldBe(0);
	}

	[Fact]
	public async Task AcknowledgeMessage_CommitsOffset()
	{
		EnsureKafkaAvailable();

		// Arrange
		var topic = $"test-ack-{Guid.NewGuid():N}";
		var groupId = $"test-group-ack-{Guid.NewGuid():N}";

		using (var producer = BuildProducer())
		{
			await producer.ProduceAsync(topic, new Message<string, byte[]>
			{
				Key = "ack-key",
				Value = Encoding.UTF8.GetBytes("ack-payload"),
				Headers = new Headers { { "message-id", Encoding.UTF8.GetBytes("ack-msg-1") } },
			}).ConfigureAwait(false);
			producer.Flush(TimeSpan.FromSeconds(5));
		}

		var consumer = BuildConsumer(topic, groupId);
		await using var receiver = CreateReceiver(consumer, topic);

		// Poll until we receive the message (partition assignment may take time)
		var received = await ReceiveWithRetryAsync(receiver, 1, ReceiveTimeout).ConfigureAwait(false);
		received.Count.ShouldBe(1);

		// Act - acknowledge the message (commits the offset)
		await receiver.AcknowledgeAsync(received[0], CancellationToken.None).ConfigureAwait(false);

		// Assert - a second receive from the same consumer should return nothing (offset committed)
		var secondReceive = await receiver.ReceiveAsync(1, CancellationToken.None).ConfigureAwait(false);
		secondReceive.Count.ShouldBe(0);
	}

	[Fact]
	public async Task RejectMessage_WithoutRequeue_AndNoDeadLetterDestination_RefusesAndKeepsTheRecordOwed()
	{
		EnsureKafkaAvailable();

		var topic = $"test-reject-refused-{Guid.NewGuid():N}";
		await ProduceRejectCandidateAsync(topic);
		var consumer = BuildConsumer(topic, $"test-group-reject-{Guid.NewGuid():N}");
		await using var receiver = new KafkaTransportReceiver(consumer, topic, NullLogger<KafkaTransportReceiver>.Instance);

		var received = await ReceiveWithRetryAsync(receiver, 1, ReceiveTimeout).ConfigureAwait(false);
		received.Count.ShouldBe(1);

		// With nowhere to copy it, committing past the record would lose it, so the reject is refused.
		_ = await Should.ThrowAsync<TransportSettlementException>(
			() => receiver.RejectAsync(received[0], "test rejection", requeue: false, CancellationToken.None));

		// LIVENESS: the record is still owed and can still be settled.
		await receiver.AcknowledgeAsync(received[0], CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public async Task RejectMessage_WithoutRequeue_WithADeadLetterDestination_CopiesItAndCommitsPastIt()
	{
		EnsureKafkaAvailable();

		var topic = $"test-reject-{Guid.NewGuid():N}";
		await ProduceRejectCandidateAsync(topic);
		var deadLetter = A.Fake<IDeadLetterQueueManager>();
		_ = A.CallTo(() => deadLetter.MoveToDeadLetterAsync(A<TransportMessage>._, A<string>._, A<Exception?>._, A<CancellationToken>._))
			.Returns(Task.FromResult("dlq-1"));
		var consumer = BuildConsumer(topic, $"test-group-reject-{Guid.NewGuid():N}");
		await using var receiver = new KafkaTransportReceiver(
			consumer, topic, NullLogger<KafkaTransportReceiver>.Instance,
			poison: new KafkaPoisonRecordRouter(deadLetter, meter: null, topic, NullLogger.Instance));

		var received = await ReceiveWithRetryAsync(receiver, 1, ReceiveTimeout).ConfigureAwait(false);
		received.Count.ShouldBe(1);

		await receiver.RejectAsync(received[0], "test rejection", requeue: false, CancellationToken.None).ConfigureAwait(false);

		A.CallTo(() => deadLetter.MoveToDeadLetterAsync(A<TransportMessage>._, "test rejection", A<Exception?>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		var secondReceive = await receiver.ReceiveAsync(1, CancellationToken.None).ConfigureAwait(false);
		secondReceive.Count.ShouldBe(0, "a record copied to the dead-letter destination is settled and not redelivered");
	}

	private async Task ProduceRejectCandidateAsync(string topic)
	{
		using var producer = BuildProducer();
		_ = await producer.ProduceAsync(topic, new Message<string, byte[]>
		{
			Key = "reject-key",
			Value = Encoding.UTF8.GetBytes("reject-payload"),
			Headers = new Headers { { "message-id", Encoding.UTF8.GetBytes("reject-msg-1") } },
		}).ConfigureAwait(false);
		_ = producer.Flush(TimeSpan.FromSeconds(5));
	}

	[Fact]
	public async Task GetService_ReturnsUnderlyingConsumer()
	{
		EnsureKafkaAvailable();

		// Arrange
		var topic = "test-getservice-receiver";
		var consumer = BuildConsumer(topic, "test-group-getservice");
		await using var receiver = CreateReceiver(consumer, topic);

		// Act
		var service = receiver.GetService(typeof(IConsumer<string, byte[]>));

		// Assert
		service.ShouldNotBeNull();
		service.ShouldBeAssignableTo<IConsumer<string, byte[]>>();
	}

	[Fact]
	public async Task GetService_ReturnsNullForUnknownType()
	{
		EnsureKafkaAvailable();

		// Arrange
		var topic = "test-getservice-null-receiver";
		var consumer = BuildConsumer(topic, "test-group-getservice-null");
		await using var receiver = CreateReceiver(consumer, topic);

		// Act
		var service = receiver.GetService(typeof(string));

		// Assert
		service.ShouldBeNull();
	}

	[Fact]
	public async Task ReceiveMessage_SetsEnqueuedAt()
	{
		EnsureKafkaAvailable();

		// Arrange
		var topic = $"test-enqueued-{Guid.NewGuid():N}";
		var groupId = $"test-group-enqueued-{Guid.NewGuid():N}";
		var beforeSend = DateTimeOffset.UtcNow.AddSeconds(-1);

		using (var producer = BuildProducer())
		{
			await producer.ProduceAsync(topic, new Message<string, byte[]>
			{
				Key = "ts-key",
				Value = Encoding.UTF8.GetBytes("ts-payload"),
				Headers = new Headers { { "message-id", Encoding.UTF8.GetBytes("ts-msg") } },
			}).ConfigureAwait(false);
			producer.Flush(TimeSpan.FromSeconds(5));
		}

		var consumer = BuildConsumer(topic, groupId);
		await using var receiver = CreateReceiver(consumer, topic);

		// Act - poll until we receive the message
		var received = await ReceiveWithRetryAsync(receiver, 1, ReceiveTimeout).ConfigureAwait(false);

		// Assert
		received.Count.ShouldBe(1);
		received[0].EnqueuedAt.ShouldBeGreaterThan(beforeSend);
		received[0].EnqueuedAt.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow.AddSeconds(1));
	}

	#region Helpers

	/// <summary>
	/// Polls ReceiveAsync until the expected number of messages is received, or timeout.
	/// This is needed because Kafka consumers require time for partition assignment after subscribing.
	/// </summary>
	private static async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveWithRetryAsync(
		ITransportReceiver receiver,
		int expectedCount,
		TimeSpan timeout)
	{
		var allMessages = new List<TransportReceivedMessage>();
		await WaitHelpers.WaitUntilAsync(
			async () =>
			{
				if (allMessages.Count >= expectedCount)
				{
					return true;
				}

				var batch = await receiver.ReceiveAsync(expectedCount - allMessages.Count, CancellationToken.None)
					.ConfigureAwait(false);

				if (batch.Count > 0)
				{
					allMessages.AddRange(batch);
				}

				return allMessages.Count >= expectedCount;
			},
			timeout,
			TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);

		return allMessages;
	}

	private IProducer<string, byte[]> BuildProducer()
	{
		var config = new ProducerConfig
		{
			BootstrapServers = _fixture.BootstrapServers,
			AllowAutoCreateTopics = true,
		};

		return new ProducerBuilder<string, byte[]>(config).Build();
	}

	private IConsumer<string, byte[]> BuildConsumer(string topic, string groupId)
	{
		var consumer = BuildConsumerRaw(topic, groupId, AutoOffsetReset.Earliest);
		consumer.Subscribe(topic);
		return consumer;
	}

	private IConsumer<string, byte[]> BuildConsumerRaw(string topic, string groupId, AutoOffsetReset offsetReset)
	{
		var config = new ConsumerConfig
		{
			BootstrapServers = _fixture.BootstrapServers,
			GroupId = groupId,
			AutoOffsetReset = offsetReset,
			EnableAutoCommit = false,
		};

		return new ConsumerBuilder<string, byte[]>(config).Build();
	}

	private static ITransportReceiver CreateReceiver(IConsumer<string, byte[]> consumer, string topic)
	{
		// KafkaTransportReceiver is internal, so we use reflection to create it.
		// This is acceptable for integration tests that need to test the real implementation.
		var receiverType = typeof(KafkaOptions).Assembly.GetType("Excalibur.Dispatch.Transport.Kafka.KafkaTransportReceiver")!;

		// Create Logger<KafkaTransportReceiver> via reflection since the type is internal
		var loggerOfT = typeof(Logger<>).MakeGenericType(receiverType);
		var logger = Activator.CreateInstance(loggerOfT, NullLoggerFactory.Instance)!;

		// ctor.Invoke binds POSITIONALLY and does not apply C# optional-parameter defaults, so an
		// argument must be supplied for every parameter or it throws TargetParameterCountException.
		// KafkaTransportReceiver grew two optional parameters (maxPayloadBytes, decodeConfluentFraming)
		// after this call site was written. Type.Missing tells the binder to use each declared default,
		// so this stays correct if further optional parameters are added later.
		var ctor = receiverType.GetConstructors()[0];
		var args = new object[ctor.GetParameters().Length];
		args[0] = consumer;
		args[1] = topic;
		args[2] = logger;
		for (var i = 3; i < args.Length; i++)
		{
			args[i] = Type.Missing;
		}

		var instance = ctor.Invoke(
			BindingFlags.OptionalParamBinding | BindingFlags.Instance | BindingFlags.Public,
			binder: null,
			parameters: args,
			culture: null);

		return (ITransportReceiver)instance;
	}

	#endregion
}