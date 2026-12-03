// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace RemoteBusSample;

public sealed class PingHandler : IEventHandler<PingEvent>
{
	public ValueTask HandleAsync(PingEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventMessage);
		Console.WriteLine($"Received event: {eventMessage.Message}");
		return ValueTask.CompletedTask;
	}
}
