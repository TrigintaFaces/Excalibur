// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace RemoteBusSample;

public sealed class PingCommandHandler : IActionHandler<PingCommand, string>
{
	public ValueTask<string> HandleAsync(PingCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		Console.WriteLine($"Handling command: {action.Text}");
		return ValueTask.FromResult($"Pong {action.Text}");
	}
}
