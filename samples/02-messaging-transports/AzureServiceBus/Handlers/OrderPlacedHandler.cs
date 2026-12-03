// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using AzureServiceBusSample.Messages;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.Logging;

namespace AzureServiceBusSample.Handlers;

/// <summary>
/// Handles <see cref="OrderPlacedEvent"/> messages received from Azure Service Bus.
/// </summary>
/// <remarks>
/// This handler demonstrates how to process messages consumed from Azure Service Bus.
/// In a real application, this might trigger notifications, update read models,
/// or initiate downstream processes.
/// </remarks>
public sealed class OrderPlacedHandler : IEventHandler<OrderPlacedEvent>
{
	private readonly ILogger<OrderPlacedHandler> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderPlacedHandler"/> class.
	/// </summary>
	/// <param name="logger">The logger instance.</param>
	public OrderPlacedHandler(ILogger<OrderPlacedHandler> logger)
	{
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	public ValueTask HandleAsync(OrderPlacedEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventMessage);

		_logger.LogInformation(
			"Received OrderPlacedEvent: OrderId={OrderId}, CustomerId={CustomerId}, Amount={Amount:C}",
			eventMessage.OrderId,
			eventMessage.CustomerId,
			eventMessage.TotalAmount);

		// In a real application, you might:
		// - Send confirmation emails
		// - Update inventory
		// - Trigger payment processing
		// - Update analytics dashboards

		return ValueTask.CompletedTask;
	}
}
