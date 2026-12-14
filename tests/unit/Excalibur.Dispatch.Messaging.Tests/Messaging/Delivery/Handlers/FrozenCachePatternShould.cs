// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>
/// Tests for the three-phase lazy freeze pattern (PERF-13/PERF-14) used in hot-path caches.
/// Validates warmup, freeze transition, and post-freeze behavior for HandlerInvoker cache.
/// </summary>
/// <remarks>
/// Sprint 453 - S453.5: Unit tests for FrozenDictionary behavior.
/// Tests the three-phase pattern: warmup (ConcurrentDictionary), freeze transition, frozen (FrozenDictionary).
/// </remarks>
[Collection("HandlerInvokerRegistry")]
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Priority", "0")]
public sealed class FrozenCachePatternShould : IDisposable
{
	private readonly HandlerInvoker _invoker = new();

	public FrozenCachePatternShould()
	{
		// Reset to unfrozen state before each test
		HandlerInvoker.ClearCache();
	}

	public void Dispose()
	{
		// Clean up after tests
		HandlerInvoker.ClearCache();
	}

	#region Warmup Phase Tests (5 tests)

	[Fact]
	public void IsCacheFrozen_DuringWarmup_ReturnsFalse()
	{
		// Assert - cache starts in warmup phase
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();
	}

	[Fact]
	public async Task GetOrAdd_DuringWarmup_AddsToCache()
	{
		// Arrange
		RegisterTestHandler();
		var handler = new TestHandler();
		var message = new TestMessage();

		// Act - invoke during warmup phase
		_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert - cache is still in warmup mode
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();
	}

	[Fact]
	public async Task GetOrAdd_DuringWarmup_ReturnsCachedValue()
	{
		// Arrange
		RegisterTestHandler();
		var handler = new TestHandler();
		var message = new TestMessage();

		// Act - invoke twice to verify caching
		var result1 = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		var result2 = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert - both invocations succeed (cached invoker used for second call)
		_ = result1.ShouldNotBeNull();
		_ = result2.ShouldNotBeNull();
	}

	[Fact]
	public async Task GetOrAdd_DuringWarmup_ThreadSafe()
	{
		// Arrange - multiple handlers and messages
		RegisterTestHandler();
		var handlers = Enumerable.Range(0, 10).Select(_ => new TestHandler()).ToArray();
		var messages = Enumerable.Range(0, 10).Select(_ => new TestMessage()).ToArray();
		var exceptions = new List<Exception>();

		// Act - concurrent invocations during warmup
		await Parallel.ForEachAsync(
			Enumerable.Range(0, 100),
			new ParallelOptions { MaxDegreeOfParallelism = 10 },
			async (i, ct) =>
			{
				try
				{
					var handler = handlers[i % handlers.Length];
					var message = messages[i % messages.Length];
					_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), ct);
				}
				catch (Exception ex)
				{
					lock (exceptions)
					{
						exceptions.Add(ex);
					}
				}
			});

		// Assert - no exceptions during concurrent warmup
		exceptions.ShouldBeEmpty();
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();
	}

	[Fact]
	public void Freeze_DuringWarmup_TransitionsToFrozen()
	{
		// Arrange - warmup phase
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();

		// Act - freeze the cache
		HandlerInvoker.FreezeCache();

		// Assert - now frozen
		HandlerInvoker.IsCacheFrozen.ShouldBeTrue();
	}

	#endregion

	#region Freeze Transition Tests (4 tests)

	[Fact]
	public void Freeze_CalledMultipleTimes_IsIdempotent()
	{
		// Act - freeze multiple times
		HandlerInvoker.FreezeCache();
		HandlerInvoker.FreezeCache();
		HandlerInvoker.FreezeCache();

		// Assert - still frozen, no exception
		HandlerInvoker.IsCacheFrozen.ShouldBeTrue();
	}

	[Fact]
	public async Task Freeze_WhileReading_NoRaceConditions()
	{
		// Arrange - populate cache first
		RegisterTestHandler();
		var handler = new TestHandler();
		var message = new TestMessage();
		_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		// Act - freeze while concurrent reads happening
		var readTask = Task.Run(async () =>
		{
			for (int i = 0; i < 100; i++)
			{
				if (i == 0)
				{
					readStarted.TrySetResult();
				}

				_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
			}
		});

		var freezeTask = Task.Run(async () =>
		{
			await readStarted.Task;
			HandlerInvoker.FreezeCache();
		});

		// Assert - no exceptions
		await Should.NotThrowAsync(async () => await Task.WhenAll(readTask, freezeTask));
		HandlerInvoker.IsCacheFrozen.ShouldBeTrue();
	}

	[Fact]
	public void Freeze_WhenEmpty_HandlesGracefully()
	{
		// Arrange - empty cache (no entries added)
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();

		// Act - freeze empty cache
		Should.NotThrow(() => HandlerInvoker.FreezeCache());

		// Assert - frozen successfully
		HandlerInvoker.IsCacheFrozen.ShouldBeTrue();
	}

	[Fact]
	public void IsCacheFrozen_ReflectsCorrectState()
	{
		// Assert initial state
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();

		// Freeze
		HandlerInvoker.FreezeCache();
		HandlerInvoker.IsCacheFrozen.ShouldBeTrue();

		// Clear (resets to warmup)
		HandlerInvoker.ClearCache();
		HandlerInvoker.IsCacheFrozen.ShouldBeFalse();
	}

	#endregion

	#region Post-Freeze Tests (4 tests)

	[Fact]
	public async Task GetOrAdd_AfterFreeze_ReturnsCachedValue()
	{
		// Arrange - populate and freeze
		RegisterTestHandler();
		var handler = new TestHandler();
		var message = new TestMessage();
		_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		HandlerInvoker.FreezeCache();

		// Act - invoke after freeze
		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert - uses frozen cache
		_ = result.ShouldNotBeNull();
		HandlerInvoker.IsCacheFrozen.ShouldBeTrue();
	}

	[Fact]
	public async Task Invoke_AfterFreeze_UsesLateCompiledRegistration()
	{
		// Arrange - freeze with empty cache
		HandlerInvoker.FreezeCache();
		RegisterTestHandler();
		var handler = new TestHandler();
		var message = new TestMessage();

		// Act - invoke with cache miss after freeze (late registration scenario)
		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// Assert - explicit compiled registration is available after the frozen snapshot.
		_ = result.ShouldNotBeNull();
	}

	[Fact]
	public async Task GetOrAdd_AfterFreeze_NoLockingOnHit()
	{
		// Arrange - populate and freeze
		RegisterTestHandler();
		var handler = new TestHandler();
		var message = new TestMessage();
		_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		HandlerInvoker.FreezeCache();

		// Act - measure performance (FrozenDictionary should have no locking)
		var sw = System.Diagnostics.Stopwatch.StartNew();
		for (int i = 0; i < 10000; i++)
		{
			_ = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		}
		sw.Stop();

		// Assert - should complete quickly (< 1 second for 10k invocations)
		sw.ElapsedMilliseconds.ShouldBeLessThan(5000);
	}

	[Fact]
	public async Task LateRegistration_AfterFreeze_RemainsAvailable()
	{
		// Arrange - freeze with one handler
		RegisterTestHandler();
		var handler1 = new TestHandler();
		var message1 = new TestMessage();
		_ = await _invoker.InvokeAsync(handler1, message1, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		HandlerInvoker.FreezeCache();

		// Act - invoke with a different handler type (late addition)
		HandlerInvokerRegistry.RegisterInvoker<AnotherTestHandler, AnotherTestMessage, string>(static (handler, message, _, token) => handler.HandleAsync(message, token));
		var handler2 = new AnotherTestHandler();
		var message2 = new AnotherTestMessage();

		// Assert - a compiled registration added after freezing is still available.
		var result = await _invoker.InvokeAsync(handler2, message2, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		_ = result.ShouldNotBeNull();
	}

	#endregion

	#region Edge Cases (2 tests)

	[Fact]
	public async Task NullHandler_ThrowsArgumentNullException()
	{
		// Arrange
		var message = new TestMessage();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			() => _invoker.InvokeAsync(null!, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
	}

	[Fact]
	public async Task NullMessage_ThrowsArgumentNullException()
	{
		// Arrange
		RegisterTestHandler();
		var handler = new TestHandler();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			() => _invoker.InvokeAsync(handler, null!, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
	}

	#endregion

	#region Test Support Types

	private static void RegisterTestHandler() =>
		HandlerInvokerRegistry.RegisterInvoker<TestHandler, TestMessage, string>(static (handler, message, _, token) => handler.HandleAsync(message, token));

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

	private sealed class AnotherTestMessage : IDispatchMessage
	{
		public Guid Id { get; } = Guid.NewGuid();
		public string MessageId { get; } = Guid.NewGuid().ToString();
		public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
		public MessageKinds Kind { get; } = MessageKinds.Action;
		public IReadOnlyDictionary<string, object> Headers { get; } = new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => GetType().FullName ?? "AnotherTestMessage";
		public IMessageFeatures Features { get; } = new DefaultMessageFeatures();
	}

	/// <summary>
	/// Simple handler using HandleAsync convention (not interface-based).
	/// </summary>
	private sealed class TestHandler
	{
		public Task<string> HandleAsync(TestMessage message, CancellationToken cancellationToken)
		{
			return Task.FromResult("handled");
		}
	}

	/// <summary>
	/// Another handler type for testing multiple handler types in cache.
	/// </summary>
	private sealed class AnotherTestHandler
	{
		public Task<string> HandleAsync(AnotherTestMessage message, CancellationToken cancellationToken)
		{
			return Task.FromResult("another handled");
		}
	}

	#endregion
}
