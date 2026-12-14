// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>Native AOT compatibility facade over the canonical compiled invocation authority.</summary>
public sealed class HandlerInvokerAot : IHandlerInvoker, IValueTaskHandlerInvoker
{
    /// <summary>Invokes the resolved handler with the supplied message and dispatch context.</summary>
    /// <returns>The raw handler response.</returns>
    public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
        InvokeValueTaskAsync(handler, message, context, cancellationToken).AsTask();

    /// <summary>Invokes a compiled capability or a captured exact/assignable registered plan.</summary>
    /// <returns>The raw handler response.</returns>
    public ValueTask<object?> InvokeValueTaskAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(message);
        if (handler is IInvocableHandler invocable)
        {
            return invocable.InvokeAsync(message, context, cancellationToken);
        }

        var registration = HandlerInvokerRegistry.SelectRequired(handler.GetType(), message.GetType());
        return registration.Invoke(handler, message, context, cancellationToken);
    }
}
