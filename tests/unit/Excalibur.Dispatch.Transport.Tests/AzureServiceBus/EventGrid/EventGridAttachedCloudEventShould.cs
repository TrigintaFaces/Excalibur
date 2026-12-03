// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Text;
using System.Text.Json;

using Azure;
using Azure.Core.Pipeline;
using Azure.Messaging.EventGrid;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Azure;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.AzureServiceBus.EventGrid;

/// <summary>
/// A message carrying <c>WithCloudEvent(...)</c> is published to Event Grid as that CloudEvent, not as one
/// the sender builds from the message's own fields. The request body is captured from the real SDK client,
/// so what is asserted is what Event Grid would receive.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class EventGridAttachedCloudEventShould
{
	private const string Endpoint = "https://dummy-topic.westus2-1.eventgrid.azure.net/api/events";

	private sealed class CapturingHandler : HttpMessageHandler
	{
		public List<string> Bodies { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
			return new HttpResponseMessage(HttpStatusCode.OK);
		}
	}

	private static (EventGridTransportSender Sender, CapturingHandler Handler) Create(EventGridSchemaMode mode = EventGridSchemaMode.CloudEvents)
	{
		var handler = new CapturingHandler();
		var client = new EventGridPublisherClient(new Uri(Endpoint), new AzureKeyCredential("dummy-key"),
			new EventGridPublisherClientOptions { Transport = new HttpClientTransport(new HttpClient(handler)) });
		var options = Microsoft.Extensions.Options.Options.Create(new EventGridTransportOptions
		{
			TopicEndpoint = Endpoint,
			SchemaMode = mode,
			DefaultEventSource = "/framework-default",
			DefaultEventType = "framework.default",
		});
		return (new EventGridTransportSender(client, options, NullLogger<EventGridTransportSender>.Instance), handler);
	}

	private static CloudEvent Attached()
	{
		var cloudEvent = new CloudEvent
		{
			Id = "consumer-id",
			Type = "com.example.order.placed",
			Source = new Uri("https://example.test/orders"),
			Subject = "order/42",
			DataContentType = "application/json",
			Time = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero),
			Data = JsonDocument.Parse("""{"orderId":42}""").RootElement.Clone(),
		};
		cloudEvent[CloudEventAttribute.CreateExtension("partitionkey", CloudEventAttributeType.String)] = "customer-7";
		return cloudEvent;
	}

	private static TransportMessage Message() => new()
	{
		Id = "transport-id",
		Body = Encoding.UTF8.GetBytes("original body"),
		MessageType = "transport.type",
	};

	[Fact]
	public async Task Publish_the_attached_cloud_event()
	{
		var (sender, handler) = Create();

		var result = await sender.SendAsync(Message().WithCloudEvent(Attached()), CancellationToken.None);

		result.IsSuccess.ShouldBeTrue();
		using var published = JsonDocument.Parse(handler.Bodies.ShouldHaveSingleItem());
		var root = published.RootElement[0];
		root.GetProperty("id").GetString().ShouldBe("consumer-id");
		root.GetProperty("type").GetString().ShouldBe("com.example.order.placed");
		root.GetProperty("source").GetString().ShouldBe("https://example.test/orders");
		root.GetProperty("subject").GetString().ShouldBe("order/42");
		root.GetProperty("datacontenttype").GetString().ShouldBe("application/json");
		root.GetProperty("partitionkey").GetString().ShouldBe("customer-7");
		root.GetProperty("data").GetProperty("orderId").GetInt32().ShouldBe(42);
	}

	[Fact]
	public async Task Publish_attached_cloud_events_in_a_batch()
	{
		var (sender, handler) = Create();

		var result = await sender.SendBatchAsync([Message().WithCloudEvent(Attached()), Message()], CancellationToken.None);

		result.SuccessCount.ShouldBe(2);
		using var published = JsonDocument.Parse(handler.Bodies.ShouldHaveSingleItem());
		published.RootElement[0].GetProperty("id").GetString().ShouldBe("consumer-id");
		published.RootElement[1].GetProperty("id").GetString().ShouldBe("transport-id");
	}

	/// <summary>
	/// LIVENESS: a message without an attached event is still mapped from its own fields.
	/// </summary>
	[Fact]
	public async Task Still_map_a_message_without_an_attached_event()
	{
		var (sender, handler) = Create();

		_ = await sender.SendAsync(Message(), CancellationToken.None);

		using var published = JsonDocument.Parse(handler.Bodies.ShouldHaveSingleItem());
		published.RootElement[0].GetProperty("type").GetString().ShouldBe("transport.type");
		published.RootElement[0].GetProperty("source").GetString().ShouldBe("/framework-default");
	}

	/// <summary>
	/// An attached CloudEvent cannot be expressed in the Event Grid schema; refusing is the only honest answer.
	/// </summary>
	[Fact]
	public async Task Refuse_an_attached_cloud_event_on_the_event_grid_schema()
	{
		var (sender, handler) = Create(EventGridSchemaMode.EventGridSchema);

		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => sender.SendAsync(Message().WithCloudEvent(Attached()), CancellationToken.None));
		handler.Bodies.ShouldBeEmpty();
	}
}
