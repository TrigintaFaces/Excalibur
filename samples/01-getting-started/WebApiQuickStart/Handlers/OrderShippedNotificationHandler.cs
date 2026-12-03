// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using GettingStarted.Messages;

namespace GettingStarted.Handlers;

/// <summary>
/// Handles the OrderShippedEvent - sends a notification.
/// </summary>
/// <remarks>
/// This demonstrates that events can have multiple handlers.
/// While OrderShippedHandler updates the status, this handler
/// would send customer notifications (email, SMS, etc.).
/// </remarks>
public sealed class OrderShippedNotificationHandler : IEventHandler<OrderShippedEvent>
{
	private readonly ILogger<OrderShippedNotificationHandler> _logger;

	public OrderShippedNotificationHandler(ILogger<OrderShippedNotificationHandler> logger)
	{
		_logger = logger;
	}

	public ValueTask HandleAsync(OrderShippedEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		// In a real application, this would send an email, SMS, push notification, etc.
		_logger.LogInformation(
			"[NOTIFICATION] Your order {OrderId} has been shipped!",
			evt.OrderId);

		return ValueTask.CompletedTask;
	}
}
