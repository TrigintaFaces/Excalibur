// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text;

using Amazon.Lambda.SQSEvents;

using Azure.Messaging.ServiceBus;

using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Hosting.AwsLambda;
using Excalibur.Dispatch.Hosting.AzureFunctions;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;

using Microsoft.Azure.Functions.Worker;

namespace Excalibur.Dispatch.Hosting.Serverless.Tests;

/// <summary>
/// A message trigger's batch reaches its handlers through the inbound dispatcher, resolved from a real
/// container, and each message is settled through the trigger by the dispatcher's verdict.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class TriggerInboundDispatchShould
{
	private const string Endpoint = "orders";

	[Fact]
	public async Task Report_only_the_unfinished_SQS_messages_as_batch_item_failures()
	{
		await using var host = new Host();
		var sqsEvent = new SQSEvent
		{
			Records =
			[
				host.Sqs("ok-1"),
				host.Sqs("fail-1"),
				host.Sqs("ok-2"),
			],
		};

		var response = await host.Dispatcher.DispatchAsync(sqsEvent, CancellationToken.None);

		response.BatchItemFailures.Select(f => f.ItemIdentifier).ShouldBe(["sqs-fail-1"]);
		host.Handled.ShouldBe(["ok-1", "ok-2"], ignoreOrder: true);
	}

	[Fact]
	public async Task Report_every_later_message_of_a_FIFO_group_after_one_fails()
	{
		await using var host = new Host();
		var sqsEvent = new SQSEvent
		{
			Records = [host.Sqs("fail-g", group: "g"), host.Sqs("ok-g", group: "g")],
		};

		var response = await host.Dispatcher.DispatchAsync(sqsEvent, CancellationToken.None);

		response.BatchItemFailures.Select(f => f.ItemIdentifier).ShouldBe(["sqs-fail-g", "sqs-ok-g"]);
		host.Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Complete_abandon_and_dead_letter_Service_Bus_messages_by_the_dispatchers_verdict()
	{
		await using var host = new Host(maxAttempts: 2);
		var ok = host.ServiceBus("ok-1", deliveryCount: 1);
		var retry = host.ServiceBus("fail-1", deliveryCount: 1);
		var exhausted = host.ServiceBus("fail-2", deliveryCount: 2);
		var actions = A.Fake<ServiceBusMessageActions>();

		await host.Dispatcher.DispatchAsync([ok, retry, exhausted], actions, CancellationToken.None);

		A.CallTo(() => actions.CompleteMessageAsync(ok, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => actions.AbandonMessageAsync(retry, A<IDictionary<string, object>>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => actions.DeadLetterMessageAsync(exhausted, A<Dictionary<string, object>>._, A<string>._, A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => actions.CompleteMessageAsync(retry, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => actions.CompleteMessageAsync(exhausted, A<CancellationToken>._)).MustNotHaveHappened();
	}

	/// <summary>
	/// A CloudEvent that arrives through the Service Bus trigger reaches its handler, in structured and in
	/// binary mode. The pull and push receive paths decode a CloudEvent before the message is processed; the
	/// trigger path builds the message itself and must do the same. RED input: no decoding on the trigger path,
	/// which leaves a structured event with no message type and dead-letters it.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Hand_a_CloudEvent_from_the_Service_Bus_trigger_to_its_handler(bool structured)
	{
		await using var host = new Host();
		var message = structured
			? ServiceBusModelFactory.ServiceBusReceivedMessage(
				body: new BinaryData(Encoding.UTF8.GetBytes(StructuredEvent("ce-sb-1"))),
				messageId: "sb-ce-1",
				contentType: "application/cloudevents+json",
				deliveryCount: 1)
			: ServiceBusModelFactory.ServiceBusReceivedMessage(
				body: new BinaryData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new PlaceOrder("ce-sb-1")))),
				messageId: "sb-ce-1",
				contentType: "application/json",
				properties: new Dictionary<string, object>(StringComparer.Ordinal)
				{
					["cloudEvents_specversion"] = "1.0",
					["cloudEvents_id"] = "evt-1",
					["cloudEvents_source"] = "urn:tests",
					["cloudEvents_type"] = "tests.trigger.place-order",
				},
				deliveryCount: 1);
		var actions = A.Fake<ServiceBusMessageActions>();

		await host.Dispatcher.DispatchAsync([message], actions, CancellationToken.None);

		host.Handled.ShouldBe(["ce-sb-1"]);
		A.CallTo(() => actions.CompleteMessageAsync(message, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	/// <summary>The same property for the SQS trigger, whose binding carries binary-mode attributes as <c>ce-</c>.</summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Hand_a_CloudEvent_from_the_SQS_trigger_to_its_handler(bool structured)
	{
		await using var host = new Host();
		var record = new SQSEvent.SQSMessage
		{
			MessageId = "sqs-ce-1",
			Body = structured ? StructuredEvent("ce-sqs-1") : System.Text.Json.JsonSerializer.Serialize(new PlaceOrder("ce-sqs-1")),
			Attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["ApproximateReceiveCount"] = "1" },
			MessageAttributes = structured
				? Attributes(("content-type", "application/cloudevents+json"))
				: Attributes(
					("content-type", "application/json"),
					("ce-specversion", "1.0"),
					("ce-id", "evt-1"),
					("ce-source", "urn:tests"),
					("ce-type", "tests.trigger.place-order")),
		};

		var response = await host.Dispatcher.DispatchAsync(new SQSEvent { Records = [record] }, CancellationToken.None);

		host.Handled.ShouldBe(["ce-sqs-1"]);
		response.BatchItemFailures.ShouldBeEmpty();
	}

	/// <summary>
	/// A structured CloudEvent whose body is not a CloudEvent is dead-lettered, not handled and not completed.
	/// RED input: the malformed event swallowed, or the batch failing as a whole.
	/// </summary>
	[Fact]
	public async Task Dead_letter_a_malformed_CloudEvent_from_the_Service_Bus_trigger_and_still_handle_its_neighbour()
	{
		await using var host = new Host();
		var malformed = ServiceBusModelFactory.ServiceBusReceivedMessage(
			body: new BinaryData(Encoding.UTF8.GetBytes("{ this is not json")),
			messageId: "sb-bad-1",
			contentType: "application/cloudevents+json",
			deliveryCount: 1);
		var good = host.ServiceBus("ok-9", deliveryCount: 1);
		var actions = A.Fake<ServiceBusMessageActions>();

		await host.Dispatcher.DispatchAsync([malformed, good], actions, CancellationToken.None);

		host.Handled.ShouldBe(["ok-9"]);
		A.CallTo(() => actions.DeadLetterMessageAsync(malformed, A<Dictionary<string, object>>._, A<string>._, A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => actions.CompleteMessageAsync(good, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	private static string StructuredEvent(string orderId) =>
		"{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"urn:tests\",\"type\":\"tests.trigger.place-order\","
		+ "\"datacontenttype\":\"application/json\",\"data\":{\"OrderId\":\"" + orderId + "\"}}";

	private static Dictionary<string, SQSEvent.MessageAttribute> Attributes(params (string Name, string Value)[] entries) =>
		entries.ToDictionary(
			static e => e.Name,
			static e => new SQSEvent.MessageAttribute { DataType = "String", StringValue = e.Value },
			StringComparer.Ordinal);

	/// <summary>
	/// The correlation and cause a received CloudEvent carries reach the handler's context, in structured and
	/// in binary mode: the event's <c>correlationid</c> and <c>causationid</c> extension attributes are what
	/// this framework's own encoder writes. RED input: the decoded event attached to the message and its
	/// lineage never copied to the context, which breaks a correlation chain at every transport hop.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Hand_the_handler_the_correlation_and_cause_a_received_CloudEvent_carries(bool structured)
	{
		await using var host = new Host();
		var message = structured
			? ServiceBusModelFactory.ServiceBusReceivedMessage(
				body: new BinaryData(Encoding.UTF8.GetBytes(
					"{\"specversion\":\"1.0\",\"id\":\"evt-2\",\"source\":\"urn:tests\",\"type\":\"tests.trigger.place-order\","
					+ "\"correlationid\":\"corr-7\",\"causationid\":\"cause-7\","
					+ "\"datacontenttype\":\"application/json\",\"data\":{\"OrderId\":\"lineage-1\"}}")),
				messageId: "sb-lineage-1",
				contentType: "application/cloudevents+json",
				deliveryCount: 1)
			: ServiceBusModelFactory.ServiceBusReceivedMessage(
				body: new BinaryData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new PlaceOrder("lineage-1")))),
				messageId: "sb-lineage-1",
				contentType: "application/json",
				properties: new Dictionary<string, object>(StringComparer.Ordinal)
				{
					["cloudEvents_specversion"] = "1.0",
					["cloudEvents_id"] = "evt-2",
					["cloudEvents_source"] = "urn:tests",
					["cloudEvents_type"] = "tests.trigger.place-order",
					["cloudEvents_correlationid"] = "corr-7",
					["cloudEvents_causationid"] = "cause-7",
				},
				deliveryCount: 1);

		await host.Dispatcher.DispatchAsync([message], A.Fake<ServiceBusMessageActions>(), CancellationToken.None);

		host.Handled.ShouldBe(["lineage-1"]);
		host.Lineage.ShouldBe(["corr-7|cause-7"]);
	}

	[MessageName("tests.trigger.place-order")]
	internal sealed record PlaceOrder(string OrderId) : IDispatchAction;

	internal sealed class PlaceOrderHandler(Probe probe) : IActionHandler<PlaceOrder>
	{
		public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			if (action.OrderId.StartsWith("fail", StringComparison.Ordinal))
			{
				throw new TimeoutException("dependency down");
			}

			probe.Lineage.Enqueue($"{context.CorrelationId}|{context.CausationId}");
			probe.Handled.Enqueue(action.OrderId);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class Probe
	{
		public ConcurrentQueue<string> Lineage { get; } = new();

		public ConcurrentQueue<string> Handled { get; } = new();
	}

	private sealed class JsonPayloadSerializer : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);

		public T Deserialize<T>(byte[] data) => System.Text.Json.JsonSerializer.Deserialize<T>(data)!;

		public byte GetCurrentSerializerId() => 1;

		public string GetCurrentSerializerName() => "json";

		public byte[] SerializeObject(object value, Type type) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, type);

		public object DeserializeObject(byte[] data, Type type) => System.Text.Json.JsonSerializer.Deserialize(data, type)!;
	}

	private sealed class Host : IAsyncDisposable
	{
		private readonly ServiceProvider _provider;
		private readonly Probe _probe = new();

		public Host(int maxAttempts = 5)
		{
			MessageTypeRegistry.RegisterType<PlaceOrder>();
			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddSingleton(_probe);
			_ = services.AddScoped<IActionHandler<PlaceOrder>, PlaceOrderHandler>();
			_ = services.AddDispatch(_ => { });
			_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
			_ = services.AddTransportInboundDispatcher(Endpoint, o => o.MaxDeliveryAttempts = maxAttempts);
			_provider = services.BuildServiceProvider();
			Dispatcher = _provider.GetRequiredKeyedService<ITransportInboundDispatcher>(Endpoint);
		}

		public ITransportInboundDispatcher Dispatcher { get; }

		public IReadOnlyCollection<string> Handled => _probe.Handled;

		public IReadOnlyCollection<string> Lineage => _probe.Lineage;

		public SQSEvent.SQSMessage Sqs(string orderId, string? group = null)
		{
			var attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["ApproximateReceiveCount"] = "1" };
			if (group is not null)
			{
				attributes["MessageGroupId"] = group;
			}

			return new SQSEvent.SQSMessage
			{
				MessageId = $"sqs-{orderId}",
				Body = System.Text.Json.JsonSerializer.Serialize(new PlaceOrder(orderId)),
				Attributes = attributes,
				MessageAttributes = new Dictionary<string, SQSEvent.MessageAttribute>(StringComparer.Ordinal)
				{
					["message-type"] = new() { DataType = "String", StringValue = "tests.trigger.place-order" },
				},
			};
		}

		public ServiceBusReceivedMessage ServiceBus(string orderId, int deliveryCount) =>
			ServiceBusModelFactory.ServiceBusReceivedMessage(
				body: new BinaryData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new PlaceOrder(orderId)))),
				messageId: $"sb-{orderId}",
				properties: new Dictionary<string, object>(StringComparer.Ordinal) { ["message-type"] = "tests.trigger.place-order" },
				deliveryCount: deliveryCount);

		public ValueTask DisposeAsync() => _provider.DisposeAsync();
	}
}
