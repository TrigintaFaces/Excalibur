// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace Testing.ProductionCode;

/// <summary>
/// Event handler that reacts to <see cref="OrderCreatedEvent"/>.
/// In production this might update a read model or send a notification.
/// </summary>
public sealed class OrderCreatedConsumer : IEventHandler<OrderCreatedEvent>
{
    /// <summary>
    /// Tracks handled events so tests can verify invocation.
    /// </summary>
    public List<OrderCreatedEvent> HandledEvents { get; } = [];

    public ValueTask HandleAsync(OrderCreatedEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventMessage);
        HandledEvents.Add(eventMessage);
        return ValueTask.CompletedTask;
    }
}
