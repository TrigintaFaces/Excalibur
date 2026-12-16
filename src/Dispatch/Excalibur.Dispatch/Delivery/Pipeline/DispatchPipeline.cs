// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Delivery.Pipeline;

/// <summary>
/// Orchestrates execution of <see cref="IDispatchMiddleware" /> components in their configured order.
/// </summary>
/// <param name="middlewares"> Collection of middleware to execute. </param>
/// <param name="applicabilityStrategy"> Optional strategy for determining middleware applicability. If null, uses default strategy. </param>
internal sealed class DispatchPipeline(
	IEnumerable<IDispatchMiddleware> middlewares,
	IMiddlewareApplicabilityStrategy? applicabilityStrategy = null) : IDispatchPipeline
{
	/// <summary>
	/// Pre-sort and cache middleware to avoid repeated sorting.
	/// </summary>
	/// <remarks>
	/// The strategy is passed from the constructor parameter rather than read from the field below,
	/// because a field initializer cannot see a field declared after it -- and the rule must verify with
	/// the strategy execution will filter with, not a copy of the default one.
	/// </remarks>
	private readonly IDispatchMiddleware[] _ordered = TenantOrderingRule.OrderAndVerify(
		middlewares,
		applicabilityStrategy ?? new DefaultMiddlewareApplicabilityStrategy());


	/// <summary>
	/// Strategy for determining middleware applicability.
	/// </summary>
	private readonly IMiddlewareApplicabilityStrategy _applicabilityStrategy = applicabilityStrategy ?? new DefaultMiddlewareApplicabilityStrategy();
	private readonly ConcurrentDictionary<MessageKinds, ChainExecutor> _customFilteredMiddlewareCache = new();

	/// <summary>
	/// Cache immutable executors per message type to avoid repeated filtering and continuation binding.
	/// </summary>
	private readonly ConcurrentDictionary<Type, ChainExecutor> _filteredMiddlewareCache = new();

	/// <summary>
	/// Executes the middleware pipeline for the provided message.
	/// </summary>
	/// <param name="message"> Message being dispatched. </param>
	/// <param name="context"> Context associated with the message. </param>
	/// <param name="nextDelegate"> Delegate to invoke once the pipeline completes. </param>
	/// <param name="cancellationToken"> Token used to cancel the operation. </param>
	/// <returns> The final <see cref="IMessageResult" /> produced by the pipeline. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when required parameters are null. </exception>
	public ValueTask<IMessageResult> ExecuteAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		// Optimize for empty pipeline (common in tests)
		if (_ordered.Length == 0)
		{
			return nextDelegate(message, context, cancellationToken);
		}

		// Get the filtered executor using the existing applicability cache key.
		var applicableMiddleware = _applicabilityStrategy is DefaultMiddlewareApplicabilityStrategy
			? GetApplicableMiddleware(message.GetType())
			: _customFilteredMiddlewareCache.GetOrAdd(_applicabilityStrategy.DetermineMessageKinds(message),
				static (kinds, self) => new ChainExecutor(
                    FilterMiddlewareByApplicability(self._ordered, self._applicabilityStrategy, kinds), captureSynchronousExceptions: true), this);

		// Optimize for no applicable middleware
		if (!applicableMiddleware.HasMiddleware)
		{
			return nextDelegate(message, context, cancellationToken);
		}

        // Reuse the existing immutable executor. Stable terminal identity reuses its bound
        // continuations without sharing mutable request state between retries or dispatches.
        return applicableMiddleware.InvokeAsync(message, context, nextDelegate, cancellationToken);
	}

	/// <summary>
	/// Clears the internal middleware cache.
	/// </summary>
	/// <remarks>
	/// This method is primarily intended for testing scenarios where the cache needs to be reset. In production, the cache improves
	/// performance by avoiding repeated filtering operations.
	/// </remarks>
	public void ClearCache()
	{
		_filteredMiddlewareCache.Clear();
		_customFilteredMiddlewareCache.Clear();
	}

	/// <summary>
	/// Filters middleware by applicability to avoid closure in hot path.
	/// </summary>
	private static IDispatchMiddleware[] FilterMiddlewareByApplicability(
		IDispatchMiddleware[] middlewares,
		IMiddlewareApplicabilityStrategy strategy,
		MessageKinds messageKinds)
	{
		var result = new List<IDispatchMiddleware>(middlewares.Length);
		foreach (var middleware in middlewares)
		{
			if (strategy.ShouldApplyMiddleware(middleware.ApplicableMessageKinds, messageKinds))
			{
				result.Add(middleware);
			}
		}

		return [.. result];
	}

	/// <summary>
	/// Gets the applicable middleware for a message type, using caching for performance.
	/// </summary>
	/// <param name="messageType"> The type of message being processed. </param>
	/// <returns> Array of applicable middleware in the correct order. </returns>
	[UnconditionalSuppressMessage(
		"AOT",
		"IL2067:Target method's parameter does not satisfy 'DynamicallyAccessedMembersAttribute' in call to target method. The source value does not have matching annotations.",
		Justification =
			"The message type is used as a dictionary key and for determining message kinds. No dynamic member access or reflection is performed on the type itself.")]
	private ChainExecutor GetApplicableMiddleware(Type messageType) =>

		// Use cache to avoid repeated filtering per message type
		_filteredMiddlewareCache.GetOrAdd(
			messageType,
			static (key, self) =>
			{
				if (self._ordered.All(static middleware => middleware.ApplicableMessageKinds == MessageKinds.All))
				{
					return new ChainExecutor(self._ordered, captureSynchronousExceptions: true);
				}

				var messageKinds = DefaultMiddlewareApplicabilityStrategy.DetermineMessageKinds(key);
				return new ChainExecutor(FilterMiddlewareByApplicability(self._ordered, self._applicabilityStrategy, messageKinds),
                    captureSynchronousExceptions: true);
			},
			this);

}
