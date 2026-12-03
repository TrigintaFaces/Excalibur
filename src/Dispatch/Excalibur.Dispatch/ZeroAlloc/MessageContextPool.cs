// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.ObjectPool;

namespace Excalibur.Dispatch.ZeroAlloc;

/// <summary>
/// Provides a pool of reusable message context instances.
/// </summary>
internal sealed class MessageContextPool : IMessageContextPool
{
	private const int ThreadLocalCacheSize = 4;
	[ThreadStatic] private static PooledMessageContext?[]? s_threadLocalCache;
	[ThreadStatic] private static int s_threadLocalCacheCount;
	private readonly ObjectPool<PooledMessageContext> _pool;
	private readonly IServiceProvider _serviceProvider;

	/// <summary>
	/// Initializes a new instance of the <see cref="MessageContextPool" /> class.
	/// </summary>
	public MessageContextPool(IServiceProvider serviceProvider)
	{
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
		var provider = new DefaultObjectPoolProvider();
		_pool = provider.Create(new MessageContextPooledObjectPolicy(_serviceProvider));
	}

	/// <inheritdoc />
	public IMessageContext Rent()
	{
		// Prefer thread-local reusable context to reduce shared pool contention.
		var cache = s_threadLocalCache;
		var count = s_threadLocalCacheCount;
		if (cache is { } cachedArray && count > 0)
		{
			var context = cachedArray[--count]!;
			cachedArray[count] = null;
			s_threadLocalCacheCount = count;

			// Thread-local cache is [ThreadStatic] (shared across all pool instances).
			// Re-initialize RequestServices to this pool's service provider to prevent
			// cross-pool contamination when multiple pools exist (e.g., in test suites).
			// PERF: Skip volatile write when the provider hasn't changed (common single-pool case).
			if (!ReferenceEquals(context.RequestServices, _serviceProvider))
			{
				context.RequestServices = _serviceProvider;
			}

			context.MarkRented();
			return context;
		}

		var pooledContext = _pool.Get();
		if (!ReferenceEquals(pooledContext.RequestServices, _serviceProvider))
		{
			pooledContext.RequestServices = _serviceProvider;
		}

		pooledContext.MarkRented();
		return pooledContext;
	}

	/// <inheritdoc />
	public IMessageContext Rent(IDispatchMessage message)
	{
		var context = (PooledMessageContext)Rent();
		context.Initialize(message);
		return context;
	}

	/// <inheritdoc />
	public void ReturnToPool(IMessageContext context)
	{
		if (context is PooledMessageContext pooled)
		{
			// Returning is disposal, and disposal is safe to repeat. Without this a second return puts the same
			// instance in the pool twice and two renters are handed one object.
			if (pooled.IsReturned)
			{
				return;
			}

			var cache = s_threadLocalCache;
			var count = s_threadLocalCacheCount;
			if (cache is null)
			{
				cache = s_threadLocalCache = new PooledMessageContext?[ThreadLocalCacheSize];
				count = 0;
			}

			if (count < ThreadLocalCacheSize)
			{
				pooled.Reset();
				pooled.MarkReturned();
				cache[count] = pooled;
				s_threadLocalCacheCount = count + 1;
				return;
			}

			_pool.Return(pooled);
		}
	}

	private sealed class MessageContextPooledObjectPolicy(IServiceProvider serviceProvider) : PooledObjectPolicy<PooledMessageContext>
	{
		public override PooledMessageContext Create()
		{
			var context = new PooledMessageContext(serviceProvider);

			// NORMALISE THE COLD PATH THROUGH THE SAME RESET THE RETURN PATH USES. MessageContext's
			// constructor rejects a null message, so a freshly constructed instance necessarily starts
			// holding the EmptyMessage sentinel, while an instance coming back from the pool has been
			// Reset to null. Without this call the parameterless Rent() exposes DIFFERENT state on a
			// cold rent than on a reused one, and IMessageContextPool.Rent promises Message unset --
			// a promise only one of the two paths kept.
			// Null is the unset value rather than the sentinel: Message is declared IDispatchMessage?,
			// Reset already uses null, and consumers test it that way (InMemoryMessageBusAdapter:333
			// reads `context.Message is null`). Unifying on the sentinel would have had to change all
			// three.
			// COST: this runs once per pool MISS, never per message, so the steady-state rent path is
			// unchanged.
			context.Reset();
			return context;
		}

		public override bool Return(PooledMessageContext obj)
		{
			obj.Reset();
			obj.MarkReturned();
			return true;
		}
	}

	private sealed class PooledMessageContext(IServiceProvider serviceProvider)
		: MessageContext(EmptyMessage.Instance, serviceProvider, usesInheritedItemsStorage: true)
	{
		public void Initialize(IDispatchMessage message) => Message = message;

		// PERF: base.Reset() already sets Message = null,
		// so no need to repeat those assignments here.
		public new void Reset() => base.Reset();
	}
}
