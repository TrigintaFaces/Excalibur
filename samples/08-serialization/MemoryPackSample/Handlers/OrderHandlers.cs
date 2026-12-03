// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using MemoryPackSample.Messages;

using Microsoft.Extensions.Logging;

namespace MemoryPackSample.Handlers;

/// <summary>
/// Handles order placed events.
/// </summary>
public sealed class OrderPlacedHandler : IEventHandler<OrderPlacedEvent>
{
	private readonly ILogger<OrderPlacedHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderPlacedHandler"/> class.
	/// </summary>
	public OrderPlacedHandler(ILogger<OrderPlacedHandler> logger) => _logger = logger;

	/// <inheritdoc/>
	public ValueTask HandleAsync(OrderPlacedEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation(
			"[Handler] Order placed: {OrderId} for customer {CustomerId}, Total: {Amount:C}, Items: {ItemCount}",
			message.OrderId,
			message.CustomerId,
			message.TotalAmount,
			message.Items.Count);

		foreach (var item in message.Items)
		{
			_logger.LogInformation(
				"  - {ProductName} (SKU: {Sku}) x{Quantity} @ {Price:C}",
				item.ProductName,
				item.ProductSku,
				item.Quantity,
				item.UnitPrice);
		}

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handles order cancelled events.
/// </summary>
public sealed class OrderCancelledHandler : IEventHandler<OrderCancelledEvent>
{
	private readonly ILogger<OrderCancelledHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderCancelledHandler"/> class.
	/// </summary>
	public OrderCancelledHandler(ILogger<OrderCancelledHandler> logger) => _logger = logger;

	/// <inheritdoc/>
	public ValueTask HandleAsync(OrderCancelledEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation(
			"[Handler] Order cancelled: {OrderId}, Reason: {Reason}, By: {CancelledBy}",
			message.OrderId,
			message.Reason,
			message.CancelledBy);

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handles order shipped events.
/// </summary>
public sealed class OrderShippedHandler : IEventHandler<OrderShippedEvent>
{
	private readonly ILogger<OrderShippedHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderShippedHandler"/> class.
	/// </summary>
	public OrderShippedHandler(ILogger<OrderShippedHandler> logger) => _logger = logger;

	/// <inheritdoc/>
	public ValueTask HandleAsync(OrderShippedEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation(
			"[Handler] Order shipped: {OrderId}, Tracking: {TrackingNumber}, Carrier: {Carrier}, ETA: {ETA}",
			message.OrderId,
			message.TrackingNumber,
			message.Carrier,
			message.EstimatedDelivery);

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handles order completed events.
/// </summary>
public sealed class OrderCompletedHandler : IEventHandler<OrderCompletedEvent>
{
	private readonly ILogger<OrderCompletedHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderCompletedHandler"/> class.
	/// </summary>
	public OrderCompletedHandler(ILogger<OrderCompletedHandler> logger) => _logger = logger;

	/// <inheritdoc/>
	public ValueTask HandleAsync(OrderCompletedEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		_logger.LogInformation(
			"[Handler] Order completed: {OrderId}, Final Amount: {Amount:C}, Completed At: {CompletedAt}",
			message.OrderId,
			message.FinalAmount,
			message.CompletedAt);

		return ValueTask.CompletedTask;
	}
}
