// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// AOT-compatible handler invoker using compiled handler capabilities and source-generated delegates.
/// </summary>
/// <remarks>
/// This implementation avoids reflection and expression compilation, making it suitable for Native AOT scenarios. It delegates to the
/// resolved handler's <see cref="IInvocableHandler"/> capability when present, otherwise to the source-generated
/// <see cref="HandlerInvokerRegistry"/> for the exact handler and message pair.
/// For non-AOT scenarios, use <see cref="HandlerInvoker"/> instead.
/// </remarks>
public sealed class HandlerInvokerAot : IHandlerInvoker, IValueTaskHandlerInvoker
{
	/// <summary>
	/// Invokes a handler through its compiled capability or a registered generated delegate.
	/// </summary>
	/// <param name="handler"> The handler instance to invoke. </param>
	/// <param name="message"> The message to handle. </param>
	/// <param name="context"> The context of the dispatch that delivered the message; it is passed to the handler unchanged. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> The result of handler execution, or null for void handlers. </returns>
	/// <remarks>
	/// The optional compiled capability takes precedence. Other handlers require an exact registration in
	/// <see cref="HandlerInvokerRegistry"/>; missing pairs fail without a reflection fallback.
	/// </remarks>
	public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
		=> InvokeValueTaskAsync(handler, message, context, cancellationToken).AsTask();

	/// <summary>
	/// Invokes a handler through its compiled capability or a registered generated delegate.
	/// </summary>
	public ValueTask<object?> InvokeValueTaskAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(handler);
		ArgumentNullException.ThrowIfNull(message);

        if (handler is IInvocableHandler invocable)
        {
            return invocable.InvokeAsync(message, context, cancellationToken);
        }

		if (!HandlerInvokerRegistry.TryGetRegisteredInvoker(handler.GetType(), message.GetType(), out var invoker))
		{
			throw new InvalidOperationException(
				$"No AOT invoker registered for handler '{handler.GetType().FullName}' and message '{message.GetType().FullName}'. Register this pair or reference Excalibur.Dispatch.SourceGenerators.");
		}

		return new ValueTask<object?>(invoker(handler, message, context, cancellationToken));
	}
}
