// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// A closed dispatch behaviour registration: which action it applies to, and how it wraps that action's handler
/// call. Registered by <c>AddDispatchBehavior</c>; composed into the action's handler slot once per container.
/// </summary>
internal abstract class DispatchBehaviorRegistration
{
	/// <summary> Gets the action type the behaviour applies to. </summary>
	internal abstract Type MessageType { get; }
}

/// <summary>
/// A behaviour registration for <typeparamref name="TMessage" />, typed on the response.
/// </summary>
/// <typeparam name="TMessage"> The action type. </typeparam>
/// <typeparam name="TResponse"> The response type. </typeparam>
internal abstract class DispatchBehaviorRegistration<TMessage, TResponse> : DispatchBehaviorRegistration
	where TMessage : IDispatchAction<TResponse>
{
	/// <inheritdoc />
	internal sealed override Type MessageType => typeof(TMessage);

	/// <summary>
	/// Returns an invoker that runs the behaviour around <paramref name="next" />. Called once per container.
	/// </summary>
	/// <param name="next"> The next step: an inner behaviour or the handler. </param>
	/// <param name="bus"> The bus the slot belongs to. </param>
	/// <param name="services"> The container the behaviour is resolved from. </param>
	/// <returns> The wrapped invoker. </returns>
	internal abstract TypedActionInvoker<TResponse> Wrap(
		TypedActionInvoker<TResponse> next,
		LocalMessageBus bus,
		IServiceProvider services);
}

/// <summary>
/// The registration of behaviour <typeparamref name="TBehavior" /> for <typeparamref name="TMessage" />.
/// </summary>
/// <typeparam name="TMessage"> The action type. </typeparam>
/// <typeparam name="TResponse"> The response type. </typeparam>
/// <typeparam name="TBehavior"> The behaviour type. </typeparam>
internal sealed class DispatchBehaviorRegistration<TMessage, TResponse, TBehavior> : DispatchBehaviorRegistration<TMessage, TResponse>
	where TMessage : IDispatchAction<TResponse>
	where TBehavior : class, IDispatchBehavior<TMessage, TResponse>
{
	/// <inheritdoc />
	internal override TypedActionInvoker<TResponse> Wrap(
		TypedActionInvoker<TResponse> next,
		LocalMessageBus bus,
		IServiceProvider services)
	{
		var behavior = services.GetRequiredService<TBehavior>();

		// Both delegates are built once here, so a dispatch through the behaviour allocates nothing for the chain.
		DispatchActionDelegate<TMessage, TResponse> nextStep = (message, context, cancellationToken) =>
			next(bus, message, context, context, cancellationToken);
		return (_, action, context, handlerContext, cancellationToken) => behavior.HandleAsync(
			(TMessage)action,
			context ?? handlerContext,
			nextStep,
			cancellationToken);
	}
}
