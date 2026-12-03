// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Invokes an action's handler with the response typed end to end.
/// </summary>
/// <typeparam name="TResponse"> The response type. </typeparam>
internal delegate ValueTask<TResponse> TypedActionInvoker<TResponse>(
	LocalMessageBus bus,
	IDispatchAction<TResponse> action,
	IMessageContext? context,
	IMessageContext handlerContext,
	CancellationToken cancellationToken);

/// <summary>
/// The per-message-type dispatch entry a bus resolves once: an action's <see cref="HandlerSlot" />, or an event's
/// ordered handler invokers.
/// </summary>
internal abstract class DispatchSlot;

/// <summary>
/// The per-action-type dispatch entry a bus resolves once: the invoker for the action's handler and the facts every
/// dispatch path reads about it. A command has a <see cref="CommandSlot" />, an action with a response a
/// <see cref="HandlerSlot{TResponse}" /> (or, for a handler with no typed invoker, an <see cref="ObjectResponseSlot" />).
/// </summary>
internal abstract class HandlerSlot : DispatchSlot
{
	private bool _structuralRequiresContext;
	private HandlerActivatorRegistry.ContextSetterSlot? _setterSlot;

	/// <summary> Gets the handler type. </summary>
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
	internal Type HandlerType { get; private set; } = typeof(object);

	/// <summary> Gets a value indicating whether the action has a response. </summary>
	internal bool ExpectsResponse { get; private set; }

	/// <summary>
	/// Gets a value indicating whether the handler must be activated with the dispatch context: structurally, or
	/// because a context setter has been registered for it since.
	/// </summary>
	internal bool RequiresContext => _structuralRequiresContext || _setterSlot?.HasSetter == true;

	/// <summary>
	/// Gets a value indicating whether dispatch behaviours are composed around this slot's handler. When they
	/// are, the handler must be reached through the slot and never invoked directly.
	/// </summary>
	internal virtual bool HasBehaviors => false;

	/// <summary> Records the facts about the action's handler; called once, before the slot is published. </summary>
	/// <param name="handlerType"> The handler type. </param>
	/// <param name="expectsResponse"> Whether the action has a response. </param>
	/// <param name="structuralRequiresContext"> Whether the handler's shape requires the dispatch context. </param>
	/// <returns> This slot. </returns>
	internal HandlerSlot Bind(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
		Type handlerType,
		bool expectsResponse,
		bool structuralRequiresContext)
	{
		HandlerType = handlerType;
		ExpectsResponse = expectsResponse;
		_structuralRequiresContext = structuralRequiresContext;
		_setterSlot = HandlerActivatorRegistry.GetContextSetterSlot(handlerType);
		return this;
	}

	/// <summary>
	/// Runs the action's handler, with its behaviours, and returns the response as <see cref="object" />;
	/// <see langword="null" /> for a command.
	/// </summary>
	/// <param name="bus"> The bus the slot belongs to. </param>
	/// <param name="action"> The action. </param>
	/// <param name="context"> The context to activate the handler with, or <see langword="null" /> for a handler whose activation needs none. </param>
	/// <param name="handlerContext"> The context of the dispatch, passed to the handler. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> The response. </returns>
	internal abstract ValueTask<object?> InvokeObject(
		LocalMessageBus bus,
		IDispatchAction action,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken);
}

/// <summary>
/// The dispatch entry for an action with no response.
/// </summary>
internal sealed class CommandSlot(LocalMessageBus.DirectActionNoResponseAsyncInvoker invoke) : HandlerSlot
{
	/// <summary> Gets the invoker that runs the action's handler. </summary>
	internal LocalMessageBus.DirectActionNoResponseAsyncInvoker Invoke { get; } = invoke;

	/// <inheritdoc />
	internal override ValueTask<object?> InvokeObject(
		LocalMessageBus bus,
		IDispatchAction action,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken)
	{
		var invocation = Invoke(bus, action, context, handlerContext, cancellationToken);
		if (invocation.IsCompletedSuccessfully)
		{
#pragma warning disable CA1849, RS0030 // Guarded by IsCompletedSuccessfully: a result read that consumes the source, never a wait.
			invocation.GetAwaiter().GetResult();
#pragma warning restore CA1849, RS0030
			return default;
		}

		return AwaitAsync(invocation);
	}

	private static async ValueTask<object?> AwaitAsync(ValueTask invocation)
	{
		await invocation.ConfigureAwait(false);
		return null;
	}
}

/// <summary>
/// The dispatch entry for an action with a response whose handler has no typed invoker: the response travels as
/// <see cref="object" />.
/// </summary>
internal sealed class ObjectResponseSlot(LocalMessageBus.DirectActionWithResponseAsyncInvoker invoke) : HandlerSlot
{
	/// <inheritdoc />
	internal override ValueTask<object?> InvokeObject(
		LocalMessageBus bus,
		IDispatchAction action,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken) => invoke(bus, action, context, handlerContext, cancellationToken);
}

/// <summary>
/// The dispatch entry for an action with a response of type <typeparamref name="TResponse" />.
/// </summary>
/// <typeparam name="TResponse"> The response type. </typeparam>
internal sealed class HandlerSlot<TResponse>(TypedActionInvoker<TResponse> invoke, bool hasBehaviors = false) : HandlerSlot
{
	/// <summary> Gets the invoker that runs the action's behaviours and handler and returns the response typed. </summary>
	internal TypedActionInvoker<TResponse> Invoke { get; } = invoke;

	/// <summary> Gets a value indicating whether <see cref="Invoke" /> runs dispatch behaviours around the handler. </summary>
	internal override bool HasBehaviors { get; } = hasBehaviors;

	/// <inheritdoc />
	internal override ValueTask<object?> InvokeObject(
		LocalMessageBus bus,
		IDispatchAction action,
		IMessageContext? context,
		IMessageContext handlerContext,
		CancellationToken cancellationToken)
	{
		var invocation = Invoke(bus, (IDispatchAction<TResponse>)action, context, handlerContext, cancellationToken);
		return invocation.IsCompletedSuccessfully
			? new ValueTask<object?>(invocation.Result)
			: AwaitAsync(invocation);
	}

	private static async ValueTask<object?> AwaitAsync(ValueTask<TResponse> invocation) =>
		await invocation.ConfigureAwait(false);
}

/// <summary>
/// The closed typed invokers for one (action, handler, response) triple. Built once per triple (by the
/// source generator's module initializer, or under JIT by the bus for a handler the generator did not see)
/// and shared by every bus.
/// </summary>
internal abstract class TypedActionTemplate
{
	/// <summary> Gets the invoker the bus uses where the response travels as <see cref="object" />. </summary>
	internal abstract LocalMessageBus.DirectActionWithResponseAsyncInvoker UntypedInvoker { get; }

	/// <summary> Creates the typed dispatch entry for the action, composing its behaviours around the handler. </summary>
	/// <param name="behaviors"> The behaviours registered for the action, in registration order. </param>
	/// <param name="bus"> The bus the slot belongs to. </param>
	/// <param name="services"> The container the behaviours are resolved from. </param>
	/// <returns> The slot. </returns>
	internal abstract HandlerSlot CreateSlot(
		IReadOnlyList<DispatchBehaviorRegistration> behaviors,
		LocalMessageBus bus,
		IServiceProvider services);
}

/// <inheritdoc />
internal sealed class TypedActionTemplate<
	TAction,
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler,
	TResponse> : TypedActionTemplate
	where TAction : IDispatchAction<TResponse>
	where THandler : IActionHandler<TAction, TResponse>
{
	private static readonly LocalMessageBus.DirectActionWithResponseAsyncInvoker Untyped =
		static (bus, action, context, handlerContext, cancellationToken) =>
			bus.InvokeTypedWithResponse<TAction, THandler, TResponse>(action, context, handlerContext, cancellationToken);

	private static readonly TypedActionInvoker<TResponse> Typed =
		static (bus, action, context, handlerContext, cancellationToken) =>
			bus.InvokeTypedHandler<TAction, THandler, TResponse>((TAction)action, context, handlerContext, cancellationToken);

	/// <inheritdoc />
	internal override LocalMessageBus.DirectActionWithResponseAsyncInvoker UntypedInvoker => Untyped;

	/// <inheritdoc />
	internal override HandlerSlot CreateSlot(
		IReadOnlyList<DispatchBehaviorRegistration> behaviors,
		LocalMessageBus bus,
		IServiceProvider services)
	{
		if (behaviors.Count == 0)
		{
			return new HandlerSlot<TResponse>(Typed);
		}

		// The first registered behaviour is the outermost, so compose from the last one inwards.
		var invoke = Typed;
		for (var index = behaviors.Count - 1; index >= 0; index--)
		{
			invoke = behaviors[index] is DispatchBehaviorRegistration<TAction, TResponse> behavior
				? behavior.Wrap(invoke, bus, services)
				: throw new InvalidOperationException(
					$"A dispatch behaviour registered for {typeof(TAction).FullName} declares a response type other than {typeof(TResponse).FullName}.");
		}

		return new HandlerSlot<TResponse>(invoke, hasBehaviors: true);
	}
}
