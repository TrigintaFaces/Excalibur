// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Default implementation of message context factory with thread-local context recycling.
/// </summary>
/// <remarks>
/// <para>
/// Uses a single-element per-thread cache to recycle <see cref="MessageContext"/> instances.
/// When <see cref="Return"/> is called, the context is reset and cached for the next
/// <see cref="CreateContext()"/> call on the same thread. This eliminates ~200B per dispatch
/// for the common single-dispatch-per-thread pattern without the complexity of a full pool.
/// </para>
/// <para>
/// <strong>Thread-safety invariant:</strong> the cache slot is <c>[ThreadStatic]</c>, so two threads
/// never rent the same cached instance at once. <see cref="Return"/> is called when the dispatch that
/// rented the context has completed, on the synchronous path and on the asynchronous one; on the
/// asynchronous path that is the thread the continuation ran on, which may not be the thread that
/// rented it.
/// </para>
/// <para>
/// <strong>What this does not guarantee:</strong> code the dispatch did not await (a fire-and-forget
/// task started by a handler) can still hold a reference after the context has been reset and handed
/// to another dispatch. Recycling is safe only for code the dispatch awaits.
/// </para>
/// </remarks>
internal sealed class MessageContextFactory(IServiceProvider serviceProvider) : IMessageContextFactory
{
	[ThreadStatic] private static MessageContext? s_cachedContext;

	/// <summary>
	/// Creates a new message context instance, recycling a previously returned context when available.
	/// </summary>
	/// <returns> A new or recycled message context. </returns>
	/// <remarks>
	/// This is the root-context path: <c>DispatcherContextExtensions.GetOrCreateChildContext</c> calls it
	/// only when no message context is already flowing
	/// to child from -- a top-level dispatch with no causal parent. Applies the same ambient-tenant
	/// fallback <see cref="DispatchContextInitializer"/> applies
	/// (<see cref="MessageContextTenantFallbackExtensions.ApplyAmbientTenantFallback"/>), so a root
	/// dispatch on an async flow with an ambient tenant established is no longer silently untenanted.
	/// </remarks>
	public IMessageContext CreateContext()
	{
		var context = s_cachedContext;
		if (context is not null)
		{
			s_cachedContext = null;
			// PERF: Use fast init path -- serviceProvider is constructor-injected, guaranteed non-null.
			context.InitializeFast(serviceProvider);
			context.ApplyAmbientTenantFallback();
			return context;
		}

		var fresh = new MessageContext();
		// Recycled from its first use: the ambient holder then publishes a slot that Return revokes.
		fresh.Reset();
		// PERF: Use fast init path -- serviceProvider is constructor-injected, guaranteed non-null.
		fresh.InitializeFast(serviceProvider);
		fresh.ApplyAmbientTenantFallback();
		return fresh;
	}

	/// <summary>
	/// Creates a new message context instance with the specified properties.
	/// </summary>
	/// <param name="properties"> Optional properties to initialize the context with. </param>
	/// <returns> A new message context with the specified properties. </returns>
	public IMessageContext CreateContext(IDictionary<string, object>? properties)
	{
		var context = s_cachedContext;
		if (context is null)
		{
			context = new MessageContext();
			context.Reset();
		}
		else
		{
			s_cachedContext = null;
		}

		context.Initialize(serviceProvider);

		// Copy properties to the context if needed
		if (properties != null)
		{
			foreach (var kvp in properties)
			{
				context.Items[kvp.Key] = kvp.Value;
			}
		}

		context.ApplyAmbientTenantFallback();

		return context;
	}

	/// <inheritdoc />
	public IMessageContext CreateChildContext(IMessageContext parent)
	{
		ArgumentNullException.ThrowIfNull(parent);
		return parent.CreateChildContext();
	}

	/// <inheritdoc />
	/// <remarks>
	/// Recycles the context into a per-thread cache for reuse by the next <see cref="CreateContext()"/> call.
	/// Only one context is cached per thread; additional returned contexts are left for GC.
	/// </remarks>
	public void Return(IMessageContext context)
	{
		if (context is MessageContext mc)
		{
			// Returning is disposal, and disposal is safe to repeat.
			if (mc.IsReturned)
			{
				return;
			}

			mc.Reset();
			mc.MarkReturned();
			s_cachedContext = mc;
		}
	}
}
