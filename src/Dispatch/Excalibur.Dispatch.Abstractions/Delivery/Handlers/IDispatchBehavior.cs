// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// Invokes the next step for an action: the next behaviour, or the action's handler.
/// </summary>
/// <typeparam name="TMessage"> The action type. </typeparam>
/// <typeparam name="TResponse"> The response type. </typeparam>
/// <param name="message"> The action. </param>
/// <param name="context"> The dispatch context. </param>
/// <param name="cancellationToken"> Token used to cancel the operation. </param>
/// <returns> The typed response. </returns>
public delegate ValueTask<TResponse> DispatchActionDelegate<in TMessage, TResponse>(
	TMessage message,
	IMessageContext context,
	CancellationToken cancellationToken)
	where TMessage : IDispatchAction<TResponse>;

/// <summary>
/// Wraps the handler call for one action type with the typed message and response in hand.
/// </summary>
/// <typeparam name="TMessage"> The action type the behaviour applies to. </typeparam>
/// <typeparam name="TResponse"> The response type. </typeparam>
/// <remarks>
/// <para>
/// Register a closed behaviour with <c>services.AddDispatchBehavior&lt;TMessage, TResponse, TBehavior&gt;()</c>.
/// Behaviours for an action are composed once per container, in registration order (the first registered
/// is outermost), around the handler call. They run inside the middleware pipeline, on every dispatch path
/// that runs the action's handler. An action with no registered behaviour pays nothing for the feature.
/// </para>
/// <para>
/// A behaviour is resolved once per container and reused for every dispatch, so it must be safe to call
/// concurrently. Resolve per-dispatch services from <see cref="IMessageContext.RequestServices" />.
/// </para>
/// </remarks>
public interface IDispatchBehavior<TMessage, TResponse>
	where TMessage : IDispatchAction<TResponse>
{
	/// <summary>
	/// Handles the action, calling <paramref name="next" /> to continue to the next behaviour or the handler.
	/// </summary>
	/// <param name="message"> The action. </param>
	/// <param name="context"> The dispatch context. </param>
	/// <param name="next"> The next step. </param>
	/// <param name="cancellationToken"> Token used to cancel the operation. </param>
	/// <returns> The typed response. </returns>
	ValueTask<TResponse> HandleAsync(
		TMessage message,
		IMessageContext context,
		DispatchActionDelegate<TMessage, TResponse> next,
		CancellationToken cancellationToken);
}
