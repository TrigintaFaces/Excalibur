// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Stores explicit and source-generated invokers keyed by exact handler and message type.
/// The separate reflection cache supports managed fallback; it does not supply registrations to Native AOT invocation.
/// </summary>
/// <remarks>
/// <para>
/// PERF-13/PERF-14: Uses three-phase lazy freeze pattern for optimal lookup performance:
/// <list type="number">
/// <item>Warmup phase: ConcurrentDictionary for thread-safe population during startup</item>
/// <item>Freeze transition: ToFrozenDictionary() when cache stabilizes</item>
/// <item>Frozen phase: FrozenDictionary for zero-sync O(1) lookups</item>
/// </list>
/// Call <see cref="FreezeCache"/> after handler registration is complete (automatically after application
/// startup when dispatch cache optimization is enabled, or manually via <c>IDispatchCacheManager.FreezeAll()</c>).
/// </para>
/// </remarks>
public static partial class HandlerInvokerRegistry
{
	private static readonly Lock RegistrationLock = new();
	private static ConcurrentDictionary<(Type Handler, Type Message), Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>> _registrations = new();
	private static volatile FrozenDictionary<(Type Handler, Type Message), Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>>? _frozenRegistrations;
	/// <summary>
	/// Delegate type for invoker functions.
	/// </summary>
	private delegate Task<object?> InvokerFunc(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken);

	/// <summary>
	/// Warmup cache for thread-safe population during startup (PERF-13/PERF-14).
	/// Null after freeze is called.
	/// </summary>
	private static ConcurrentDictionary<Type, Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>>? _warmupCache = new();

	/// <summary>
	/// Frozen cache for optimal read performance after warmup (PERF-13/PERF-14).
	/// Null until freeze is called.
	/// </summary>
	// Volatile because FreezeCache publishes it BEFORE setting _isFrozen and BEFORE nulling
	// _warmupCache. That ordering is what lets every reader below test THIS field instead of
	// _isFrozen: a reader that sees it non-null has a complete cache to use, and a reader that sees
	// it null still has _warmupCache. Testing _isFrozen first was the defect -- a reader could
	// observe it false, lose the race to FreezeCache, and then dereference a _warmupCache that had
	// just been set to null.
	private static volatile FrozenDictionary<Type, Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>>? _frozenCache;

	/// <summary>
	/// Flag indicating if the cache has been frozen.
	/// </summary>
	private static volatile bool _isFrozen;

	/// <summary>
	/// Gets a value indicating whether the cache has been frozen.
	/// </summary>
	public static bool IsCacheFrozen => _isFrozen;

	/// <summary>
	/// Manually register a handler invoker.
	/// </summary>
	/// <remarks>Registration after <see cref="FreezeCache"/> is accepted and republishes the frozen lookup.</remarks>
	public static void RegisterInvoker<THandler, TMessage>(
		Func<THandler, TMessage, IMessageContext, CancellationToken, Task> invoker)
		where THandler : class
		where TMessage : IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(invoker);
		Register(typeof(THandler), typeof(TMessage), async (handler, message, context, ct) =>
		{
			await invoker((THandler)handler, (TMessage)message, context, ct).ConfigureAwait(false);
			return null;
		});
	}

	/// <summary>
	/// Manually register a handler invoker with result.
	/// </summary>
	/// <remarks>Registration after <see cref="FreezeCache"/> is accepted and republishes the frozen lookup.</remarks>
	public static void RegisterInvoker<THandler, TMessage, TResult>(
		Func<THandler, TMessage, IMessageContext, CancellationToken, Task<TResult>> invoker)
		where THandler : class
		where TMessage : IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(invoker);
		Register(typeof(THandler), typeof(TMessage), async (handler, message, context, ct) =>
		{
			var result = await invoker((THandler)handler, (TMessage)message, context, ct).ConfigureAwait(false);
			return result;
		});
	}

	/// <summary>
	/// Manually register a handler invoker for a handler whose <c>HandleAsync</c> returns <see cref="ValueTask"/>.
	/// </summary>
	/// <remarks>Registration after <see cref="FreezeCache"/> is accepted and republishes the frozen lookup.</remarks>
	public static void RegisterInvoker<THandler, TMessage>(
		Func<THandler, TMessage, IMessageContext, CancellationToken, ValueTask> invoker)
		where THandler : class
		where TMessage : IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(invoker);
		Register(typeof(THandler), typeof(TMessage), async (handler, message, context, ct) =>
		{
			await invoker((THandler)handler, (TMessage)message, context, ct).ConfigureAwait(false);
			return null;
		});
	}

	/// <summary>
	/// Manually register a handler invoker with result for a handler whose <c>HandleAsync</c> returns <see cref="ValueTask{TResult}"/>.
	/// </summary>
	/// <remarks>Registration after <see cref="FreezeCache"/> is accepted and republishes the frozen lookup.</remarks>
	public static void RegisterInvoker<THandler, TMessage, TResult>(
		Func<THandler, TMessage, IMessageContext, CancellationToken, ValueTask<TResult>> invoker)
		where THandler : class
		where TMessage : IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(invoker);
		Register(typeof(THandler), typeof(TMessage), async (handler, message, context, ct) =>
		{
			var result = await invoker((THandler)handler, (TMessage)message, context, ct).ConfigureAwait(false);
			return result;
		});
	}

	private static void Register(Type handlerType, Type messageType,
		Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>> invoker)
	{
		lock (RegistrationLock)
		{
			_registrations[(handlerType, messageType)] = invoker;

			// Preserve the legacy handler-only lookup; dispatch uses the exact pair below.
			if (_warmupCache is { } warmup)
			{
				warmup[handlerType] = invoker;
				return;
			}

			// Already frozen: a handler assembly loaded after startup (a plugin, a second host in the same
			// process) registers from its module initializer. Republish both frozen views with the new entry
			// rather than refusing it. Rare and off the dispatch path, so the rebuild cost is acceptable.
			var handlerOnly = new Dictionary<Type, Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>>(_frozenCache!)
			{
				[handlerType] = invoker,
			};
			_frozenRegistrations = _registrations.ToFrozenDictionary();
			_frozenCache = handlerOnly.ToFrozenDictionary();
		}
	}

	internal static bool TryGetRegisteredInvoker(Type handlerType, Type messageType,
		[NotNullWhen(true)] out Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>? invoker)
	{
		var frozen = _frozenRegistrations;
		return frozen is not null
			? frozen.TryGetValue((handlerType, messageType), out invoker)
			: _registrations.TryGetValue((handlerType, messageType), out invoker);
	}

	/// <summary>
	/// Gets the invoker for the specified handler type.
	/// </summary>
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Handler invoker creation uses reflection as fallback. In AOT scenarios, source-generated invokers are used instead.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Handler invoker creation uses reflection as fallback. In AOT scenarios, source-generated invokers are used instead.")]
	internal static Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>? GetInvoker(Type handlerType)
	{
		// Phase 3 (frozen): fast path. Read the field once and test IT rather than _isFrozen, so the
		// value used is the value observed.
		var frozen = _frozenCache;
		if (frozen is not null)
		{
			if (frozen.TryGetValue(handlerType, out var frozenInvoker))
			{
				return frozenInvoker;
			}

			// Cache miss after freeze - build but don't cache (rare case)
			return CreateInvoker(handlerType);
		}

		// Phase 1 (warmup): thread-safe population. A null here means FreezeCache completed between
		// the two reads, which is rare and harmless: build without caching, as the frozen miss does.
		var warmup = _warmupCache;
		return warmup is not null ? warmup.GetOrAdd(handlerType, CreateInvoker) : CreateInvoker(handlerType);
	}

	/// <summary>
	/// Gets a registered invoker only if one was explicitly registered via <c>RegisterInvoker</c>.
	/// Does NOT fall back to reflection-based <see cref="CreateInvoker"/>. Returns <c>false</c> if no
	/// source-generated invoker is available for the handler type.
	/// </summary>
	/// <remarks>
	/// Use this method when the caller has its own fallback (e.g., expression-compiled invokers in
	/// <see cref="HandlerInvoker"/>). <see cref="GetInvoker"/> always returns non-null because it
	/// falls back to <see cref="CreateInvoker"/> which uses <c>MethodInfo.Invoke</c> — that fallback
	/// doesn't handle <c>ValueTask</c>/<c>ValueTask&lt;T&gt;</c> and wraps exceptions in
	/// <see cref="System.Reflection.TargetInvocationException"/>.
	/// </remarks>
	internal static bool TryGetRegisteredInvoker(
		Type handlerType,
		[NotNullWhen(true)] out Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>? invoker)
	{
		var frozen = _frozenCache;
		if (frozen is not null)
		{
			return frozen.TryGetValue(handlerType, out invoker);
		}

		var warmup = _warmupCache;
		if (warmup is not null)
		{
			return warmup.TryGetValue(handlerType, out invoker);
		}

		// Both null only while FreezeCache is mid-transition; the caller has its own fallback.
		invoker = null;
		return false;
	}

	[RequiresUnreferencedCode("Uses reflection to create handler invokers")]
	[RequiresDynamicCode("Uses reflection to invoke handler methods at runtime")]
	private static Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>> CreateInvoker(Type handlerType)
	{
		// Find the HandleAsync method
		var method = handlerType.GetMethod("HandleAsync", BindingFlags.Instance | BindingFlags.Public) ??
					 throw new InvalidOperationException($"No HandleAsync method found on {handlerType}");

		// Validate method signature upfront (once, not per-invocation)
		var parameters = method.GetParameters();
		// A handler interface method is (message, context, token); a duck-typed HandleAsync is (message, token).
		var takesContext = parameters.Length == 3 && parameters[1].ParameterType == typeof(IMessageContext);
		if (parameters.Length != 2 && !takesContext)
		{
			throw new InvalidOperationException(
				$"HandleAsync on {handlerType} must take (message, IMessageContext, CancellationToken) or (message, CancellationToken)");
		}

		var returnType = method.ReturnType;

		// Create an invoker that handles Task, Task<T>, ValueTask, and ValueTask<T>
		// and properly unwraps TargetInvocationException from MethodInfo.Invoke.
		return async (handler, message, context, ct) =>
		{
			object? result;
			try
			{
				result = method.Invoke(handler, takesContext ? [message, context, ct] : [message, ct]);
			}
			catch (TargetInvocationException tie) when (tie.InnerException is not null)
			{
				// Unwrap TargetInvocationException to preserve the original exception type
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
				return null; // Unreachable
			}

			// Handle ValueTask (no result)
			if (result is ValueTask valueTask)
			{
				await valueTask.ConfigureAwait(false);
				return null;
			}

			// Handle Task and Task<T>
			if (result is Task task)
			{
				await task.ConfigureAwait(false);

				if (returnType == typeof(Task))
				{
					return null;
				}

				// Task<T> - get the Result property value after await completes
				var resultProperty = task.GetType().GetProperty("Result");
				return resultProperty?.GetValue(task);
			}

			// Handle ValueTask<T> — must check via reflection since ValueTask<T> is a struct
			if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
			{
				// Convert ValueTask<T> to Task<T> via AsTask() then await
				var asTaskMethod = returnType.GetMethod("AsTask")!;
				var task2 = (Task)asTaskMethod.Invoke(result, null)!;
				await task2.ConfigureAwait(false);
				var resultProperty = task2.GetType().GetProperty("Result");
				return resultProperty?.GetValue(task2);
			}

			throw new InvalidOperationException(
				$"HandleAsync on {handlerType} must return Task, Task<T>, ValueTask, or ValueTask<T>.");
		};
	}

	/// <summary>
	/// Freezes the invoker registry for optimal read performance (PERF-13/PERF-14).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Call this method after all handlers have been registered (e.g., after DI container build).
	/// Once frozen, the cache uses <see cref="FrozenDictionary{TKey, TValue}"/> for O(1) lookups
	/// with zero synchronization overhead.
	/// </para>
	/// <para>
	/// This method is idempotent - calling it multiple times has no effect after the first call.
	/// </para>
	/// </remarks>
	public static void FreezeCache()
	{
		lock (RegistrationLock)
		{
			if (_isFrozen)
			{
				return;
			}

			var warmup = _warmupCache;
			if (warmup is null)
			{
				return;
			}

			// Phase 2 (freeze transition): Convert to FrozenDictionary
			_frozenRegistrations = _registrations.ToFrozenDictionary();
			_frozenCache = warmup.ToFrozenDictionary();
			_isFrozen = true;
			_warmupCache = null; // Allow GC to collect warmup dictionary
		}
	}

	/// <summary>
	/// Clears the internal invoker cache. Primarily intended for testing scenarios.
	/// </summary>
	/// <remarks>
	/// This method resets the cache to its initial state (unfrozen, empty warmup dictionary).
	/// </remarks>
	internal static void ClearCache()
	{
		lock (RegistrationLock)
		{
			_registrations = new();
			_frozenRegistrations = null;
			_isFrozen = false;
			_frozenCache = null;
			_warmupCache = new ConcurrentDictionary<Type, Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>>();
		}
	}
}
