// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Azure.Messaging.ServiceBus;

using DotPulsar;
using DotPulsar.Abstractions;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport.Google;
using Excalibur.Dispatch.Transport.GooglePubSub;
using Excalibur.Dispatch.Transport.GooglePubSub.Internal;
using Excalibur.Dispatch.Transport.Pulsar;
using Excalibur.Dispatch.Transport.RabbitMQ;

using FakeItEasy;

using Google.Cloud.PubSub.V1;

using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;

using PulsarMetadata = DotPulsar.MessageMetadata;
using RabbitMqBasicProperties = RabbitMQ.Client.BasicProperties;

namespace Excalibur.Dispatch.Transport.Tests;

/// <summary>
/// Every message bus publishes a binary-mode CloudEvent by default, under its transport's protocol binding, with the
/// message id as the event id; its options opt out to the plain message. Kafka's arms are in
/// <c>KafkaMessageBusShould</c>.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class DefaultCloudEventEnvelopeShould
{
	private const string MessageName = "tests.default-envelope.placed";

	[Fact]
	public async Task Publish_a_Pub_Sub_message_that_the_Pub_Sub_receiver_decodes_as_a_CloudEvent()
	{
		var published = await PublishPubSubAsync(new GooglePubSubOptions { Connection = { ProjectId = "p", TopicId = "orders" } });

		var subscriber = A.Fake<ISubscriberApiClientSeam>();
		_ = A.CallTo(() => subscriber.PullAsync(A<PullRequest>._, A<CancellationToken>._))
			.Returns(new PullResponse
			{
				ReceivedMessages =
				{
					new ReceivedMessage { AckId = "a", Message = new PubsubMessage { MessageId = "server", Data = published.Data, Attributes = { published.Attributes } } },
				},
			});
		await using var receiver = new PubSubTransportReceiver(subscriber, "projects/p/subscriptions/s", NullLogger<PubSubTransportReceiver>.Instance);
		var received = (await receiver.WithCloudEventDecoding(CloudEventBinding.GooglePubSub).ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		received.TryGetCloudEvent(out var cloudEvent).ShouldBeTrue();
		cloudEvent!.Id.ShouldBe("msg-1");
		cloudEvent.Type.ShouldBe(MessageName);
		cloudEvent.Source!.ToString().ShouldBe("projects/p/topics/orders");
		cloudEvent.DataContentType.ShouldBe("application/json");
	}

	[Fact]
	public async Task Publish_a_plain_Pub_Sub_message_when_opted_out()
	{
		var published = await PublishPubSubAsync(new GooglePubSubOptions { Connection = { ProjectId = "p", TopicId = "orders" }, PublishCloudEventAttributes = false });

		published.Attributes.Keys.ShouldNotContain(k => k.StartsWith("ce-", StringComparison.Ordinal));
		published.Attributes[OutboundTransportHeaders.MessageType].ShouldBe(MessageName);
	}

	[Fact]
	public async Task Publish_a_RabbitMQ_message_that_decodes_under_its_binding_with_the_message_id()
	{
		var props = await PublishRabbitMqAsync(new RabbitMqOptions { Exchange = "orders", RoutingKey = "rk" }, messageId: null);

		var decoded = await Decode(CloudEventBinding.HouseConvention, Utf8(props.Headers!), props.ContentType);

		decoded.Id.ShouldBe(props.MessageId, "one id names the message");
		decoded.Type.ShouldBe(MessageName);
		decoded.Source!.ToString().ShouldBe("orders");
		decoded.DataContentType.ShouldBe("application/json");
	}

	[Fact]
	public async Task Publish_a_plain_RabbitMQ_message_when_opted_out()
	{
		var props = await PublishRabbitMqAsync(new RabbitMqOptions { Exchange = "orders", PublishCloudEventAttributes = false }, "msg-1");

		(props.Headers?.Keys ?? []).ShouldNotContain(k => k.StartsWith("ce-", StringComparison.Ordinal));
		props.Type.ShouldBe(MessageName);
	}

	[Fact]
	public async Task Publish_a_Service_Bus_message_that_decodes_under_the_AMQP_binding()
	{
		// Sender.DefaultEntityName is required by AzureServiceBusOptionsValidator, so every real host has
		// one; it is also the CloudEvent source for the AMQP binding.
		var message = await PublishServiceBusAsync(
			new AzureServiceBusOptions { Sender = { DefaultEntityName = "orders" } });

		var decoded = await Decode(
			CloudEventBinding.Amqp10, message.ApplicationProperties.ToDictionary(p => p.Key, p => p.Value), message.ContentType);

		decoded.Id.ShouldBe("msg-1");
		decoded.Type.ShouldBe(MessageName);
		decoded.Source!.ToString().ShouldBe("orders");
		decoded.DataContentType.ShouldBe("application/json");
	}

	[Fact]
	public async Task Publish_a_plain_Service_Bus_message_when_opted_out()
	{
		var message = await PublishServiceBusAsync(
			new AzureServiceBusOptions
			{
				Sender = { DefaultEntityName = "orders" },
				PublishCloudEventAttributes = false,
			});

		message.ApplicationProperties.Keys.ShouldNotContain(k => k.StartsWith("cloudEvents", StringComparison.Ordinal));
	}

	[Fact]
	public async Task Publish_an_Event_Hubs_event_that_decodes_under_the_AMQP_binding()
	{
		var evt = await PublishEventHubsAsync(publishCloudEventAttributes: true);

		var decoded = await Decode(CloudEventBinding.Amqp10, evt.Properties.ToDictionary(p => p.Key, p => p.Value), evt.ContentType);

		decoded.Id.ShouldBe("msg-1");
		decoded.Source!.ToString().ShouldBe("orders");
	}

	[Fact]
	public async Task Publish_a_plain_Event_Hubs_event_when_opted_out()
	{
		var evt = await PublishEventHubsAsync(publishCloudEventAttributes: false);

		evt.Properties.Keys.ShouldNotContain(k => k.StartsWith("cloudEvents", StringComparison.Ordinal));
	}

	[Fact]
	public async Task Publish_a_Pulsar_message_that_decodes_under_the_binding_its_receiver_reads()
	{
		var metadata = await PublishPulsarAsync(publishCloudEventAttributes: true);

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (var key in new[] { "ce-specversion", "ce-id", "ce-type", "ce-source", "ce-time" })
		{
			properties[key] = metadata[key]!;
		}

		var decoded = await Decode(CloudEventBinding.HouseConvention, properties, metadata[OutboundTransportHeaders.ContentType]);

		decoded.Id.ShouldBe("msg-1");
		decoded.Source!.ToString().ShouldBe("orders");
		decoded.DataContentType.ShouldBe("application/json");
	}

	[Fact]
	public async Task Publish_a_plain_Pulsar_message_when_opted_out()
	{
		var metadata = await PublishPulsarAsync(publishCloudEventAttributes: false);

		metadata["ce-specversion"].ShouldBeNull();
		metadata[OutboundTransportHeaders.MessageType].ShouldBe(MessageName);
	}

	private static async Task<PubsubMessage> PublishPubSubAsync(GooglePubSubOptions options)
	{
		PubsubMessage? published = null;
		var publisher = A.Fake<ITopicPublisherClientSeam>();
		_ = A.CallTo(() => publisher.PublishAsync(A<PubsubMessage>._))
			.Invokes((PubsubMessage m) => published = m)
			.Returns(Task.FromResult("server-id"));
		var bus = new GooglePubSubMessageBus(publisher, Serializer(), options, NullLogger<GooglePubSubMessageBus>.Instance);

		await bus.PublishAsync(new Placed(), Context("msg-1"), CancellationToken.None);
		return published.ShouldNotBeNull();
	}

	private static async Task<RabbitMqBasicProperties> PublishRabbitMqAsync(RabbitMqOptions options, string? messageId)
	{
		RabbitMqBasicProperties? captured = null;
		var channel = A.Fake<IChannel>();
		_ = A.CallTo(() => channel.BasicPublishAsync(
				A<string>._, A<string>._, A<bool>._, A<RabbitMqBasicProperties>._, A<ReadOnlyMemory<byte>>._, A<CancellationToken>._))
			.Invokes(call => captured = call.Arguments.Get<RabbitMqBasicProperties>(3))
			.Returns(ValueTask.CompletedTask);
		using var bus = new RabbitMqMessageBus(
			channel, Serializer(), Microsoft.Extensions.Options.Options.Create(options), NullLogger<RabbitMqMessageBus>.Instance);

		await bus.PublishAsync(new Placed(), Context(messageId), CancellationToken.None);
		return captured.ShouldNotBeNull();
	}

	private static async Task<ServiceBusMessage> PublishServiceBusAsync(AzureServiceBusOptions options)
	{
		ServiceBusMessage? captured = null;
		// Substituted at the IServiceBusSenderSeam seam, never at the concrete SDK sender/client: the
		// SDK's non-virtual overloads vary by minor version, so faking them is fragile as well as
		// forbidden. The CloudEvent source now comes from the configured entity name rather than from a
		// fake's forced EntityPath, so these arms exercise the path a real deployment takes.
		var sender = A.Fake<IServiceBusSenderSeam>();
		_ = A.CallTo(() => sender.SendMessageAsync(A<ServiceBusMessage>._, A<CancellationToken>._))
			.Invokes((ServiceBusMessage m, CancellationToken _) => captured = m)
			.Returns(Task.CompletedTask);
		await using var bus = new AzureServiceBusMessageBus(sender, Serializer(), options, NullLogger<AzureServiceBusMessageBus>.Instance);

		await bus.PublishAsync(new Placed(), Context("msg-1"), CancellationToken.None);
		return captured.ShouldNotBeNull();
	}

	private static async Task<EventData> PublishEventHubsAsync(bool publishCloudEventAttributes)
	{
		var sent = new List<EventData>();
		var producer = A.Fake<IEventHubProducer>();
		_ = A.CallTo(() => producer.CreateBatchAsync(A<CancellationToken>._)).Returns(EventHubsModelFactory.EventDataBatch(1024 * 1024, sent));
		_ = A.CallTo(() => producer.SendAsync(A<EventDataBatch>._, A<CancellationToken>._)).Returns(Task.CompletedTask);
		await using var bus = new AzureEventHubMessageBus(
			producer, Serializer(), NullLogger<AzureEventHubMessageBus>.Instance, "orders", publishCloudEventAttributes);

		await bus.PublishAsync(new Placed(), Context("msg-1"), CancellationToken.None);
		return sent.ShouldHaveSingleItem();
	}

	private static async Task<PulsarMetadata> PublishPulsarAsync(bool publishCloudEventAttributes)
	{
		PulsarMetadata? captured = null;
		var producer = A.Fake<IProducer<byte[]>>();
		_ = A.CallTo(() => producer.Send(A<PulsarMetadata>._, A<byte[]>._, A<CancellationToken>._))
			.Invokes((PulsarMetadata m, byte[] _, CancellationToken _) => captured = m)
			.Returns(new ValueTask<MessageId>(MessageId.Earliest));
		await using var bus = new PulsarMessageBus(
			producer, Serializer(), "orders", NullLogger<PulsarMessageBus>.Instance, publishCloudEventAttributes);

		await bus.PublishAsync(new Placed(), Context("msg-1"), CancellationToken.None);
		return captured.ShouldNotBeNull();
	}

	private static async Task<CloudNative.CloudEvents.CloudEvent> Decode(
		CloudEventBinding binding, IDictionary<string, object> properties, string? contentType)
	{
		var message = new TransportReceivedMessage
		{
			DeliveryId = "r",
			Body = "{}"u8.ToArray(),
			ContentType = contentType,
			Properties = new Dictionary<string, object>(properties, StringComparer.Ordinal),
		};
		var decoded = await new TransportReceivedMessageCloudEventDecoder(binding).TryDecodeAsync(message, CancellationToken.None);
		return decoded.ShouldNotBeNull();
	}

	private static Dictionary<string, object> Utf8(IDictionary<string, object?> headers) =>
		headers.ToDictionary(
			h => h.Key,
			h => h.Value is byte[] bytes ? System.Text.Encoding.UTF8.GetString(bytes) : (object)(h.Value?.ToString() ?? string.Empty),
			StringComparer.Ordinal);

	private static MessageContext Context(string? messageId)
	{
		// Null clears the id a new context assigns itself, so the bus has to mint one.
		return new MessageContext { MessageId = messageId };
	}

	private static IPayloadSerializer Serializer()
	{
		var serializer = A.Fake<IPayloadSerializer>();
		_ = A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns("{}"u8.ToArray());
		return serializer;
	}

	[MessageName(MessageName)]
	private sealed class Placed : IDispatchEvent;
}
