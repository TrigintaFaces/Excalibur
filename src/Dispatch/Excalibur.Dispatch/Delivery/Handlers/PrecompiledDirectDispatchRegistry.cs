// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// AOT-safe registry of the typed (message, handler) invokers the source generator emits.
/// Each consuming assembly's source-generated <c>PrecompiledDirectActionDispatch</c> class registers
/// one invoker per discovered handler here via a <see cref="System.Runtime.CompilerServices.ModuleInitializerAttribute"/>,
/// at module load time. The framework's local message bus builds its dispatch plans from these instead of
/// scanning loaded assemblies by reflection: a self-registering module initializer is visible to the
/// trimmer (the call site is ordinary code), where a string-named <c>Assembly.GetType</c> lookup is not.
/// </summary>
/// <remarks>
/// Public — not a convenience choice. The generated <c>PrecompiledDirectActionDispatch</c> class this
/// registers is compiled into the CONSUMER's own assembly (whichever package references the source
/// generator), so the registration methods are called across an assembly boundary the framework cannot
/// name in advance. <c>InternalsVisibleTo</c> requires listing every friend assembly at compile time,
/// which is impossible for an unbounded set of NuGet consumers — public is the only mechanism available.
/// </remarks>
public static class PrecompiledDirectDispatchRegistry
{
	private static readonly ConcurrentDictionary<(Type MessageType, Type HandlerType), object> _typedInvokers = new();

	/// <summary>
	/// Registers the closed, typed invoker for an action handler that returns no response. Called by
	/// source-generated module initializers, one call per handler the generator discovered.
	/// </summary>
	/// <remarks>
	/// The local message bus builds its dispatch plan for this (action, handler) pair from the registered
	/// invoker on every runtime, so a discovered handler never reaches the untyped invoker and never needs
	/// runtime code generation, including under Native AOT. Registering the same pair twice keeps the first.
	/// </remarks>
	/// <typeparam name="TAction">The action type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	public static void RegisterActionHandler<
		TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
		where TAction : IDispatchAction
		where THandler : IActionHandler<TAction>
		=> RegisterTypedInvoker(
			typeof(TAction),
			typeof(THandler),
			LocalMessageBus.CreateTypedNoResponseAsyncInvokerCore<TAction, THandler>());

	/// <summary>
	/// Registers the closed, typed invoker for an action handler that returns a response. Called by
	/// source-generated module initializers, one call per handler the generator discovered.
	/// </summary>
	/// <remarks>The response travels typed from the handler to the bus; see the no-response overload.</remarks>
	/// <typeparam name="TAction">The action type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	/// <typeparam name="TResponse">The response type.</typeparam>
	public static void RegisterActionHandler<
		TAction,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler,
		TResponse>()
		where TAction : IDispatchAction<TResponse>
		where THandler : IActionHandler<TAction, TResponse>
		=> RegisterTypedInvoker(
			typeof(TAction),
			typeof(THandler),
			LocalMessageBus.CreateTypedActionTemplateCore<TAction, THandler, TResponse>());

	/// <summary>
	/// Registers the closed, typed invoker for an event handler. Called by source-generated module
	/// initializers, one call per handler the generator discovered.
	/// </summary>
	/// <typeparam name="TEvent">The event type.</typeparam>
	/// <typeparam name="THandler">The concrete handler type.</typeparam>
	public static void RegisterEventHandler<
		TEvent,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
		where TEvent : IDispatchEvent
		where THandler : IEventHandler<TEvent>
		=> RegisterTypedInvoker(
			typeof(TEvent),
			typeof(THandler),
			LocalMessageBus.CreateTypedEventAsyncInvokerCore<TEvent, THandler>());

	/// <summary>
	/// Records a typed invoker for a message and handler pair; the first registration for a pair wins.
	/// </summary>
	internal static void RegisterTypedInvoker(Type messageType, Type handlerType, object invoker)
		=> _ = _typedInvokers.TryAdd((messageType, handlerType), invoker);

	/// <summary>
	/// Gets the generated typed invoker registered for a message and handler pair, if any.
	/// </summary>
	internal static bool TryGetTypedInvoker<TInvoker>(Type messageType, Type handlerType, [NotNullWhen(true)] out TInvoker? invoker)
		where TInvoker : class
	{
		if (_typedInvokers.TryGetValue((messageType, handlerType), out var registered) && registered is TInvoker typed)
		{
			invoker = typed;
			return true;
		}

		invoker = null;
		return false;
	}
}
