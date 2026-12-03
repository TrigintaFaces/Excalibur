// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>Provides statically compiled invocation for a handler instance.</summary>
/// <remarks>
/// This optional capability takes precedence over generated invokers. It does not register a handler
/// or expand its supported messages: the ordinary typed handler contracts still govern discovery.
/// Implementations must cover those declared message contracts, invoke the selected handler operation
/// exactly once for a supported message,
/// and reject unsupported messages before performing domain work. Middleware, activation, scopes,
/// result wrapping and cascading remain the responsibility of the existing dispatch pipeline.
/// </remarks>
public interface IInvocableHandler
{
    /// <summary>Invokes this handler without reflection or runtime code generation.</summary>
    /// <param name="message">The message to handle.</param>
    /// <param name="context"> The context of the dispatch that delivered this message: its correlation and causation identifiers, tenant, user and items. It is valid only while this call is running; do not keep a reference to it after the returned operation completes. </param>
    /// <param name="cancellationToken">The token passed unchanged to the handler operation.</param>
    /// <returns>The raw handler result, or <see langword="null"/> for a handler without a result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="InvalidOperationException">This handler does not support the message type.</exception>
    ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken);
}
