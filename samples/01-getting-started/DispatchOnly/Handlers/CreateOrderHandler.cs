// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using DispatchMinimal.Messages;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace DispatchMinimal.Handlers;

/// <summary>
/// Handles CreateOrderCommand - creates a new order and returns the order ID.
/// </summary>
public sealed class CreateOrderHandler(OrderStore store) : IActionHandler<CreateOrderCommand, Guid>
{
	public ValueTask<Guid> HandleAsync(CreateOrderCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		var orderId = Guid.NewGuid();
		store.Orders[orderId] = new OrderDto(orderId, action.ProductId, action.Quantity, "Created");

		Console.WriteLine($"[CreateOrderHandler] Created order {orderId}");
		Console.WriteLine($"  Product: {action.ProductId}");
		Console.WriteLine($"  Quantity: {action.Quantity}");

		return ValueTask.FromResult(orderId);
	}
}
