// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace MultiBusSample;

/// <summary>
/// Handles <see cref="RabbitPingEvent" /> messages.
/// </summary>
public sealed class RabbitPingHandler : IEventHandler<RabbitPingEvent>
{
	/// <inheritdoc />
	public ValueTask HandleAsync(RabbitPingEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventMessage);
		Console.WriteLine($"Rabbit received: {eventMessage.Text}");
		return ValueTask.CompletedTask;
	}
}
