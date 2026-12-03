// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.EventBridge;
using Amazon.EventBridge.Model;
using Amazon.SimpleNotificationService;
using SnsPublishRequest = Amazon.SimpleNotificationService.Model.PublishRequest;
using SnsPublishResponse = Amazon.SimpleNotificationService.Model.PublishResponse;

using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

using DotPulsar;

using PulsarMetadata = DotPulsar.MessageMetadata;
using DotPulsar.Abstractions;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Aws;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport.Google;
using Excalibur.Dispatch.Transport.GooglePubSub;
using Excalibur.Dispatch.Transport.GooglePubSub.Internal;
using Excalibur.Dispatch.Transport.Pulsar;

using FakeItEasy;

using Google.Cloud.PubSub.V1;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests;

/// <summary>
/// The message buses with no broker fixture here: on the default (non-CloudEvents) path each writes the message
/// type the inbound pump resolves the handler from and every propagated item (a signature, for one), or refuses
/// a send whose items it cannot carry. The four brokers with a fixture are proven end to end through the pump in
/// the integration suite.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class DefaultSendPathHeadersShould
{
	private const string MessageName = "tests.default-send-path.pay";

	[Fact]
	public async Task Carry_the_type_and_the_propagated_items_from_a_Pub_Sub_publish_to_the_receiver()
	{
		PubsubMessage? published = null;
		var publisher = A.Fake<ITopicPublisherClientSeam>();
		_ = A.CallTo(() => publisher.PublishAsync(A<PubsubMessage>._))
			.Invokes((PubsubMessage m) => published = m)
			.Returns(Task.FromResult("server-id"));
		var bus = new GooglePubSubMessageBus(publisher, Serializer(), new GooglePubSubOptions(), NullLogger<GooglePubSubMessageBus>.Instance);

		await bus.PublishAsync(new Pay(), SignedContext(), CancellationToken.None);

		var subscriber = A.Fake<ISubscriberApiClientSeam>();
		_ = A.CallTo(() => subscriber.PullAsync(A<PullRequest>._, A<CancellationToken>._))
			.Returns(new PullResponse
			{
				ReceivedMessages =
				{
					new ReceivedMessage
					{
						AckId = "ack-1",
						Message = new PubsubMessage { MessageId = "m1", Data = published!.Data, Attributes = { published.Attributes } },
					},
				},
			});
		await using var receiver = new PubSubTransportReceiver(subscriber, "projects/p/subscriptions/s", NullLogger<PubSubTransportReceiver>.Instance);

		var received = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		received.MessageType.ShouldBe(MessageName);
		received.Properties["MessageSignature"].ShouldBe("sig");
		received.Properties["SignatureNonce"].ShouldBe("nonce");
	}

	[Fact]
	public async Task Pack_the_propagated_items_of_an_SNS_publish_into_one_attribute_that_unpacks_on_receipt()
	{
		var client = A.Fake<IAmazonSimpleNotificationService>();
		SnsPublishRequest? request = null;
		_ = A.CallTo(() => client.PublishAsync(A<SnsPublishRequest>._, A<CancellationToken>._))
			.Invokes((SnsPublishRequest r, CancellationToken _) => request = r)
			.Returns(Task.FromResult(new SnsPublishResponse()));
		var bus = new AwsSnsMessageBus(client, Serializer(), new AwsSnsOptions { TopicArn = "arn:aws:sns:us-east-1:1:t" }, NullLogger<AwsSnsMessageBus>.Instance);

		await bus.PublishAsync(new Pay(), SignedContext(), CancellationToken.None);

		request.ShouldNotBeNull();
		request.MessageAttributes[OutboundTransportHeaders.MessageType].StringValue.ShouldBe(MessageName);
		request.MessageAttributes.Keys.ShouldNotContain("MessageSignature", "SNS allows ten attributes, so the items travel in one");
		var unpacked = new Dictionary<string, object>(StringComparer.Ordinal);
		OutboundTransportHeaders.TryUnpackItems(request.MessageAttributes[OutboundTransportHeaders.PackedItems].StringValue, unpacked).ShouldBeTrue();
		unpacked["MessageSignature"].ShouldBe("sig");
		unpacked["SignatureNonce"].ShouldBe("nonce");
	}

	[Fact]
	public async Task Refuse_an_EventBridge_send_whose_propagated_items_cannot_travel_and_send_one_without_items()
	{
		var client = A.Fake<IAmazonEventBridge>();
		_ = A.CallTo(() => client.PutEventsAsync(A<PutEventsRequest>._, A<CancellationToken>._))
			.Returns(new PutEventsResponse { FailedEntryCount = 0, Entries = [new PutEventsResultEntry { EventId = "accepted" }] });
		var bus = new AwsEventBridgeMessageBus(client, Serializer(), new AwsEventBridgeOptions { EventBusName = "dispatch" }, A.Fake<ILogger<AwsEventBridgeMessageBus>>());

		_ = await Should.ThrowAsync<InvalidOperationException>(() => bus.PublishAsync(new Pay(), SignedContext(), CancellationToken.None).AsTask());
		A.CallTo(() => client.PutEventsAsync(A<PutEventsRequest>._, A<CancellationToken>._)).MustNotHaveHappened();

		await bus.PublishAsync(new Pay(), new MessageContext(), CancellationToken.None);
		A.CallTo(() => client.PutEventsAsync(A<PutEventsRequest>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Carry_the_type_and_the_propagated_items_on_an_Event_Hubs_event()
	{
		var sent = new List<EventData>();
		var producer = A.Fake<IEventHubProducer>();
		_ = A.CallTo(() => producer.CreateBatchAsync(A<CancellationToken>._)).Returns(EventHubsModelFactory.EventDataBatch(1024 * 1024, sent));
		_ = A.CallTo(() => producer.SendAsync(A<EventDataBatch>._, A<CancellationToken>._)).Returns(Task.CompletedTask);
		await using var bus = new AzureEventHubMessageBus(producer, Serializer(), NullLogger<AzureEventHubMessageBus>.Instance, "hub");

		await bus.PublishAsync(new Pay(), SignedContext(), CancellationToken.None);

		var properties = sent.ShouldHaveSingleItem().Properties;
		properties[OutboundTransportHeaders.MessageType].ShouldBe(MessageName);
		properties["MessageSignature"].ShouldBe("sig");
	}

	[Fact]
	public async Task Carry_the_type_and_the_propagated_items_on_a_Pulsar_message()
	{
		var producer = A.Fake<IProducer<byte[]>>();
		PulsarMetadata? metadata = null;
		_ = A.CallTo(() => producer.Send(A<PulsarMetadata>._, A<byte[]>._, A<CancellationToken>._))
			.Invokes((PulsarMetadata m, byte[] _, CancellationToken _) => metadata = m)
			.Returns(new ValueTask<MessageId>(MessageId.Earliest));
		await using var bus = new PulsarMessageBus(producer, Serializer(), "orders", NullLogger<PulsarMessageBus>.Instance);

		await bus.PublishAsync(new Pay(), SignedContext(), CancellationToken.None);

		metadata.ShouldNotBeNull();
		metadata[OutboundTransportHeaders.MessageType].ShouldBe(MessageName);
		metadata["MessageSignature"].ShouldBe("sig");
	}

	[Fact]
	public void Unpack_nothing_from_a_packed_value_that_is_not_an_object_of_strings()
	{
		var properties = new Dictionary<string, object>(StringComparer.Ordinal) { ["MessageSignature"] = "kept" };

		OutboundTransportHeaders.TryUnpackItems("{\"a\":1}", properties).ShouldBeFalse();
		OutboundTransportHeaders.TryUnpackItems("not json", properties).ShouldBeFalse();
		OutboundTransportHeaders.TryUnpackItems("{\"MessageSignature\":\"forged\",\"b\":\"2\"}", properties).ShouldBeTrue();

		properties["MessageSignature"].ShouldBe("kept", "a header the message carries is not replaced by a packed one");
		properties["b"].ShouldBe("2");
		properties.ContainsKey("a").ShouldBeFalse();
	}

	private static MessageContext SignedContext()
	{
		var context = new MessageContext();
		context.SetPropagatedItem("MessageSignature", "sig");
		context.SetPropagatedItem("SignatureNonce", "nonce");
		return context;
	}

	private static IPayloadSerializer Serializer()
	{
		var serializer = A.Fake<IPayloadSerializer>();
		_ = A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns(System.Text.Encoding.UTF8.GetBytes("{}"));
		return serializer;
	}

	[MessageName(MessageName)]
	private sealed class Pay : IDispatchAction;
}
