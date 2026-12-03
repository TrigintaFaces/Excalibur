// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Pooling;

/// <summary>
/// Configurable message context pool that wraps <see cref="ObjectPool{T}"/>
/// with bounded size, pre-warming, and optional metrics tracking.
/// </summary>
/// <remarks>
/// <para>
/// This pool manages <see cref="IMessageContext"/> instances to reduce GC pressure
/// in high-throughput dispatch scenarios. It uses <see cref="Microsoft.Extensions.ObjectPool"/>
/// as the underlying pool implementation.
/// </para>
/// <para>
/// The framework registers its own pool by default and does not register this one. To use it, register it as
/// the application's <see cref="IMessageContextPool"/>:
/// <c>services.Configure&lt;ContextPoolingOptions&gt;(o => { ... })</c> and then
/// <c>services.AddSingleton&lt;IMessageContextPool&gt;(sp => new MessageContextPoolAdapter(sp, sp.GetRequiredService&lt;IOptions&lt;ContextPoolingOptions&gt;&gt;()))</c>.
/// </para>
/// </remarks>
public sealed class MessageContextPoolAdapter : IMessageContextPool
{
	private readonly ObjectPool<PoolableMessageContext> _pool;
	private readonly IServiceProvider _serviceProvider;
	private readonly ContextPoolingOptions _options;
	private long _rentCount;
	private long _returnCount;

	/// <summary>
	/// Initializes a new instance of the <see cref="MessageContextPoolAdapter"/> class.
	/// </summary>
	/// <param name="serviceProvider">The service provider for creating new contexts.</param>
	/// <param name="options">The pooling configuration options.</param>
	public MessageContextPoolAdapter(
		IServiceProvider serviceProvider,
		IOptions<ContextPoolingOptions> options)
	{
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));

		var provider = new DefaultObjectPoolProvider { MaximumRetained = _options.MaxPoolSize };
		_pool = provider.Create(new ContextPoolPolicy(_serviceProvider));

		// Pre-warm the pool
		if (_options.PreWarmCount > 0)
		{
			PreWarm(_options.PreWarmCount);
		}
	}

	/// <summary>
	/// Gets the number of contexts rented from the pool.
	/// </summary>
	/// <value>The total rent count since pool creation.</value>
	public long RentCount => Interlocked.Read(ref _rentCount);

	/// <summary>
	/// Gets the number of contexts returned to the pool.
	/// </summary>
	/// <value>The total return count since pool creation.</value>
	public long ReturnCount => Interlocked.Read(ref _returnCount);

	/// <inheritdoc />
	public IMessageContext Rent()
	{
		if (_options.TrackMetrics)
		{
			Interlocked.Increment(ref _rentCount);
		}

		var rented = _pool.Get();
		rented.MarkRented();
		return rented;
	}

	/// <inheritdoc />
	public IMessageContext Rent(IDispatchMessage message)
	{
		if (_options.TrackMetrics)
		{
			Interlocked.Increment(ref _rentCount);
		}

		var context = _pool.Get();
		context.MarkRented();
		context.Initialize(message);
		return context;
	}

	/// <inheritdoc />
	public void ReturnToPool(IMessageContext context)
	{
		if (context is PoolableMessageContext poolable)
		{
			// Returning is disposal, and disposal is safe to repeat. Without this a second return puts the same
			// instance in the pool twice and two renters are handed one object.
			if (poolable.IsReturned)
			{
				return;
			}

			if (_options.TrackMetrics)
			{
				Interlocked.Increment(ref _returnCount);
			}

			poolable.Reset();
			_pool.Return(poolable);
		}
	}

	/// <summary>
	/// Pre-warms the pool by creating and immediately returning contexts.
	/// </summary>
	private void PreWarm(int count)
	{
		var contexts = new PoolableMessageContext[count];
		for (var i = 0; i < count; i++)
		{
			contexts[i] = _pool.Get();
		}

		for (var i = 0; i < count; i++)
		{
			_pool.Return(contexts[i]);
		}
	}

	private sealed class ContextPoolPolicy(IServiceProvider serviceProvider)
		: PooledObjectPolicy<PoolableMessageContext>
	{
		public override PoolableMessageContext Create()
		{
			// Reset once at creation so the instance is marked recycled from its first rent: the ambient holder then
			// publishes a slot each lifetime that the return revokes (see MessageContext.AmbientValue).
			var context = new PoolableMessageContext(serviceProvider);
			context.Reset();
			return context;
		}

		public override bool Return(PoolableMessageContext obj)
		{
			obj.Reset();
			obj.MarkReturned();
			return true;
		}
	}
}

/// <summary>
/// A message context implementation that supports object pooling with efficient reset.
/// </summary>
internal sealed class PoolableMessageContext(IServiceProvider serviceProvider)
	: MessageContext(EmptyMessage.Instance, serviceProvider)
{
	/// <summary>
	/// Initializes the pooled context with the specified message.
	/// </summary>
	/// <param name="message">The message to associate with this context.</param>
	public void Initialize(IDispatchMessage message) => Message = message;

	/// <summary>
	/// Resets the context to its initial state for pooling reuse.
	/// </summary>
	public new void Reset()
	{
		// base.Reset() clears Items, Features, lazy IDs, Message, Result, Metadata, and defaults
		base.Reset();
	}
}
