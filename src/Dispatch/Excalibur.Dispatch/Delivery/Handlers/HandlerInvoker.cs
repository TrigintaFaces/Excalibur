// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>Invokes compiled handler capabilities or complete registered invocation plans.</summary>
/// <remarks>Managed and Native AOT invocation share the same authority and selection rules.</remarks>
public sealed class HandlerInvoker : IHandlerInvoker, IValueTaskHandlerInvoker
{
    /// <summary>Gets whether the shared invocation lookup index has been frozen.</summary>
    public static bool IsCacheFrozen => HandlerInvokerRegistry.IsCacheFrozen;

    /// <summary>Invokes the resolved handler with the supplied message and dispatch context.</summary>
    /// <returns>The raw handler response.</returns>
    public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
        InvokeValueTaskAsync(handler, message, context, cancellationToken).AsTask();

    /// <summary>Invokes the resolved handler through its capability or a captured compiled plan.</summary>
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

    /// <summary>Prepares a frozen index of the shared invocation cells.</summary>
    public static void FreezeCache() => HandlerInvokerRegistry.FreezeCache();

    internal static void PreWarmGeneratedInvokerCache(IEnumerable<HandlerRegistryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            _ = HandlerInvokerRegistry.GetRequiredCell(entry);
        }
    }

    internal static void ClearCache() => HandlerInvokerRegistry.ClearCache();
}
