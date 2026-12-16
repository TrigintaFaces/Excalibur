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

	internal abstract HandlerSlot WrapSlot(HandlerSlot slot, LocalMessageBus bus, IServiceProvider services);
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

	internal sealed override HandlerSlot WrapSlot(HandlerSlot slot, LocalMessageBus bus, IServiceProvider services) =>
		slot is HandlerSlot<TResponse> typed
			? new HandlerSlot<TResponse>(Wrap(typed.Invoke, bus, services), hasBehaviors: true)
			: throw new InvalidOperationException($"The behavior for {typeof(TMessage).FullName} requires response {typeof(TResponse).FullName}.");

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
		// Slot construction is metadata-only; first activation occurs after a dispatch captures its record.
		var behavior = new BehaviorResolver(services);

		// The public continuation has no registration argument. Bind this dispatch's snapshot, not a
		// pending ValueTask: short circuits do no work, and each next call starts a fresh invocation.
		return (_, registration, action, context, handlerContext, cancellationToken) =>
		{
			DispatchActionDelegate<TMessage, TResponse> nextStep = (message, nextContext, token) =>
				next(bus, registration, message, nextContext, nextContext, token);
			return behavior.Get().HandleAsync((TMessage)action, context ?? handlerContext, nextStep, cancellationToken);
		};
	}

	// Cache only successful resolution. A transient factory failure must not poison this slot.
	private sealed class BehaviorResolver(IServiceProvider services)
	{
		private readonly Lock _gate = new();
		private TBehavior? _resolved;

		internal TBehavior Get()
		{
			var resolved = Volatile.Read(ref _resolved);
			if (resolved is not null)
			{
				return resolved;
			}

			lock (_gate)
			{
				resolved = _resolved;
				if (resolved is null)
				{
					resolved = services.GetRequiredService<TBehavior>();
					Volatile.Write(ref _resolved, resolved);
				}
				return resolved;
			}
		}
	}
}
