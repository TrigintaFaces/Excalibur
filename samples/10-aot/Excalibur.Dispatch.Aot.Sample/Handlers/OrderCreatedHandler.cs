// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Aot.Sample.Messages;

namespace Excalibur.Dispatch.Aot.Sample.Handlers;

/// <summary>
/// Handles order-related domain events.
/// </summary>
/// <remarks>
/// Demonstrates:
/// - Event handlers (vs command/query handlers)
/// - Multiple handlers can subscribe to the same event
/// - All discovered at compile time by source generators
/// </remarks>
public sealed class OrderCreatedHandler : IEventHandler<OrderCreatedEvent>
{
	internal static OrderCreatedEvent? LastReceived { get; private set; }

	/// <inheritdoc />
	public ValueTask HandleAsync(OrderCreatedEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		LastReceived = evt;

		Console.WriteLine("[OrderCreatedHandler] Processing OrderCreatedEvent");
		Console.WriteLine($"[OrderCreatedHandler] Order {evt.OrderId} created at {evt.OccurredAt}");
		Console.WriteLine($"[OrderCreatedHandler] Customer: {evt.CustomerId}, Amount: ${evt.TotalAmount:F2}");

		// In a real application, this could:
		// - Update read models
		// - Send notifications
		// - Trigger downstream processes
		// - Update analytics

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Additional event handler for order analytics.
/// Demonstrates multiple handlers for the same event.
/// </summary>
public sealed class OrderAnalyticsHandler : IEventHandler<OrderCreatedEvent>
{
	internal static OrderCreatedEvent? LastReceived { get; private set; }

	/// <inheritdoc />
	public ValueTask HandleAsync(OrderCreatedEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		LastReceived = evt;

		Console.WriteLine($"[OrderAnalyticsHandler] Recording analytics for order {evt.OrderId}");

		// In a real application, this could:
		// - Update metrics
		// - Record to analytics store
		// - Calculate running totals

		return ValueTask.CompletedTask;
	}
}
