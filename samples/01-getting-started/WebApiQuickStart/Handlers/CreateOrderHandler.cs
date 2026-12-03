// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using GettingStarted.Messages;

namespace GettingStarted.Handlers;

/// <summary>
/// Handles the CreateOrderCommand.
/// </summary>
/// <remarks>
/// Command handlers process intent to change state and return a result.
/// This handler creates a new order and returns the generated order ID.
/// </remarks>
public sealed class CreateOrderHandler : IActionHandler<CreateOrderCommand, Guid>
{
	private readonly IOrderStore _orderStore;
	private readonly ILogger<CreateOrderHandler> _logger;

	public CreateOrderHandler(IOrderStore orderStore, ILogger<CreateOrderHandler> logger)
	{
		_orderStore = orderStore;
		_logger = logger;
	}

	public ValueTask<Guid> HandleAsync(CreateOrderCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation(
			"Creating order for product {ProductId} with quantity {Quantity}",
			action.ProductId,
			action.Quantity);

		var orderId = _orderStore.CreateOrder(action.ProductId, action.Quantity);

		_logger.LogInformation("Order {OrderId} created successfully", orderId);

		return ValueTask.FromResult(orderId);
	}
}
