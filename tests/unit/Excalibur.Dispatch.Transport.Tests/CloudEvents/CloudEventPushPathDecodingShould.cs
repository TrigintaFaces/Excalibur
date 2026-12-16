// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task
#pragma warning disable CS8620 // Nullability mismatch in FakeItEasy ReturnsLazily for nullable ConsumeResult

using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Amazon.SQS;
using Amazon.SQS.Model;

using Azure.Messaging.ServiceBus;

using CloudNative.CloudEvents;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Grpc;
using Excalibur.Dispatch.Transport.Kafka;

using Google.Cloud.PubSub.V1;
using Google.Protobuf;

using Grpc.Net.Client;

using RabbitMQ.Client;

using KafkaConsumeResult = Confluent.Kafka.ConsumeResult<string, byte[]>;
using RabbitMqBasicProperties = RabbitMQ.Client.BasicProperties;
using Encoding = System.Text.Encoding;
using Headers = Confluent.Kafka.Headers;
using SqsMessage = Amazon.SQS.Model.Message;

namespace Excalibur.Dispatch.Transport.Tests.CloudEvents;

/// <summary>
/// Binds inbound CloudEvents decoding on the PUSH path, one transport at a time: the keyed subscriber a
/// consumer resolves hands its handler a message whose decoded event is readable through the public
/// accessor.
/// </summary>
/// <remarks>
/// <para>
/// Each arm builds the container through that transport's production registration, resolves the keyed
/// <see cref="ITransportSubscriber"/>, and plays the broker through a fake innermost client. The assertion
/// is on what the handler observes, never on which decorator type was registered.
/// </para>
/// <para>
/// No arm connects to a broker. What a real broker does to the content type or the body in transit is
/// outside what these arms measure.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class CloudEventPushPathDecodingShould
{
	private const string Name = "ce-push";
	private const string StructuredContentType = "application/cloudevents+json";
	private const string StructuredJson =
		"""{"specversion":"1.0","id":"evt-1","type":"order.placed","source":"urn:orders","data":"hello"}""";

	private static readonly byte[] StructuredBody = Encoding.UTF8.GetBytes(StructuredJson);
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

	[Fact]
	public async Task Decode_for_the_handler_on_Kafka()
	{
		using var cts = new CancellationTokenSource();
		var delivered = false;
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		_ = A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._)).ReturnsLazily(() =>
		{
			if (delivered)
			{
				cts.Cancel();
				return null;
			}

			delivered = true;
			return new KafkaConsumeResult
			{
				Topic = Name,
				Partition = new Partition(0),
				Offset = new Offset(10),
				Message = new Message<string, byte[]>
				{
					Key = "k",
					Value = StructuredBody,
					Headers = new Headers { { "content-type", Encoding.UTF8.GetBytes(StructuredContentType) } },
				},
			};
		});

		var services = NewServices();
		_ = services.AddSingleton(consumer);
		_ = services.AddKafkaTransport(Name, _ => { });
		_ = services.Configure<KafkaOptions>(Name, options => options.Topic = Name);

		await using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<KafkaPartitionProgress>()
			.OnPartitionsAssigned([new TopicPartition(Name, new Partition(0))]);

		var seen = new Observation();
		await RunToCancellationAsync(
			provider.GetRequiredKeyedService<ITransportSubscriber>(Name).SubscribeAsync(seen.Handle, cts.Token));

		seen.ShouldHaveDecoded("Kafka");
	}

	[Fact]
	public async Task Decode_for_the_handler_on_RabbitMQ()
	{
		using var cts = new CancellationTokenSource();
		var consuming = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
		var channel = A.Fake<IChannel>();
		_ = A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._, A<bool>._, A<string>._, A<bool>._, A<bool>._,
				A<IDictionary<string, object?>>._, A<IAsyncBasicConsumer>._, A<CancellationToken>._))
			.Invokes(call => consuming.TrySetResult(call.GetArgument<IAsyncBasicConsumer>(6)!))
			.Returns(Task.FromResult("consumer-tag"));

		var services = NewServices();
		_ = services.AddKeyedSingleton(Name + ":subscriber-qos", channel);
		_ = services.AddRabbitMQTransport(Name, rmq => rmq.HostName("localhost").Credentials("guest", "guest"));

		await using var provider = services.BuildServiceProvider();
		var seen = new Observation();
		var subscription = provider.GetRequiredKeyedService<ITransportSubscriber>(Name)
			.SubscribeAsync(seen.Handle, cts.Token);

		var consumer = await consuming.Task.WaitAsync(Patience);
		await consumer.HandleBasicDeliverAsync(
			"consumer-tag", 1, false, string.Empty, Name,
			new RabbitMqBasicProperties { MessageId = "m-1", ContentType = StructuredContentType },
			StructuredBody,
			CancellationToken.None);

		await cts.CancelAsync();
		await RunToCancellationAsync(subscription);

		seen.ShouldHaveDecoded("RabbitMQ");
	}

	[Fact]
	public async Task Decode_for_the_handler_on_Google_PubSub()
	{
		using var cts = new CancellationTokenSource();
		var client = new DrivenSubscriber();
		var pulling = client.Pulling;

		var services = NewServices();
		_ = services.AddSingleton<SubscriberClient>(client);
		_ = services.AddGooglePubSubTransport(Name, pubsub =>
			pubsub.ProjectId("test-project").SubscriptionId("test-subscription"));

		await using var provider = services.BuildServiceProvider();
		var seen = new Observation();
		var subscription = provider.GetRequiredKeyedService<ITransportSubscriber>(Name)
			.SubscribeAsync(seen.Handle, cts.Token);

		var broker = await pulling.Task.WaitAsync(Patience);
		_ = await broker(
			new PubsubMessage
			{
				MessageId = "m-1",
				Data = ByteString.CopyFrom(StructuredBody),
				Attributes = { ["content-type"] = StructuredContentType },
			},
			CancellationToken.None);

		await cts.CancelAsync();
		await RunToCancellationAsync(subscription);

		seen.ShouldHaveDecoded("Google Pub/Sub");
	}

	[Fact]
	public async Task Decode_for_the_handler_on_Azure_Service_Bus()
	{
		using var cts = new CancellationTokenSource();
		var processor = new DrivenProcessor();
		var client = new ProcessorClient(processor);

		var services = NewServices();
		_ = services.AddKeyedSingleton<ServiceBusClient>(Name, client);
		_ = services.AddAzureServiceBusTransport(Name, sb => sb.ConnectionString(
			"Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=test"));

		await using var provider = services.BuildServiceProvider();
		var seen = new Observation();
		var subscription = provider.GetRequiredKeyedService<ITransportSubscriber>(Name)
			.SubscribeAsync(seen.Handle, cts.Token);

		await processor.Started.Task.WaitAsync(Patience);
		await processor.DeliverAsync(new ProcessMessageEventArgs(
			ServiceBusModelFactory.ServiceBusReceivedMessage(
				body: new BinaryData(StructuredBody), messageId: "m-1", contentType: StructuredContentType),
			new InertReceiver(),
			CancellationToken.None));

		await cts.CancelAsync();
		await RunToCancellationAsync(subscription);

		seen.ShouldHaveDecoded("Azure Service Bus");
	}

	[Fact]
	public async Task Decode_for_the_handler_on_AWS_SQS()
	{
		using var cts = new CancellationTokenSource();
		var delivered = false;
		var sqs = A.Fake<IAmazonSQS>();
		_ = A.CallTo(() => sqs.ReceiveMessageAsync(A<ReceiveMessageRequest>._, A<CancellationToken>._)).ReturnsLazily(() =>
		{
			if (delivered)
			{
				cts.Cancel();
				return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
			}

			delivered = true;
			return Task.FromResult(new ReceiveMessageResponse
			{
				Messages =
				[
					new SqsMessage
					{
						MessageId = "m-1",
						ReceiptHandle = "r-1",
						Body = StructuredJson,
						MessageAttributes = new Dictionary<string, MessageAttributeValue>
						{
							["content-type"] = new() { DataType = "String", StringValue = StructuredContentType },
						},
					},
				],
			});
		});

		var services = NewServices();
		_ = services.AddKeyedSingleton(Name, sqs);
		_ = services.AddAwsSqsTransport(Name, transport => transport.UseRegion("us-east-1"));

		await using var provider = services.BuildServiceProvider();
		var seen = new Observation();
		await RunToCancellationAsync(
			provider.GetRequiredKeyedService<ITransportSubscriber>(Name).SubscribeAsync(seen.Handle, cts.Token));

		seen.ShouldHaveDecoded("AWS SQS");
	}

	[Fact]
	public async Task Decode_for_the_handler_on_Grpc()
	{
		var frame = GrpcFrame(GrpcTransportMarshaller.ReceivedMessageMarshaller.Serializer(new GrpcReceivedMessage
		{
			Id = "m-1",
			Body = Convert.ToBase64String(StructuredBody),
			ContentType = StructuredContentType,
		}));

		var services = NewServices();
		_ = services.AddKeyedSingleton(Name, GrpcChannel.ForAddress(
			"http://localhost", new GrpcChannelOptions { HttpHandler = new SingleFrameHandler(frame) }));
		_ = services.AddGrpcTransport(Name, options => options.ServerAddress = "http://localhost");

		await using var provider = services.BuildServiceProvider();
		var seen = new Observation();
		await RunToCancellationAsync(
			provider.GetRequiredKeyedService<ITransportSubscriber>(Name).SubscribeAsync(seen.Handle, CancellationToken.None));

		seen.ShouldHaveDecoded("gRPC");
	}

	private static ServiceCollection NewServices()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		return services;
	}

	private static async Task RunToCancellationAsync(Task subscription)
	{
		try
		{
			await subscription.WaitAsync(Patience);
		}
		catch (OperationCanceledException)
		{
			// The subscription was ended by its own token; that is how these arms stop it.
		}
	}

	private static byte[] GrpcFrame(byte[] payload)
	{
		var frame = new byte[payload.Length + 5];
		System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), (uint)payload.Length);
		payload.CopyTo(frame, 5);
		return frame;
	}

	/// <summary>Records what the handler was handed.</summary>
	private sealed class Observation
	{
		private TransportReceivedMessage? _message;

		public Task<MessageAction> Handle(TransportReceivedMessage message, CancellationToken cancellationToken)
		{
			_message = message;
			return Task.FromResult(MessageAction.Acknowledge);
		}

		public void ShouldHaveDecoded(string transport)
		{
			var message = _message.ShouldNotBeNull(
				$"{transport}: the handler was never invoked, so this arm measured nothing");

			message.TryGetCloudEvent(out var cloudEvent).ShouldBeTrue(
				$"{transport}: a structured CloudEvent reached a push handler with no decoded event attached, "
				+ "so the handler cannot tell it from ordinary traffic");
			cloudEvent!.Id.ShouldBe("evt-1");
			cloudEvent.Type.ShouldBe("order.placed");
			cloudEvent.SpecVersion.ShouldBe(CloudEventsSpecVersion.V1_0);
			message.TryGetCloudEventDecodeError(out _).ShouldBeFalse();
			message.Body.ToArray().ShouldBe(StructuredBody, "decoding attaches to the message; the body stays the wire body");
		}
	}

	/// <summary>A Pub/Sub streaming subscriber that hands the transport's handler to the test.</summary>
	/// <remarks>
	/// Hand-written over the SDK's abstract members rather than faked, so no non-virtual SDK overload can be
	/// intercepted by accident.
	/// </remarks>
	private sealed class DrivenSubscriber : SubscriberClient
	{
		public TaskCompletionSource<Func<PubsubMessage, CancellationToken, Task<Reply>>> Pulling { get; } =
			new(TaskCreationOptions.RunContinuationsAsynchronously);

		public override Task StartAsync(Func<PubsubMessage, CancellationToken, Task<Reply>> handlerAsync)
		{
			_ = Pulling.TrySetResult(handlerAsync);
			return Task.CompletedTask;
		}

		public override Task StopAsync(CancellationToken hardStopToken) => Task.CompletedTask;
	}

	/// <summary>A Service Bus client whose only job is to hand out the driven processor.</summary>
	private sealed class ProcessorClient(ServiceBusProcessor processor) : ServiceBusClient
	{
		public override ServiceBusProcessor CreateProcessor(string queueName, ServiceBusProcessorOptions options) => processor;
	}

	/// <summary>A receiver the event arguments carry; settling through it succeeds without a broker.</summary>
	private sealed class InertReceiver : ServiceBusReceiver
	{
		public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
			Task.CompletedTask;

		public override Task AbandonMessageAsync(
			ServiceBusReceivedMessage message,
			IDictionary<string, object>? propertiesToModify = null,
			CancellationToken cancellationToken = default) => Task.CompletedTask;

		public override Task DeadLetterMessageAsync(
			ServiceBusReceivedMessage message,
			IDictionary<string, object>? propertiesToModify = null,
			CancellationToken cancellationToken = default) => Task.CompletedTask;

		public override Task DeadLetterMessageAsync(
			ServiceBusReceivedMessage message,
			string deadLetterReason,
			string? deadLetterErrorDescription = null,
			CancellationToken cancellationToken = default) => Task.CompletedTask;
	}

	/// <summary>A processor the test delivers through, standing in for the broker's push.</summary>
	private sealed class DrivenProcessor : ServiceBusProcessor
	{
		public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task DeliverAsync(ProcessMessageEventArgs args) => OnProcessMessageAsync(args);

		public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
		{
			_ = Started.TrySetResult();
			return Task.CompletedTask;
		}

		public override Task StopProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

		public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
	}

	/// <summary>Answers every call with one length-prefixed gRPC message and a successful status.</summary>
	private sealed class SingleFrameHandler(byte[] frame) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var response = new HttpResponseMessage(HttpStatusCode.OK)
			{
				RequestMessage = request,
				Version = request.Version,
				Content = new ByteArrayContent(frame),
			};
			response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
			response.TrailingHeaders.Add("grpc-status", "0");
			return Task.FromResult(response);
		}
	}
}
