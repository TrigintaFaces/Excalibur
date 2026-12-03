// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace MultiBusSample;

/// <summary>
/// Handles <see cref="KafkaPingEvent" /> messages.
/// </summary>
public sealed class KafkaPingHandler : IEventHandler<KafkaPingEvent>
{
	/// <inheritdoc />
	public ValueTask HandleAsync(KafkaPingEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventMessage);
		Console.WriteLine($"Kafka received: {eventMessage.Text}");
		return ValueTask.CompletedTask;
	}
}
