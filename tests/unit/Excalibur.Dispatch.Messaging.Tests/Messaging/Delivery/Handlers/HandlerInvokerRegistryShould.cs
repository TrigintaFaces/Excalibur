// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>
/// Collection definition for tests that share the static HandlerInvokerRegistry cache.
/// Using a collection ensures these tests run sequentially to avoid cache interference.
/// </summary>
[CollectionDefinition("HandlerInvokerRegistry", DisableParallelization = true)]
public sealed class HandlerInvokerRegistryCollection;

/// <summary>
/// Unit tests for <see cref="HandlerInvokerRegistry"/>.
/// Sprint 451 - S451.5: Tests for PERF-4 ContinueWith elimination.
/// </summary>
/// <remarks>
/// These tests verify explicit registration, lookup, and asynchronous compiled adapter behavior.
/// </remarks>
[Collection("HandlerInvokerRegistry")]
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Performance")]
[Trait("Pattern", "Handler")]
public sealed class HandlerInvokerRegistryShould : IDisposable
{
	public HandlerInvokerRegistryShould()
	{
		// Clear static cache before each test to ensure isolation from other test classes
		HandlerInvokerRegistry.ClearCache();
		HandlerInvokerRegistry.RegisterInvoker<CompiledVoidHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<CompiledResultHandler, TestMessage, string>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<CompiledIntResultHandler, TestMessage, int>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<CancellationAwareHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<CachedHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<ThreadSafeHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<ThrowingHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<DelayedHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<DelayedResultHandler, TestMessage, string>(static (h, m, _, ct) => h.HandleAsync(m, ct));
	}

	public void Dispose()
	{
		// Reset static cache after each test to prevent state pollution
		HandlerInvokerRegistry.ClearCache();
	}

	#region Manual Registration Tests

	[Fact]
	public void RegisterInvoker_WithVoidHandler_RegistersSuccessfully()
	{
		// Arrange & Act
		HandlerInvokerRegistry.RegisterInvoker<TestVoidHandler, TestMessage>(
			(handler, message, context, ct) => handler.HandleAsync(message, ct));

		// Assert
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(TestVoidHandler));
		_ = invoker.ShouldNotBeNull();
	}

	[Fact]
	public void RegisterInvoker_WithResultHandler_RegistersSuccessfully()
	{
		// Arrange & Act
		HandlerInvokerRegistry.RegisterInvoker<TestResultHandler, TestMessage, string>(
			(handler, message, context, ct) => handler.HandleAsync(message, ct));

		// Assert
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(TestResultHandler));
		_ = invoker.ShouldNotBeNull();
	}

	[Fact]
	public async Task RegisteredInvoker_WithVoidHandler_ExecutesHandler()
	{
		// Arrange
		HandlerInvokerRegistry.RegisterInvoker<TestVoidHandler, TestMessage>(
			(handler, message, context, ct) => handler.HandleAsync(message, ct));

		var handler = new TestVoidHandler();
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(TestVoidHandler));

		// Act
		var result = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert
		result.ShouldBeNull();
		handler.WasInvoked.ShouldBeTrue();
	}

	[Fact]
	public async Task RegisteredInvoker_WithResultHandler_ReturnsResult()
	{
		// Arrange
		HandlerInvokerRegistry.RegisterInvoker<TestResultHandler, TestMessage, string>(
			(handler, message, context, ct) => handler.HandleAsync(message, ct));

		var handler = new TestResultHandler { ResultToReturn = "test-result" };
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(TestResultHandler));

		// Act
		var result = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert
		result.ShouldBe("test-result");
	}

	#endregion

	#region Compiled Invoker Creation Tests

	[Fact]
	public void GetInvoker_WithCompiledRegistration_ReturnsInvoker()
	{
		// Arrange - The constructor registers this closed adapter.

		// Act
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(CompiledVoidHandler));

		// Assert
		_ = invoker.ShouldNotBeNull();
	}

	[Fact]
	public async Task CompiledInvoker_WithVoidHandler_ExecutesHandler()
	{
		// Arrange
		var handler = new CompiledVoidHandler();
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(CompiledVoidHandler));

		// Act
		var result = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert
		result.ShouldBeNull();
		handler.WasInvoked.ShouldBeTrue();
	}

	[Fact]
	public async Task CompiledInvoker_WithResultHandler_ReturnsResult()
	{
		// Arrange
		var handler = new CompiledResultHandler { ResultToReturn = "dynamic-result" };
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(CompiledResultHandler));

		// Act
		var result = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert
		result.ShouldBe("dynamic-result");
	}

	[Fact]
	public async Task CompiledInvoker_WithIntResultHandler_ReturnsIntResult()
	{
		// Arrange
		var handler = new CompiledIntResultHandler { ResultToReturn = 42 };
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(CompiledIntResultHandler));

		// Act
		var result = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert
		result.ShouldBe(42);
	}

	[Fact]
	public async Task CompiledInvoker_PropagatesCancellation()
	{
		// Arrange
		var handler = new CancellationAwareHandler();
		var message = new TestMessage();
		using var cts = new CancellationTokenSource();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(CancellationAwareHandler));

		// Act
		_ = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), cts.Token);

		// Assert
		handler.ReceivedToken.ShouldBe(cts.Token);
	}

	#endregion

	#region Caching Behavior Tests

	[Fact]
	public void GetInvoker_CalledMultipleTimes_ReturnsSameInvoker()
	{
		// Arrange & Act
		var invoker1 = HandlerInvokerRegistry.GetInvoker(typeof(CachedHandler));
		var invoker2 = HandlerInvokerRegistry.GetInvoker(typeof(CachedHandler));

		// Assert
		invoker1.ShouldBe(invoker2);
	}

	[Fact]
	public async Task GetInvoker_UnderConcurrentAccess_IsThreadSafe()
	{
		// Arrange
		const int concurrentOperations = 50;
		var invokers = new ConcurrentBag<Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>>();

		// Pre-warm the cache with a single call to ensure deterministic behavior.
		// ConcurrentDictionary.GetOrAdd can invoke the factory multiple times during
		// concurrent races (only one value is stored, but multiple may be created).
		// By pre-warming, all concurrent calls will hit the cached value.
		var cachedInvoker = HandlerInvokerRegistry.GetInvoker(typeof(ThreadSafeHandler));
		cachedInvoker.ShouldNotBeNull();

		// Act
		await Parallel.ForEachAsync(
			Enumerable.Range(0, concurrentOperations),
			new ParallelOptions { MaxDegreeOfParallelism = 10 },
			async (_, _) =>
			{
				var invoker = HandlerInvokerRegistry.GetInvoker(typeof(ThreadSafeHandler));
				if (invoker != null)
				{
					invokers.Add(invoker);
				}

				await Task.Yield();
			});

		// Assert - All should return the same cached invoker
		invokers.Count.ShouldBe(concurrentOperations);
		invokers.All(i => ReferenceEquals(i, cachedInvoker)).ShouldBeTrue();
	}

	#endregion

	#region Exception Handling Tests

	[Fact]
	public async Task CompiledInvoker_PropagatesExceptionFromHandler()
	{
		// Arrange
		var handler = new ThrowingHandler { ExceptionToThrow = new InvalidOperationException("Handler error") };
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(ThrowingHandler));

		// Act & Assert
		// TargetInvocationException is now unwrapped — the original exception propagates directly
		var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
			invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));

		ex.Message.ShouldBe("Handler error");
	}

	[Fact]
	public void GetInvoker_WithNoHandleAsyncMethod_ThrowsInvalidOperation()
	{
		// Arrange & Act & Assert
		var ex = Should.Throw<InvalidOperationException>(() =>
			HandlerInvokerRegistry.GetInvoker(typeof(InvalidHandler)));

		ex.Message.ShouldContain("No compiled invoker registered");
	}

	[Fact]
	public void GetInvoker_WithWrongParameterCount_ThrowsInvalidOperation()
	{
		// Arrange & Act & Assert
		var ex = Should.Throw<InvalidOperationException>(() =>
			HandlerInvokerRegistry.GetInvoker(typeof(WrongParameterCountHandler)));

		ex.Message.ShouldContain("RegisterInvoker");
	}

	#endregion

	#region Async/Await Pattern Verification Tests

	[Fact]
	public async Task CompiledInvoker_UsesAsyncAwait_NotContinueWith()
	{
		// Arrange - This test verifies the behavior that async/await provides
		// by checking that the invoker properly awaits the handler
		var handler = new DelayedHandler { DelayMs = 50 };
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(DelayedHandler));

		// Act
		var stopwatch = System.Diagnostics.Stopwatch.StartNew();
		_ = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		stopwatch.Stop();

		// Assert - The await should have completed after the delay
		stopwatch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(40); // Allow some variance
		handler.WasInvoked.ShouldBeTrue();
	}

	[Fact]
	public async Task CompiledInvoker_WithDelayedResultHandler_AwaitsProperly()
	{
		// Arrange
		var handler = new DelayedResultHandler { DelayMs = 50, ResultToReturn = "delayed-result" };
		var message = new TestMessage();
		var invoker = HandlerInvokerRegistry.GetInvoker(typeof(DelayedResultHandler));

		// Act
		var stopwatch = System.Diagnostics.Stopwatch.StartNew();
		var result = await invoker(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		stopwatch.Stop();

		// Assert
		stopwatch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(40);
		result.ShouldBe("delayed-result");
	}

	#endregion

	#region Test Fixtures

	private sealed class TestMessage : IDispatchMessage
	{
		public Guid Id { get; } = Guid.NewGuid();
		public string MessageId { get; } = Guid.NewGuid().ToString();
		public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
		public MessageKinds Kind { get; } = MessageKinds.Action;
		public IReadOnlyDictionary<string, object> Headers { get; } = new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => GetType().FullName ?? "TestMessage";
		public IMessageFeatures Features { get; } = new DefaultMessageFeatures();
	}

	private sealed class TestVoidHandler
	{
		public bool WasInvoked { get; private set; }

		public Task HandleAsync(TestMessage message, CancellationToken ct)
		{
			WasInvoked = true;
			return Task.CompletedTask;
		}
	}

	private sealed class TestResultHandler
	{
		public string ResultToReturn { get; set; } = string.Empty;

		public Task<string> HandleAsync(TestMessage message, CancellationToken ct)
		{
			return Task.FromResult(ResultToReturn);
		}
	}

	private sealed class CompiledVoidHandler
	{
		public bool WasInvoked { get; private set; }

		public Task HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			WasInvoked = true;
			return Task.CompletedTask;
		}
	}

	private sealed class CompiledResultHandler
	{
		public string ResultToReturn { get; set; } = string.Empty;

		public Task<string> HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			return Task.FromResult(ResultToReturn);
		}
	}

	private sealed class CompiledIntResultHandler
	{
		public int ResultToReturn { get; set; }

		public Task<int> HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			return Task.FromResult(ResultToReturn);
		}
	}

	private sealed class CancellationAwareHandler
	{
		public CancellationToken ReceivedToken { get; private set; }

		public Task HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			ReceivedToken = ct;
			return Task.CompletedTask;
		}
	}

	private sealed class CachedHandler
	{
		public Task HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			return Task.CompletedTask;
		}
	}

	private sealed class ThreadSafeHandler
	{
		public Task HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			return Task.CompletedTask;
		}
	}

	private sealed class ThrowingHandler
	{
		public InvalidOperationException ExceptionToThrow { get; set; } = new("Default error");

		public Task HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			throw ExceptionToThrow;
		}
	}

	private sealed class InvalidHandler
	{
		// No HandleAsync method - should cause error
		public void DoSomethingElse()
		{
		}
	}

	private sealed class WrongParameterCountHandler
	{
		// Wrong parameter count - should cause error
		public Task HandleAsync(IDispatchMessage message)
		{
			return Task.CompletedTask;
		}
	}

	private sealed class DelayedHandler
	{
		public int DelayMs { get; set; }
		public bool WasInvoked { get; private set; }

		public async Task HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			await global::Tests.Shared.Infrastructure.TestTiming.PauseAsync(DelayMs, ct);
			WasInvoked = true;
		}
	}

	private sealed class DelayedResultHandler
	{
		public int DelayMs { get; set; }
		public string ResultToReturn { get; set; } = string.Empty;

		public async Task<string> HandleAsync(IDispatchMessage message, CancellationToken ct)
		{
			await global::Tests.Shared.Infrastructure.TestTiming.PauseAsync(DelayMs, ct);
			return ResultToReturn;
		}
	}

	#endregion
}

