// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using GettingStarted.Messages;

namespace GettingStarted.Handlers;

/// <summary>
/// Handles the GetOrderQuery.
/// </summary>
/// <remarks>
/// Query handlers read data without modifying state.
/// This handler retrieves order details from the store.
/// </remarks>
public sealed class GetOrderHandler : IActionHandler<GetOrderQuery, OrderDetails?>
{
	private readonly IOrderStore _orderStore;
	private readonly ILogger<GetOrderHandler> _logger;

	public GetOrderHandler(IOrderStore orderStore, ILogger<GetOrderHandler> logger)
	{
		_orderStore = orderStore;
		_logger = logger;
	}

	public ValueTask<OrderDetails?> HandleAsync(GetOrderQuery query, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation("Retrieving order {OrderId}", query.OrderId);

		var order = _orderStore.GetOrder(query.OrderId);

		if (order is null)
		{
			_logger.LogWarning("Order {OrderId} not found", query.OrderId);
		}

		return ValueTask.FromResult(order);
	}
}
