// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Order Event Handlers

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using MultiProviderQueueProcessor.Events;
using MultiProviderQueueProcessor.Projections;

namespace MultiProviderQueueProcessor.Handlers;

/// <summary>
/// Handles order created events for read model updates.
/// </summary>
public sealed class OrderCreatedHandler(
	IOrderProjectionUpdater projectionUpdater,
	ILogger<OrderCreatedHandler> logger) : IEventHandler<OrderCreatedEvent>
{
	public async ValueTask HandleAsync(OrderCreatedEvent @event, IMessageContext context, CancellationToken cancellationToken)
	{
		logger.LogInformation(
			"Processing OrderCreatedEvent for order {OrderId}, customer {CustomerId}",
			@event.OrderId,
			@event.CustomerId);

		await projectionUpdater.CreateOrderProjectionAsync(
			@event.OrderId,
			@event.CustomerId,
			@event.TotalAmount,
			@event.Currency,
			cancellationToken);
	}
}

/// <summary>
/// Handles order item added events for read model updates.
/// </summary>
public sealed class OrderItemAddedHandler(
	IOrderProjectionUpdater projectionUpdater,
	ILogger<OrderItemAddedHandler> logger) : IEventHandler<OrderItemAddedEvent>
{
	public async ValueTask HandleAsync(OrderItemAddedEvent @event, IMessageContext context, CancellationToken cancellationToken)
	{
		logger.LogInformation(
			"Processing OrderItemAddedEvent for order {OrderId}, product {ProductId}",
			@event.OrderId,
			@event.ProductId);

		await projectionUpdater.AddOrderItemAsync(
			@event.OrderId,
			@event.ProductId,
			@event.ProductName,
			@event.Quantity,
			@event.UnitPrice,
			cancellationToken);
	}
}

/// <summary>
/// Handles order submitted events for read model updates.
/// </summary>
public sealed class OrderSubmittedHandler(
	IOrderProjectionUpdater projectionUpdater,
	ILogger<OrderSubmittedHandler> logger) : IEventHandler<OrderSubmittedEvent>
{
	public async ValueTask HandleAsync(OrderSubmittedEvent @event, IMessageContext context, CancellationToken cancellationToken)
	{
		logger.LogInformation(
			"Processing OrderSubmittedEvent for order {OrderId}",
			@event.OrderId);

		await projectionUpdater.UpdateOrderStatusAsync(
			@event.OrderId,
			"Submitted",
			cancellationToken);
	}
}

/// <summary>
/// Handles order shipped events for read model updates.
/// </summary>
public sealed class OrderShippedHandler(
	IOrderProjectionUpdater projectionUpdater,
	ILogger<OrderShippedHandler> logger) : IEventHandler<OrderShippedEvent>
{
	public async ValueTask HandleAsync(OrderShippedEvent @event, IMessageContext context, CancellationToken cancellationToken)
	{
		logger.LogInformation(
			"Processing OrderShippedEvent for order {OrderId}, tracking {TrackingNumber}",
			@event.OrderId,
			@event.TrackingNumber);

		await projectionUpdater.MarkOrderShippedAsync(
			@event.OrderId,
			@event.TrackingNumber,
			@event.Carrier,
			cancellationToken);
	}
}

/// <summary>
/// Handles order cancelled events for read model updates.
/// </summary>
public sealed class OrderCancelledHandler(
	IOrderProjectionUpdater projectionUpdater,
	ILogger<OrderCancelledHandler> logger) : IEventHandler<OrderCancelledEvent>
{
	public async ValueTask HandleAsync(OrderCancelledEvent @event, IMessageContext context, CancellationToken cancellationToken)
	{
		logger.LogInformation(
			"Processing OrderCancelledEvent for order {OrderId}, reason: {Reason}",
			@event.OrderId,
			@event.Reason);

		await projectionUpdater.MarkOrderCancelledAsync(
			@event.OrderId,
			@event.Reason,
			cancellationToken);
	}
}
