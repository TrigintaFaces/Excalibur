// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>Invokes an action using the registration captured before activation or behaviors.</summary>
internal delegate ValueTask<TResponse> TypedActionInvoker<TResponse>(
	LocalMessageBus bus,
	InvocationRecord registration,
	IDispatchAction<TResponse> action,
	IMessageContext? context,
	IMessageContext handlerContext,
	CancellationToken cancellationToken);

/// <summary>A composed action slot or ordered event handler slots.</summary>
internal abstract class DispatchSlot;

/// <summary>Container-owned activation and behavior composition; invocation metadata remains live.</summary>
internal abstract class HandlerSlot : DispatchSlot
{
	private HandlerRegistryEntry _entry = null!;
	private InvocationCell _cell = null!;
	private long _epoch;
	private readonly Lock _resetGate = new();
	private bool _structuralRequiresContext;
	private HandlerActivatorRegistry.ContextSetterSlot? _setterSlot;

	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
	internal Type HandlerType => _entry.HandlerType;
	internal bool ExpectsResponse { get; private set; }
	internal bool RequiresContext => _structuralRequiresContext || _setterSlot?.HasSetter == true;
	internal virtual bool HasBehaviors => false;

	internal HandlerSlot Bind(HandlerRegistryEntry entry, InvocationCell cell, long epoch)
	{
		_entry = entry;
		_cell = cell;
		_epoch = epoch;
		ExpectsResponse = entry.ExpectsResponse || cell.Read().Results.ResponseType is not null;
		_structuralRequiresContext = HandlerActivator.RequiresContextInjection(entry.HandlerType);
		_setterSlot = HandlerActivatorRegistry.GetContextSetterSlot(entry.HandlerType);
		return this;
	}

	/// <summary>Captures once per dispatch. Reset invalidates retained cells; replacement retains them.</summary>
	internal InvocationRecord Capture(LocalMessageBus bus)
	{
		var epoch = HandlerInvokerRegistry.ResetEpoch;
		if (Volatile.Read(ref _epoch) != epoch)
		{
			lock (_resetGate)
			{
				_cell = bus.GetInvocationCell(_entry);
				Volatile.Write(ref _epoch, _cell.Epoch);
			}
		}

		return bus.CaptureRegistration(_entry, _cell);
	}

	internal abstract ValueTask<object?> InvokeObject(
		LocalMessageBus bus, InvocationRecord registration, IDispatchAction action,
		IMessageContext? context, IMessageContext handlerContext, CancellationToken cancellationToken);
}

/// <summary>A command whose typed bridge returns no response.</summary>
internal sealed class CommandSlot(LocalMessageBus.DirectActionNoResponseAsyncInvoker invoke) : HandlerSlot
{
	internal LocalMessageBus.DirectActionNoResponseAsyncInvoker Invoke { get; } = invoke;

	internal override ValueTask<object?> InvokeObject(
		LocalMessageBus bus, InvocationRecord registration, IDispatchAction action,
		IMessageContext? context, IMessageContext handlerContext, CancellationToken cancellationToken) =>
		// The erased contract can preserve a raw capability/custom value even without a declared typed response.
		bus.InvokeRecord(HandlerType, registration, action, context, handlerContext, cancellationToken);
}

/// <summary>A closed response slot constructed entirely from registered generic metadata.</summary>
internal sealed class HandlerSlot<TResponse>(TypedActionInvoker<TResponse> invoke, bool hasBehaviors = false) : HandlerSlot
{
	internal TypedActionInvoker<TResponse> Invoke { get; } = invoke;
	internal override bool HasBehaviors { get; } = hasBehaviors;

	internal override ValueTask<object?> InvokeObject(
		LocalMessageBus bus, InvocationRecord registration, IDispatchAction action,
		IMessageContext? context, IMessageContext handlerContext, CancellationToken cancellationToken)
	{
		// Explicit manual TResult is also supported for an action without IAction<TResult>.
		if (action is not IDispatchAction<TResponse> typed)
		{
			return bus.InvokeRecord(HandlerType, registration, action, context, handlerContext, cancellationToken);
		}

		var pending = Invoke(bus, registration, typed, context, handlerContext, cancellationToken);
		return pending.IsCompletedSuccessfully ? new ValueTask<object?>(pending.Result) : AwaitAsync(pending);
	}

	private static async ValueTask<object?> AwaitAsync(ValueTask<TResponse> pending) => await pending.ConfigureAwait(false);
}
