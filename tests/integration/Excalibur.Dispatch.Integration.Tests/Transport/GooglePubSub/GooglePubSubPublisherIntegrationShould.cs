// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Google;
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch.Transport;
using Google.Api.Gax;
using Google.Cloud.PubSub.V1;
using Google.Protobuf;

using Testcontainers.PubSub;

using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.GooglePubSub;

/// <summary>
/// Integration tests for Google Pub/Sub publisher operations.
/// Verifies message publishing to a real Pub/Sub emulator container, including
/// single publishes, batch publishes, attribute support, and data round-tripping.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "GooglePubSub")]
[Trait(TraitNames.Component, TestComponents.Transport)]
[Collection(GooglePubSubTransportCollection.Name)]
public sealed class GooglePubSubPublisherIntegrationShould : IAsyncLifetime
{
	private const string ProjectId = "test-project";

	private PubSubContainer? _container;
	private PublisherServiceApiClient? _publisherApi;
	private SubscriberServiceApiClient? _subscriberApi;
	private bool _dockerAvailable;

	public async ValueTask InitializeAsync()
	{
		try
		{
			_container = new PubSubBuilder().WithImage(TestContainerImages.GoogleCloudEmulators).Build();
			await _container.StartAsync().ConfigureAwait(false);

			var endpoint = _container.GetEmulatorEndpoint();
			Environment.SetEnvironmentVariable("PUBSUB_EMULATOR_HOST", endpoint);

			_publisherApi = await new PublisherServiceApiClientBuilder
			{
				EmulatorDetection = EmulatorDetection.EmulatorOnly,
			}.BuildAsync().ConfigureAwait(false);

			_subscriberApi = await new SubscriberServiceApiClientBuilder
			{
				EmulatorDetection = EmulatorDetection.EmulatorOnly,
			}.BuildAsync().ConfigureAwait(false);

			_dockerAvailable = true;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Docker initialization failed: {ex.Message}");
			_dockerAvailable = false;
		}
	}

	public async ValueTask DisposeAsync()
	{
		Environment.SetEnvironmentVariable("PUBSUB_EMULATOR_HOST", null);

		try
		{
			if (_container is not null)
			{
				await TestTimeouts.WithTimeout(
					_container.DisposeAsync().AsTask(),
					TestTimeouts.ContainerDispose,
					"PubSub emulator container dispose").ConfigureAwait(false);
			}
		}
		catch
		{
			// Best effort cleanup
		}
	}

	/// <summary>
	/// The bus the Pub/Sub registration builds publishes the registered CloudEvent encoding to a REAL emulator,
	/// and the emulator hands it back intact: the structured media type and event type in structured mode, the
	/// message's cause as a CloudEvents attribute in binary mode. RED input: the registration building the bus
	/// without the registered encoder, which publishes the default envelope.
	/// </summary>
	[Theory]
	[InlineData(CloudEventMode.Structured)]
	[InlineData(CloudEventMode.Binary)]
	public async Task PublishTheRegisteredCloudEventEncoding_ThroughTheRegisteredBus(CloudEventMode mode)
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		const string name = "ce-emulator";
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);
		var subscriptionName = SubscriptionName.FromProjectSubscription(ProjectId, $"test-sub-{Guid.NewGuid():N}");
		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);
		await _subscriberApi!.CreateSubscriptionAsync(subscriptionName, topicName, pushConfig: null, ackDeadlineSeconds: 10).ConfigureAwait(false);

		var publisher = await new PublisherClientBuilder
		{
			TopicName = topicName,
			EmulatorDetection = EmulatorDetection.EmulatorOnly,
		}.BuildAsync().ConfigureAwait(false);

		var serializer = A.Fake<IPayloadSerializer>();
		_ = A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns("{}"u8.ToArray());

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(serializer);
		_ = services.AddSingleton(new CloudEventSerializer(CloudEventPayloadSerialization.CreateReflectionOptions()));
		_ = services.AddKeyedSingleton<PublisherClient>(name, publisher);
		_ = services.AddCloudEventsForPubSub(configureGeneral: o =>
		{
			o.DefaultSource = new Uri("https://test.excalibur.io");
			o.DefaultMode = mode;
		});
		_ = services.AddGooglePubSubTransport(name, pubsub => pubsub.ProjectId(ProjectId).TopicId(topicId));

		await using (var provider = services.BuildServiceProvider())
		{
			_ = await provider.GetRequiredKeyedService<IMessageBus>(name).PublishAsync(
				new EmulatorPlaced(),
				new MessageContext { MessageId = "message-1", CorrelationId = "correlation-1", CausationId = "parent-message-0" },
				CancellationToken.None).ConfigureAwait(false);
		}

		var pulled = (await _subscriberApi.PullAsync(subscriptionName, maxMessages: 10).ConfigureAwait(false))
			.ReceivedMessages.ShouldHaveSingleItem().Message;
		var attributes = string.Join(", ", pulled.Attributes.Select(a => a.Key + "=" + a.Value));
		if (mode == CloudEventMode.Structured)
		{
			pulled.Attributes["content-type"].ShouldStartWith("application/cloudevents+json", Case.Insensitive, attributes);
			using var document = System.Text.Json.JsonDocument.Parse(pulled.Data.ToByteArray());
			document.RootElement.GetProperty("type").GetString().ShouldBe(EmulatorPlacedName);
		}
		else
		{
			pulled.Attributes.ShouldContain(
				a => a.Value == "parent-message-0" && a.Key.StartsWith("ce-", StringComparison.Ordinal),
				$"no CloudEvents attribute carries the message's cause. Attributes: {attributes}");
		}
	}

	private const string EmulatorPlacedName = "tests.pubsub-emulator.placed";

	[MessageName(EmulatorPlacedName)]
	private sealed class EmulatorPlaced : IDispatchEvent;

	[Fact]
	public async Task PublishMessage_DeliversToTopic()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var subscriptionId = $"test-sub-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);
		var subscriptionName = SubscriptionName.FromProjectSubscription(ProjectId, subscriptionId);

		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);
		await _subscriberApi!.CreateSubscriptionAsync(subscriptionName, topicName, pushConfig: null, ackDeadlineSeconds: 10).ConfigureAwait(false);

		// Act
		var response = await _publisherApi.PublishAsync(topicName, [new PubsubMessage
		{
			Data = ByteString.CopyFromUtf8("Hello, Pub/Sub!"),
		}]).ConfigureAwait(false);

		// Assert — pull and verify the message arrived
		var pullResponse = await _subscriberApi.PullAsync(subscriptionName, maxMessages: 10).ConfigureAwait(false);

		pullResponse.ReceivedMessages.Count.ShouldBe(1);
		pullResponse.ReceivedMessages[0].Message.Data.ToStringUtf8().ShouldBe("Hello, Pub/Sub!");
		response.MessageIds.Count.ShouldBe(1);
	}

	[Fact]
	public async Task PublishBatchMessages_AllDeliverSuccessfully()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var subscriptionId = $"test-sub-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);
		var subscriptionName = SubscriptionName.FromProjectSubscription(ProjectId, subscriptionId);

		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);
		await _subscriberApi!.CreateSubscriptionAsync(subscriptionName, topicName, pushConfig: null, ackDeadlineSeconds: 10).ConfigureAwait(false);

		const int batchSize = 5;
		var messages = new List<PubsubMessage>();
		for (var i = 0; i < batchSize; i++)
		{
			messages.Add(new PubsubMessage
			{
				Data = ByteString.CopyFromUtf8($"Batch message {i}"),
			});
		}

		// Act
		var response = await _publisherApi.PublishAsync(topicName, messages).ConfigureAwait(false);

		// Assert
		response.MessageIds.Count.ShouldBe(batchSize);

		var pullResponse = await _subscriberApi.PullAsync(subscriptionName, maxMessages: 10).ConfigureAwait(false);
		pullResponse.ReceivedMessages.Count.ShouldBe(batchSize);
	}

	[Fact]
	public async Task PublishMessageWithAttributes_AttributesPreserved()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var subscriptionId = $"test-sub-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);
		var subscriptionName = SubscriptionName.FromProjectSubscription(ProjectId, subscriptionId);

		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);
		await _subscriberApi!.CreateSubscriptionAsync(subscriptionName, topicName, pushConfig: null, ackDeadlineSeconds: 10).ConfigureAwait(false);

		var message = new PubsubMessage
		{
			Data = ByteString.CopyFromUtf8("message-with-attrs"),
			Attributes =
			{
				["correlation-id"] = "corr-abc-123",
				["message-type"] = "OrderCreated",
				["custom-header"] = "custom-value",
			},
		};

		// Act
		await _publisherApi.PublishAsync(topicName, [message]).ConfigureAwait(false);

		// Assert
		var pullResponse = await _subscriberApi.PullAsync(subscriptionName, maxMessages: 10).ConfigureAwait(false);

		pullResponse.ReceivedMessages.Count.ShouldBe(1);
		var received = pullResponse.ReceivedMessages[0].Message;
		received.Attributes["correlation-id"].ShouldBe("corr-abc-123");
		received.Attributes["message-type"].ShouldBe("OrderCreated");
		received.Attributes["custom-header"].ShouldBe("custom-value");
	}

	[Fact]
	public async Task PublishEmptyData_Succeeds()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var subscriptionId = $"test-sub-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);
		var subscriptionName = SubscriptionName.FromProjectSubscription(ProjectId, subscriptionId);

		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);
		await _subscriberApi!.CreateSubscriptionAsync(subscriptionName, topicName, pushConfig: null, ackDeadlineSeconds: 10).ConfigureAwait(false);

		var message = new PubsubMessage
		{
			Data = ByteString.Empty,
			Attributes =
			{
				["marker"] = "empty-body-test",
			},
		};

		// Act
		var response = await _publisherApi.PublishAsync(topicName, [message]).ConfigureAwait(false);

		// Assert
		response.MessageIds.Count.ShouldBe(1);

		var pullResponse = await _subscriberApi.PullAsync(subscriptionName, maxMessages: 10).ConfigureAwait(false);
		pullResponse.ReceivedMessages.Count.ShouldBe(1);
		pullResponse.ReceivedMessages[0].Message.Data.Length.ShouldBe(0);
	}

	[Fact]
	public async Task MessageData_RoundTrips()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var subscriptionId = $"test-sub-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);
		var subscriptionName = SubscriptionName.FromProjectSubscription(ProjectId, subscriptionId);

		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);
		await _subscriberApi!.CreateSubscriptionAsync(subscriptionName, topicName, pushConfig: null, ackDeadlineSeconds: 10).ConfigureAwait(false);

		var jsonPayload = "{\"orderId\":42,\"customer\":\"John Doe\",\"total\":99.99,\"items\":[\"widget\",\"gadget\"]}";
		var message = new PubsubMessage
		{
			Data = ByteString.CopyFromUtf8(jsonPayload),
		};

		// Act
		await _publisherApi.PublishAsync(topicName, [message]).ConfigureAwait(false);

		// Assert
		var pullResponse = await _subscriberApi.PullAsync(subscriptionName, maxMessages: 10).ConfigureAwait(false);

		pullResponse.ReceivedMessages.Count.ShouldBe(1);
		pullResponse.ReceivedMessages[0].Message.Data.ToStringUtf8().ShouldBe(jsonPayload);
	}

	[Fact]
	public async Task PublishMessage_ReturnsMessageId()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);

		await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);

		var message = new PubsubMessage
		{
			Data = ByteString.CopyFromUtf8("test message for ID"),
		};

		// Act
		var response = await _publisherApi.PublishAsync(topicName, [message]).ConfigureAwait(false);

		// Assert
		response.MessageIds.Count.ShouldBe(1);
		response.MessageIds[0].ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task TopicCreation_IsSuccessful()
	{
		Assert.SkipUnless(_dockerAvailable, "Docker is not available");

		// Arrange
		var topicId = $"test-topic-{Guid.NewGuid():N}";
		var topicName = TopicName.FromProjectTopic(ProjectId, topicId);

		// Act
		var topic = await _publisherApi!.CreateTopicAsync(topicName).ConfigureAwait(false);

		// Assert
		topic.ShouldNotBeNull();
		topic.TopicName.TopicId.ShouldBe(topicId);
		topic.TopicName.ProjectId.ShouldBe(ProjectId);

		// Verify we can get the topic
		var retrieved = await _publisherApi.GetTopicAsync(topicName).ConfigureAwait(false);
		retrieved.ShouldNotBeNull();
		retrieved.TopicName.TopicId.ShouldBe(topicId);
	}
}
