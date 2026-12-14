// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>
/// What a handler receives when a message serialized at an older version arrives from a transport, an
/// upcaster to the current version is registered, and only the current version has a handler: the state of
/// a consumer that deployed version 2 while version 1 messages were still queued.
/// </summary>
public sealed partial class TransportInboundPumpShould
{
	/// <summary>
	/// The bus decorator is the shipped opt-in for upcasting integration events, so the arm runs with and
	/// without it: it must not be what decides whether a received event is upcast.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Hand_the_current_version_handler_an_event_that_arrived_at_an_older_version(bool withBusDecorator)
	{
		var probe = new UpcastProbe();
		await using var host = await PumpHost.StartAsync(configure: s => Versioned(s, probe, withBusDecorator));
		host.Receiver.Enqueue(host.Message(new OrderShippedV1 { OrderId = "o-1" }, id: "u-1"));

		await host.Receiver.WaitForSettlementAsync("u-1");

		// One string, so a failure shows the settlement beside what the handler saw: an acknowledgement with
		// no handler invocation is the outcome nothing downstream can detect.
		$"{host.Receiver.Outcome("u-1")} [{string.Join(",", probe.Seen)}]".ShouldBe("ack [event-v2:o-1/unknown]");
	}

	[Fact]
	public async Task Hand_the_current_version_handler_an_action_that_arrived_at_an_older_version()
	{
		var probe = new UpcastProbe();
		await using var host = await PumpHost.StartAsync(maxAttempts: 1, configure: s => Versioned(s, probe, withBusDecorator: false));
		var message = host.Message(new ReserveStockV1 { Sku = "s-1" }, id: "u-2");
		message.DeliveryCount = 1;
		host.Receiver.Enqueue(message);

		await host.Receiver.WaitForSettlementAsync("u-2");

		$"{host.Receiver.Outcome("u-2")} [{string.Join(",", probe.Seen)}]".ShouldBe("ack [action-v2:s-1/1]");
	}

	/// <summary>
	/// LIVENESS: a message already at the current version reaches its handler as it was sent, with upcasters
	/// registered for its type.
	/// </summary>
	[Fact]
	public async Task Hand_the_handler_a_current_version_message_as_it_was_sent()
	{
		var probe = new UpcastProbe();
		await using var host = await PumpHost.StartAsync(configure: s => Versioned(s, probe, withBusDecorator: false));
		host.Receiver.Enqueue(host.Message(new OrderShippedV2 { OrderId = "o-2", Carrier = "post" }, id: "u-3"));

		await host.Receiver.WaitForSettlementAsync("u-3");

		$"{host.Receiver.Outcome("u-3")} [{string.Join(",", probe.Seen)}]".ShouldBe("ack [event-v2:o-2/post]");
	}

	/// <summary>
	/// SAFETY. Deduplication identifies a message as it arrived, not as it was upcast. The upcaster here gives
	/// the current-version event a NEW identifier, as one that constructs its result from scratch does, and
	/// the same older-version event still runs the handler once across two deliveries. RED input: upcasting
	/// before the inbox, which then reads a different identifier on every delivery and never deduplicates.
	/// </summary>
	[Fact]
	public async Task Run_the_current_version_handler_once_for_an_older_version_event_delivered_twice()
	{
		var probe = new UpcastProbe();
		await using var host = await PumpHost.StartAsync(configure: s =>
		{
			Versioned(s, probe, withBusDecorator: false);
			_ = s.AddDispatch(static d => _ = d.UseInbox());
		});
		host.Receiver.Enqueue(host.Message(new OrderPaidV1 { EventId = "e-6", OrderId = "o-6" }, id: "u-6a"));
		await host.Receiver.WaitForSettlementAsync("u-6a");
		host.Receiver.Enqueue(host.Message(new OrderPaidV1 { EventId = "e-6", OrderId = "o-6" }, id: "u-6b"));
		await host.Receiver.WaitForSettlementAsync("u-6b");

		$"{host.Receiver.Outcome("u-6a")}/{host.Receiver.Outcome("u-6b")} [{string.Join(",", probe.Seen)}]".ShouldBe("ack/ack [paid-v2:o-6]");
	}

	/// <summary>
	/// An upcaster that throws fails the delivery like a handler that throws: it is requeued, and dead-lettered
	/// at the attempt limit, and never acknowledged. RED input: the fault swallowed, or the message
	/// acknowledged with no handler run.
	/// </summary>
	[Fact]
	public async Task Requeue_then_dead_letter_an_event_whose_upcaster_throws()
	{
		var probe = new UpcastProbe();
		await using var host = await PumpHost.StartAsync(maxAttempts: 2, configure: s => Versioned(s, probe, withBusDecorator: false, throwingUpcaster: true));
		var first = host.Message(new OrderShippedV1 { OrderId = "o-5" }, id: "u-5");
		first.DeliveryCount = 1;
		host.Receiver.Enqueue(first);
		host.Clock.Advance(TimeSpan.FromSeconds(1));
		for (var i = 0; i < 100 && host.Receiver.Outcome("u-5") is null; i++)
		{
			await Task.Delay(20);
			host.Clock.Advance(TimeSpan.FromSeconds(1));
		}

		host.Receiver.Outcome("u-5").ShouldBe("requeue");

		var second = host.Message(new OrderShippedV1 { OrderId = "o-5" }, id: "u-5");
		second.DeliveryCount = 2;
		host.Receiver.Enqueue(second);
		await host.Receiver.WaitForSettlementAsync("u-5", count: 2);

		$"{host.Receiver.Outcome("u-5")} [{string.Join(",", probe.Seen)}]".ShouldBe("dead-letter []");
	}

	private static void Versioned(IServiceCollection services, UpcastProbe probe, bool withBusDecorator, bool throwingUpcaster = false)
	{
		MessageTypeRegistry.RegisterType<OrderShippedV1>();
		MessageTypeRegistry.RegisterType<OrderShippedV2>();
		MessageTypeRegistry.RegisterType<ReserveStockV1>();
		MessageTypeRegistry.RegisterType<ReserveStockV2>();
		MessageTypeRegistry.RegisterType<OrderPaidV1>();
		MessageTypeRegistry.RegisterType<OrderPaidV2>();
		_ = services.AddSingleton(probe);
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<OrderShippedV2, OrderShippedV2Handler>();
		_ = services.AddScoped<IEventHandler<OrderShippedV2>, OrderShippedV2Handler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ReserveStockV2, ReserveStockV2Handler>();
		_ = services.AddScoped<IActionHandler<ReserveStockV2>, ReserveStockV2Handler>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<OrderPaidV2, OrderPaidV2Handler>();
		_ = services.AddScoped<IEventHandler<OrderPaidV2>, OrderPaidV2Handler>();
		_ = services.AddMessageUpcasting(b => b
			.RegisterUpcaster(new OrderShippedUpcaster { Throw = throwingUpcaster })
			.RegisterUpcaster(new ReserveStockUpcaster())
			.RegisterUpcaster(new OrderPaidUpcaster()));
		if (withBusDecorator)
		{
			_ = services.AddUpcastingMessageBusDecorator();
		}
	}

	internal sealed class UpcastProbe
	{
		public ConcurrentQueue<string> Seen { get; } = new();
	}

	[MessageName("tests.pump.order-shipped.v1")]
	internal sealed class OrderShippedV1 : IDispatchEvent, IVersionedMessage
	{
		public string OrderId { get; set; } = string.Empty;

		public int Version => 1;

		public string MessageType => "tests.pump.order-shipped";
	}

	[MessageName("tests.pump.order-shipped.v2")]
	internal sealed class OrderShippedV2 : IDispatchEvent, IVersionedMessage
	{
		public string OrderId { get; set; } = string.Empty;

		public string Carrier { get; set; } = string.Empty;

		public int Version => 2;

		public string MessageType => "tests.pump.order-shipped";
	}

	[MessageName("tests.pump.reserve-stock.v1")]
	internal sealed class ReserveStockV1 : IDispatchAction, IVersionedMessage
	{
		public string Sku { get; set; } = string.Empty;

		public int Version => 1;

		public string MessageType => "tests.pump.reserve-stock";
	}

	[MessageName("tests.pump.reserve-stock.v2")]
	internal sealed class ReserveStockV2 : IDispatchAction, IVersionedMessage
	{
		public string Sku { get; set; } = string.Empty;

		public int Quantity { get; set; }

		public int Version => 2;

		public string MessageType => "tests.pump.reserve-stock";
	}

	private sealed class OrderShippedUpcaster : IMessageUpcaster<OrderShippedV1, OrderShippedV2>
	{
		public int FromVersion => 1;

		public int ToVersion => 2;

		public bool Throw { get; init; }

		public OrderShippedV2 Upcast(OrderShippedV1 oldMessage) => Throw
			? throw new InvalidOperationException("the upcaster cannot read this message")
			: new() { OrderId = oldMessage.OrderId, Carrier = "unknown" };
	}

	private sealed class ReserveStockUpcaster : IMessageUpcaster<ReserveStockV1, ReserveStockV2>
	{
		public int FromVersion => 1;

		public int ToVersion => 2;

		public ReserveStockV2 Upcast(ReserveStockV1 oldMessage) => new() { Sku = oldMessage.Sku, Quantity = 1 };
	}

	[MessageName("tests.pump.order-paid.v1")]
	internal sealed class OrderPaidV1 : IDomainEvent, IVersionedMessage
	{
		public string EventId { get; set; } = string.Empty;

		public string OrderId { get; set; } = string.Empty;

		public DateTimeOffset OccurredAt { get; set; }

		public IDictionary<string, object>? Metadata { get; set; }

		public int Version => 1;

		public string MessageType => "tests.pump.order-paid";
	}

	[MessageName("tests.pump.order-paid.v2")]
	internal sealed class OrderPaidV2 : IDomainEvent, IVersionedMessage
	{
		public string EventId { get; set; } = string.Empty;

		public string OrderId { get; set; } = string.Empty;

		public DateTimeOffset OccurredAt { get; set; }

		public IDictionary<string, object>? Metadata { get; set; }

		public int Version => 2;

		public string MessageType => "tests.pump.order-paid";
	}

	// Builds its result from scratch, so the current-version event does not carry the received identifier.
	private sealed class OrderPaidUpcaster : IMessageUpcaster<OrderPaidV1, OrderPaidV2>
	{
		public int FromVersion => 1;

		public int ToVersion => 2;

		public OrderPaidV2 Upcast(OrderPaidV1 oldMessage) => new() { EventId = Guid.NewGuid().ToString("N"), OrderId = oldMessage.OrderId };
	}

	internal sealed class OrderPaidV2Handler(UpcastProbe probe) : IEventHandler<OrderPaidV2>
	{
		public ValueTask HandleAsync(OrderPaidV2 eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Seen.Enqueue($"paid-v2:{eventMessage.OrderId}");
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class OrderShippedV2Handler(UpcastProbe probe) : IEventHandler<OrderShippedV2>
	{
		public ValueTask HandleAsync(OrderShippedV2 eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Seen.Enqueue($"event-v2:{eventMessage.OrderId}/{eventMessage.Carrier}");
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class ReserveStockV2Handler(UpcastProbe probe) : IActionHandler<ReserveStockV2>
	{
		public ValueTask HandleAsync(ReserveStockV2 action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Seen.Enqueue($"action-v2:{action.Sku}/{action.Quantity}");
			return ValueTask.CompletedTask;
		}
	}
}
