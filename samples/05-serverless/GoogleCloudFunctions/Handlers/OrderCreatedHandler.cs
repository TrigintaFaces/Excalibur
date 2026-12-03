// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using GoogleCloudFunctionsSample.Messages;

using Microsoft.Extensions.Logging;

namespace GoogleCloudFunctionsSample.Handlers;

/// <summary>
/// Handles order created events.
/// </summary>
public sealed class OrderCreatedHandler : IEventHandler<OrderCreatedEvent>
{
	private readonly ILogger<OrderCreatedHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderCreatedHandler"/> class.
	/// </summary>
	/// <param name="logger">The logger instance.</param>
	public OrderCreatedHandler(ILogger<OrderCreatedHandler> logger)
	{
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc/>
	public ValueTask HandleAsync(OrderCreatedEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventMessage);

		_logger.LogInformation(
			"Order {OrderId} created for customer {CustomerId} at {CreatedAt}, total: {TotalAmount:C}",
			eventMessage.OrderId,
			eventMessage.CustomerId,
			eventMessage.CreatedAt,
			eventMessage.TotalAmount);

		// In a real application, you might:
		// 1. Store order in Cloud Firestore
		// 2. Send notification via Cloud Pub/Sub
		// 3. Update BigQuery analytics

		return ValueTask.CompletedTask;
	}
}
