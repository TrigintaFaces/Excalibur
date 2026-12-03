// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch;

/// <summary>
/// Extension methods for <see cref="IDispatcher" /> that provide context-aware dispatch operations.
/// Each starts a new root message, or a child of the running dispatch on a host that registered the ambient context.
/// </summary>
public static class DispatcherContextExtensions
{
	private static readonly ConditionalWeakTable<IDispatcher, ContextFactoryHolder> ContextFactoryCache = new();

	/// <summary>
	/// Dispatches a message as a new root, or as a child of the running dispatch on a host that registered the ambient context.
	/// </summary>
	/// <typeparam name="TMessage">The type of message to dispatch.</typeparam>
	/// <param name="dispatcher">The dispatcher instance.</param>
	/// <param name="message">The message to dispatch.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>A task representing the dispatch result.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="dispatcher" /> is null.</exception>
	/// <remarks>
	/// What this call means depends on whether the host registered the ambient context with
	/// <c>services.AddMessageContextAccessor()</c>.
	/// <list type="bullet">
	/// <item>Registered, and called while a dispatch is running: the message is a <b>child</b> of that dispatch,
	/// with a fresh <see cref="IMessageContext.MessageId"/>, <see cref="IMessageContext.CausationId"/> set to the
	/// parent's message id, and correlation, identity and routing carried over.</item>
	/// <item>Not registered, or called outside any dispatch: the message starts a new <b>root</b>. Inside a handler
	/// on such a host, dispatch a child by passing <c>context.CreateChildContext()</c>. Create the child before
	/// the handler returns: afterwards the handler's context may already belong to another message.</item>
	/// </list>
	/// To run a message on an existing context instead, pass that context explicitly to the
	/// <see cref="IDispatcher.DispatchAsync{TMessage}(TMessage, IMessageContext, CancellationToken)"/> overload.
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ValueTask<IMessageResult> DispatchAsync<TMessage>(
		this IDispatcher dispatcher,
		TMessage message,
		CancellationToken cancellationToken)
		where TMessage : IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(dispatcher);

		var current = MessageContextHolder.Current;
		if (current is not null)
		{
			// A child of the ambient context was not rented from the factory, so there is nothing to return.
			return dispatcher.DispatchAsync(message, current.CreateChildContext(), cancellationToken);
		}

		var factory = GetContextFactory(dispatcher);
		if (factory is null)
		{
			return dispatcher.DispatchAsync(message, new MessageContext(), cancellationToken);
		}

		var rented = factory.CreateContext();
		ValueTask<IMessageResult> dispatchTask;
		try
		{
			dispatchTask = dispatcher.DispatchAsync(message, rented, cancellationToken);
		}
		catch
		{
			factory.Return(rented);
			throw;
		}
		if (dispatchTask.IsCompletedSuccessfully)
		{
			factory.Return(rented);
			return dispatchTask;
		}

		return AwaitAndReturnContextAsync(dispatchTask, factory, rented);
	}

	/// <summary>
	/// Dispatches an action and returns its response, as a new root or as a child of the running dispatch on a
	/// host that registered the ambient context.
	/// </summary>
	/// <typeparam name="TMessage">The type of action to dispatch.</typeparam>
	/// <typeparam name="TResponse">The type of response expected.</typeparam>
	/// <param name="dispatcher">The dispatcher instance.</param>
	/// <param name="message">The action to dispatch.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>A task representing the dispatch result with response.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="dispatcher" /> is null.</exception>
	/// <remarks>
	/// What this call means depends on whether the host registered the ambient context with
	/// <c>services.AddMessageContextAccessor()</c>.
	/// <list type="bullet">
	/// <item>Registered, and called while a dispatch is running: the message is a <b>child</b> of that dispatch,
	/// with a fresh <see cref="IMessageContext.MessageId"/>, <see cref="IMessageContext.CausationId"/> set to the
	/// parent's message id, and correlation, identity and routing carried over.</item>
	/// <item>Not registered, or called outside any dispatch: the message starts a new <b>root</b>. Inside a handler
	/// on such a host, dispatch a child by passing <c>context.CreateChildContext()</c>. Create the child before
	/// the handler returns: afterwards the handler's context may already belong to another message.</item>
	/// </list>
	/// To run a message on an existing context instead, pass that context explicitly to the
	/// <see cref="IDispatcher.DispatchAsync{TMessage, TResponse}(TMessage, IMessageContext, CancellationToken)"/> overload.
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(
		this IDispatcher dispatcher,
		TMessage message,
		CancellationToken cancellationToken)
		where TMessage : IDispatchAction<TResponse>
	{
		ArgumentNullException.ThrowIfNull(dispatcher);

		var current = MessageContextHolder.Current;
		if (current is not null)
		{
			// A child of the ambient context was not rented from the factory, so there is nothing to return.
			return dispatcher.DispatchAsync<TMessage, TResponse>(message, current.CreateChildContext(), cancellationToken);
		}

		var factory = GetContextFactory(dispatcher);
		if (factory is null)
		{
			return dispatcher.DispatchAsync<TMessage, TResponse>(message, new MessageContext(), cancellationToken);
		}

		var rented = factory.CreateContext();
		ValueTask<MessageResult<TResponse>> dispatchTask;
		try
		{
			dispatchTask = dispatcher.DispatchAsync<TMessage, TResponse>(message, rented, cancellationToken);
		}
		catch
		{
			factory.Return(rented);
			throw;
		}
		if (dispatchTask.IsCompletedSuccessfully)
		{
			factory.Return(rented);
			return dispatchTask;
		}

		return AwaitAndReturnContextAsync(dispatchTask, factory, rented);
	}

	/// <summary>
	/// Dispatches an action with an inferred response type. The compiler infers <typeparamref name="TResponse"/>
	/// from the <see cref="IDispatchAction{TResponse}"/> parameter, eliminating the need for explicit
	/// type arguments at the call site.
	/// </summary>
	/// <typeparam name="TResponse">The response type, inferred from the action's interface.</typeparam>
	/// <param name="dispatcher">The dispatcher instance.</param>
	/// <param name="message">The action to dispatch. Must implement <see cref="IDispatchAction{TResponse}"/>.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>A task representing the dispatch result with the typed response.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="dispatcher"/> is null.</exception>
	/// <remarks>
	/// <para>
	/// This overload enables clean call sites without explicit type parameters:
	/// <code>
	/// // Instead of: dispatcher.DispatchAsync&lt;CreateOrderCommand, Guid&gt;(command, ct)
	/// var result = await dispatcher.DispatchAsync(command, ct);
	/// </code>
	/// </para>
	/// <para>
	/// <b>Performance:</b> No reflection and no runtime code generation: the call dispatches with the
	/// action's interface as the message type, and the dispatcher resolves the handler from the runtime
	/// type. It is safe under trimming and Native AOT for actions declared in any assembly. Within the
	/// assembly that declares an action, the source generator also emits a concrete typed overload that
	/// C# overload resolution prefers.
	/// </para>
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ValueTask<MessageResult<TResponse>> DispatchAsync<TResponse>(
		this IDispatcher dispatcher,
		IDispatchAction<TResponse> message,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(dispatcher);

		// The interface is a valid TMessage: the dispatcher keys every lookup on the runtime type whenever
		// TMessage is not sealed, so no closed generic over the concrete type has to be built at run time.
		return DispatchAsync<IDispatchAction<TResponse>, TResponse>(dispatcher, message, cancellationToken);
	}

	/// <summary>
	/// Dispatches an action with an inferred response type using an explicit message context.
	/// The compiler infers <typeparamref name="TResponse"/> from the <see cref="IDispatchAction{TResponse}"/>
	/// parameter.
	/// </summary>
	/// <typeparam name="TResponse">The response type, inferred from the action's interface.</typeparam>
	/// <param name="dispatcher">The dispatcher instance.</param>
	/// <param name="message">The action to dispatch. Must implement <see cref="IDispatchAction{TResponse}"/>.</param>
	/// <param name="context">The message context for the dispatch operation.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>A task representing the dispatch result with the typed response.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="dispatcher"/> or <paramref name="context"/> is null.</exception>
	/// <remarks>
	/// <para>
	/// This overload enables clean call sites with explicit context without type parameters:
	/// <code>
	/// var result = await dispatcher.DispatchAsync(command, context, ct);
	/// </code>
	/// </para>
	/// <para>
	/// <b>Performance:</b> Same reflection-free dispatch as the context-free overload. See
	/// <see cref="DispatchAsync{TResponse}(IDispatcher, IDispatchAction{TResponse}, CancellationToken)"/>
	/// for details.
	/// </para>
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ValueTask<MessageResult<TResponse>> DispatchAsync<TResponse>(
		this IDispatcher dispatcher,
		IDispatchAction<TResponse> message,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(dispatcher);
		ArgumentNullException.ThrowIfNull(context);

		return dispatcher.DispatchAsync<IDispatchAction<TResponse>, TResponse>(message, context, cancellationToken);
	}

	/// <summary>
	/// Returns a <b>child</b> of the current ambient context (fresh message id, causation linked to the
	/// parent, cross-cutting identifiers propagated) when one exists, or a fresh root context created via
	/// the dispatcher's <see cref="IMessageContextFactory"/> (falling back to a new
	/// <see cref="MessageContext"/>) when there is no ambient context. An ambient context exists only on a host that
	/// registered the accessor.
	/// </summary>
	/// <param name="dispatcher">The dispatcher to get the service provider from.</param>
	/// <returns>A child of the ambient context, or a newly created root context.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static IMessageContext GetOrCreateChildContext(IDispatcher dispatcher)
	{
		var current = MessageContextHolder.Current;
		return current is null ? CreateContextCore(dispatcher) : current.CreateChildContext();
	}

	/// <summary>
	/// Creates a new message context using the factory from the dispatcher's service provider,
	/// or falls back to a new MessageContext if no factory is available.
	/// </summary>
	/// <param name="dispatcher">The dispatcher to get the service provider from.</param>
	/// <returns>A new message context instance.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static IMessageContext CreateContextCore(IDispatcher dispatcher) =>
		GetContextFactory(dispatcher)?.CreateContext() ?? new MessageContext();

	/// <summary>
	/// Resolves (and caches per dispatcher) the <see cref="IMessageContextFactory"/> a rented root context
	/// must be returned to.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static IMessageContextFactory? GetContextFactory(IDispatcher dispatcher) =>
		ContextFactoryCache.GetValue(
			dispatcher,
			static key => new ContextFactoryHolder(key.ServiceProvider?.GetService<IMessageContextFactory>())).Factory;

	/// <summary>
	/// Returns the rented context only after the dispatch has fully completed, so no continuation can still
	/// be holding it when the factory resets and recycles it.
	/// </summary>
	private static async ValueTask<IMessageResult> AwaitAndReturnContextAsync(
		ValueTask<IMessageResult> dispatchTask,
		IMessageContextFactory? factory,
		IMessageContext context)
	{
		try
		{
			return await dispatchTask.ConfigureAwait(false);
		}
		finally
		{
			factory?.Return(context);
		}
	}

	/// <inheritdoc cref="AwaitAndReturnContextAsync(ValueTask{IMessageResult}, IMessageContextFactory, IMessageContext)"/>
	private static async ValueTask<MessageResult<TResponse>> AwaitAndReturnContextAsync<TResponse>(
		ValueTask<MessageResult<TResponse>> dispatchTask,
		IMessageContextFactory? factory,
		IMessageContext context)
	{
		try
		{
			return await dispatchTask.ConfigureAwait(false);
		}
		finally
		{
			factory?.Return(context);
		}
	}

	private sealed class ContextFactoryHolder(IMessageContextFactory? factory)
	{
		public IMessageContextFactory? Factory { get; } = factory;
	}


}
