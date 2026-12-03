// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Excalibur.Dispatch.Transport.Google;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Aws;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport.Decorators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using System.Buffers;
using System.Text.Json;

using Amazon.SQS;
using Amazon.SQS.Model;

using Azure.Messaging.ServiceBus;

using CloudNative.CloudEvents;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Mqtt;

using Google.Api.Gax.Grpc;
using Google.Cloud.PubSub.V1;

using MQTTnet;

using RabbitMQ.Client;

using Encoding = System.Text.Encoding;
using RabbitMqBasicProperties = RabbitMQ.Client.BasicProperties;

namespace Excalibur.Dispatch.Transport.Tests.CloudEvents;

/// <summary>
/// Binds what reaches the broker client when a message carrying <c>WithCloudEvent</c> is sent through the
/// keyed sender a consumer resolves, one transport at a time.
/// </summary>
/// <remarks>
/// <para>
/// Each arm builds the container through that transport's production registration, resolves the keyed
/// <see cref="ITransportSender"/>, and captures the native message handed to a fake innermost client. The
/// assertions are on that emitted shape: the body is a structured CloudEvent, the content type the
/// transport writes is the structured media type, and the in-process marker is absent from every header,
/// attribute and property.
/// </para>
/// <para>
/// No arm connects to a broker, so what a real broker accepts or rewrites is outside what these measure.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class CloudEventSendPathEncodingShould
{
	private const string Name = "ce-send";
	private const string Marker = "cloudevent";
	private const string StructuredContentType = "application/cloudevents+json";
	private static readonly string MarkerTypeName = typeof(CloudEvent).FullName!;

	[Fact]
	public async Task Publish_a_structured_event_and_no_marker_on_Kafka()
	{
		Message<string, byte[]>? wire = null;
		var producer = A.Fake<IProducer<string, byte[]>>();
		_ = A.CallTo(() => producer.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._))
			.Invokes(call => wire = call.GetArgument<Message<string, byte[]>>(1))
			.Returns(Task.FromResult(new DeliveryResult<string, byte[]>
			{
				Topic = Name,
				Partition = new Partition(0),
				Offset = new Offset(1),
			}));

		var services = NewServices();
		_ = services.AddSingleton(producer);
		_ = services.AddKafkaTransport(Name, _ => { });

		(await SendAsync(services)).IsSuccess.ShouldBeTrue();

		var sent = wire.ShouldNotBeNull();
		var headers = sent.Headers.ToDictionary(h => h.Key, h => Encoding.UTF8.GetString(h.GetValueBytes()));
		AssertEmitted("Kafka", sent.Value, headers.GetValueOrDefault("content-type"), headers);
	}

	[Fact]
	public async Task Publish_a_structured_event_and_no_marker_on_RabbitMQ()
	{
		RabbitMqBasicProperties? properties = null;
		ReadOnlyMemory<byte> body = default;
		var channel = A.Fake<IChannel>();
		_ = A.CallTo(() => channel.BasicPublishAsync(
				A<string>._, A<string>._, A<bool>._,
				A<RabbitMqBasicProperties>._, A<ReadOnlyMemory<byte>>._, A<CancellationToken>._))
			.Invokes((string _, string _, bool _, RabbitMqBasicProperties p, ReadOnlyMemory<byte> b, CancellationToken _) =>
			{
				properties = p;
				body = b;
			})
			.Returns(ValueTask.CompletedTask);

		var services = NewServices();
		_ = services.AddKeyedSingleton(Name + ":sender-confirms", channel);
		_ = services.AddRabbitMQTransport(Name, rmq => rmq.HostName("localhost").Credentials("guest", "guest"));

		(await SendAsync(services)).IsSuccess.ShouldBeTrue();

		var sent = properties.ShouldNotBeNull();
		AssertEmitted(
			"RabbitMQ",
			body.ToArray(),
			sent.ContentType,
			sent.Headers!.ToDictionary(h => h.Key, h => h.Value?.ToString() ?? string.Empty));
	}

	[Fact]
	public async Task Publish_a_structured_event_and_no_marker_on_Google_PubSub()
	{
		var client = new CapturingPublisher();

		var services = NewServices();
		_ = services.AddKeyedSingleton<PublisherServiceApiClient>(Name, client);
		_ = services.AddGooglePubSubTransport(Name, pubsub => pubsub.ProjectId("test-project").TopicId("test-topic"));

		(await SendAsync(services)).IsSuccess.ShouldBeTrue();

		var sent = client.Sent.ShouldNotBeNull();
		AssertEmitted(
			"Google Pub/Sub",
			sent.Data.ToByteArray(),
			sent.Attributes.GetValueOrDefault("content-type"),
			sent.Attributes);
	}

	[Fact]
	public async Task Publish_a_structured_event_and_no_marker_on_Azure_Service_Bus()
	{
		var nativeSender = new CapturingSender();
		var client = new SenderClient(nativeSender);

		var services = NewServices();
		_ = services.AddKeyedSingleton<ServiceBusClient>(Name, client);
		_ = services.AddAzureServiceBusTransport(Name, sb => sb.ConnectionString(
			"Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=test"));

		(await SendAsync(services)).IsSuccess.ShouldBeTrue();

		var sent = nativeSender.Sent.ShouldNotBeNull();
		sent.ApplicationProperties.Values.ShouldNotContain(
			value => value is CloudEvent,
			"Azure Service Bus: the in-process CloudEvent object was handed to the broker client as a property");
		AssertEmitted(
			"Azure Service Bus",
			sent.Body.ToArray(),
			sent.ContentType,
			sent.ApplicationProperties.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty));
	}

	[Fact]
	public async Task Publish_a_structured_event_and_no_marker_on_AWS_SQS()
	{
		SendMessageRequest? wire = null;
		var sqs = A.Fake<IAmazonSQS>();
		_ = A.CallTo(() => sqs.SendMessageAsync(A<SendMessageRequest>._, A<CancellationToken>._))
			.Invokes(call => wire = call.GetArgument<SendMessageRequest>(0))
			.Returns(Task.FromResult(new SendMessageResponse { MessageId = "1" }));

		var services = NewServices();
		_ = services.AddKeyedSingleton(Name, sqs);
		_ = services.AddAwsSqsTransport(Name, transport => transport.UseRegion("us-east-1"));

		(await SendAsync(services)).IsSuccess.ShouldBeTrue();

		var sent = wire.ShouldNotBeNull();
		var attributes = sent.MessageAttributes.ToDictionary(a => a.Key, a => a.Value.StringValue ?? string.Empty);
		AssertEmitted(
			"AWS SQS",
			Encoding.UTF8.GetBytes(sent.MessageBody),
			attributes.GetValueOrDefault("content-type"),
			attributes);
	}

	/// <summary>
	/// MQTT with no MQTT CloudEvents binding registered: the sender has no native encoder to consume the
	/// marker, so the shared structured encoder must.
	/// </summary>
	[Fact]
	public async Task Publish_a_structured_event_and_no_marker_on_Mqtt_without_its_binding_registered()
	{
		MqttApplicationMessage? wire = null;
		var client = A.Fake<IMqttClient>();
		_ = A.CallTo(() => client.IsConnected).Returns(true);
		_ = A.CallTo(() => client.PublishAsync(A<MqttApplicationMessage>._, A<CancellationToken>._))
			.Invokes(call => wire = call.GetArgument<MqttApplicationMessage>(0))
			.Returns(new MqttClientPublishResult(0, MqttClientPublishReasonCode.Success, null, []));
		var connection = A.Fake<IMqttConnectionProvider>();
		_ = A.CallTo(() => connection.CreateClient()).Returns(client);

		var services = NewServices();
		_ = services.AddKeyedSingleton(Name, connection);
		_ = services.AddMqttTransport(Name, options =>
		{
			options.Host = "localhost";
			options.ClientId = "ce-send";
			options.Topic = "orders/events";
			options.RequireTls = false;
		});

		(await SendAsync(services)).IsSuccess.ShouldBeTrue();

		var sent = wire.ShouldNotBeNull();
		AssertEmitted(
			"MQTT",
			sent.Payload.ToArray(),
			sent.ContentType,
			(sent.UserProperties ?? []).ToDictionary(p => p.Name, p => p.Value));
	}

	/// <summary>
	/// The MESSAGE BUS the Azure Service Bus registration builds publishes the registered CloudEvent encoding,
	/// in both content modes. The arms above send through the keyed sender; the bus is the other send path (the
	/// one remote dispatch and the outbox publisher use), and it was built without the encoder. RED input: the
	/// registration constructing the bus with no bridge or encoder, which publishes the default envelope.
	/// </summary>
	[Theory]
	[InlineData(CloudEventMode.Structured)]
	[InlineData(CloudEventMode.Binary)]
	public async Task Publish_the_registered_CloudEvent_encoding_through_the_bus_Azure_Service_Bus_registers(CloudEventMode mode)
	{
		var nativeSender = new CapturingSender();

		var services = NewBusServices();
		_ = services.AddKeyedSingleton<ServiceBusClient>(Name, new SenderClient(nativeSender));
		_ = services.AddCloudEventsForServiceBus(configureGeneral: o =>
		{
			o.DefaultSource = new Uri("https://test.excalibur.io");
			o.DefaultMode = mode;
		});
		_ = services.AddAzureServiceBusTransport(Name, sb => sb
			.ConnectionString("Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=test")
			.ConfigureOptions(static o => o.Sender.DefaultEntityName = "orders"));

		await using var provider = services.BuildServiceProvider();
		await provider.GetRequiredKeyedService<AzureServiceBusMessageBus>(Name)
			.PublishAsync(new BusPlaced(), BusContext(), CancellationToken.None);

		var sent = nativeSender.Sent.ShouldNotBeNull();
		AssertRegisteredEncoding(
			"Azure Service Bus", mode, sent.ContentType, sent.Body.ToArray(),
			sent.ApplicationProperties.Select(p => new KeyValuePair<string, string>(p.Key, p.Value?.ToString() ?? string.Empty)));
	}

	/// <summary>The same property for the bus the Google Pub/Sub registration builds.</summary>
	[Theory]
	[InlineData(CloudEventMode.Structured)]
	[InlineData(CloudEventMode.Binary)]
	public async Task Publish_the_registered_CloudEvent_encoding_through_the_bus_Google_PubSub_registers(CloudEventMode mode)
	{
		var publisher = new CapturingTopicPublisher();

		var services = NewBusServices();
		_ = services.AddKeyedSingleton<PublisherClient>(Name, publisher);
		_ = services.AddCloudEventsForPubSub(configureGeneral: o =>
		{
			o.DefaultSource = new Uri("https://test.excalibur.io");
			o.DefaultMode = mode;
		});
		_ = services.AddGooglePubSubTransport(Name, pubsub => pubsub.ProjectId("test-project").TopicId("test-topic"));

		await using var provider = services.BuildServiceProvider();
		await provider.GetRequiredKeyedService<GooglePubSubMessageBus>(Name)
			.PublishAsync(new BusPlaced(), BusContext(), CancellationToken.None);

		var sent = publisher.Sent.ShouldNotBeNull();
		AssertRegisteredEncoding(
			"Google Pub/Sub", mode, sent.Attributes.GetValueOrDefault("content-type"), sent.Data.ToByteArray(), sent.Attributes);
	}

	private const string BusPlacedName = "tests.sendpath.bus-placed";

	[MessageName(BusPlacedName)]
	private sealed class BusPlaced : IDispatchEvent;

	private static ServiceCollection NewBusServices()
	{
		var serializer = A.Fake<IPayloadSerializer>();
		_ = A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns("{}"u8.ToArray());

		var services = NewServices();
		_ = services.AddSingleton(serializer);
		_ = services.AddSingleton(TestCloudEventSerializers.Reflection);
		return services;
	}

	private static MessageContext BusContext() =>
		new() { MessageId = "message-1", CorrelationId = "correlation-1", CausationId = "parent-message-0" };

	// Structured mode is told from the default envelope by its media type and its JSON "type". In binary mode
	// the default envelope also writes CloudEvents attributes, type included, so the discriminator there is the
	// message's CAUSE: the registered encoding carries it as a CloudEvents attribute and the default one does not.
	private static void AssertRegisteredEncoding(
		string transport, CloudEventMode mode, string? contentType, byte[] body, IEnumerable<KeyValuePair<string, string>> metadata)
	{
		if (mode == CloudEventMode.Structured)
		{
			_ = contentType.ShouldNotBeNull($"{transport}: no content type reached the wire");
			contentType.ShouldStartWith(StructuredContentType, Case.Insensitive, $"{transport}: the bus published its default envelope");
			using var document = JsonDocument.Parse(body);
			document.RootElement.GetProperty("type").GetString().ShouldBe(BusPlacedName);
			return;
		}

		metadata.ShouldContain(
			entry => entry.Value == "parent-message-0"
				&& (entry.Key.StartsWith("ce", StringComparison.OrdinalIgnoreCase) || entry.Key.StartsWith("cloudEvents", StringComparison.OrdinalIgnoreCase)),
			$"{transport}: no CloudEvents attribute carries the message's cause; the bus published its default envelope. "
			+ $"Attributes: {string.Join(", ", metadata.Select(m => m.Key + "=" + m.Value))}");
	}

	/// <summary>A Pub/Sub topic publisher that records the published message.</summary>
	private sealed class CapturingTopicPublisher : PublisherClient
	{
		public PubsubMessage? Sent { get; private set; }

		public override Task<string> PublishAsync(PubsubMessage message)
		{
			Sent = message;
			return Task.FromResult("1");
		}
	}

	private static ServiceCollection NewServices()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		return services;
	}

	private static async Task<SendResult> SendAsync(ServiceCollection services)
	{
		await using var provider = services.BuildServiceProvider();

		var message = TransportMessage.FromString("the caller's own body");
		message.ContentType = "text/plain";
		message.Properties["x-client"] = "checkout";

		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Id = "evt-1",
			Type = "order.placed",
			Source = new Uri("urn:orders"),
			DataContentType = "text/plain",
			Data = "hello",
		};

		return await provider.GetRequiredKeyedService<ITransportSender>(Name)
			.SendAsync(message.WithCloudEvent(cloudEvent), CancellationToken.None);
	}

	private static void AssertEmitted(
		string transport,
		byte[] body,
		string? contentType,
		IEnumerable<KeyValuePair<string, string>> metadata)
	{
		var entries = metadata.ToList();

		entries.ShouldNotContain(
			entry => string.Equals(entry.Key, Marker, StringComparison.OrdinalIgnoreCase),
			$"{transport}: the in-process CloudEvent marker reached the wire as a property");
		entries.ShouldNotContain(
			entry => entry.Value.Contains(MarkerTypeName, StringComparison.Ordinal),
			$"{transport}: a CLR type name was published where a CloudEvent was requested");
		entries.ShouldContain(
			entry => entry.Key == "x-client" && entry.Value == "checkout",
			$"{transport}: the caller's own property must still travel");

		_ = contentType.ShouldNotBeNull($"{transport}: no content type reached the wire");
		contentType.ShouldStartWith(
			StructuredContentType,
			Case.Insensitive,
			$"{transport}: structured mode is identified by its media type and the receiver decodes on it");

		using var document = JsonDocument.Parse(body);
		var root = document.RootElement;
		root.GetProperty("specversion").GetString().ShouldBe("1.0");
		root.GetProperty("id").GetString().ShouldBe("evt-1");
		root.GetProperty("type").GetString().ShouldBe("order.placed");
		root.GetProperty("source").GetString().ShouldBe("urn:orders");
		root.GetProperty("data").GetString().ShouldBe("hello");
	}

	// Hand-written over the SDK's virtual members rather than faked, so no non-virtual SDK overload can be
	// intercepted by accident. Each captures what the transport handed to the broker client.

	/// <summary>A Pub/Sub publisher client that records the published message.</summary>
	private sealed class CapturingPublisher : PublisherServiceApiClient
	{
		public PubsubMessage? Sent { get; private set; }

		public override Task<PublishResponse> PublishAsync(PublishRequest request, CallSettings? callSettings = null)
		{
			Sent = request.Messages.Single();
			return Task.FromResult(new PublishResponse { MessageIds = { "1" } });
		}
	}

	/// <summary>A Service Bus sender that records the sent message.</summary>
	private sealed class CapturingSender : ServiceBusSender
	{
		public ServiceBusMessage? Sent { get; private set; }

		public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
		{
			Sent = message;
			return Task.CompletedTask;
		}

		public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
	}

	/// <summary>A Service Bus client whose only job is to hand out the capturing sender.</summary>
	private sealed class SenderClient(ServiceBusSender sender) : ServiceBusClient
	{
		public override ServiceBusSender CreateSender(string queueOrTopicName) => sender;
	}
}
