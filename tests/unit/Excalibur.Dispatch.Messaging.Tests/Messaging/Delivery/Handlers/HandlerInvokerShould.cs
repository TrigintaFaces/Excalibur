// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;

using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>
/// Tests for <see cref="HandlerInvoker"/> - the default handler invoker using compiled registrations.
/// </summary>
/// <remarks>
/// Sprint 413 - Task T413.2: HandlerInvoker tests (81.3% → 95%).
/// </remarks>
[Collection("HandlerInvokerRegistry")]
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Priority", "0")]
[Trait("Pattern", "Handler")]
public sealed class HandlerInvokerShould : IDisposable
{
	private readonly HandlerInvoker _invoker = new();

	public HandlerInvokerShould()
	{
		HandlerInvokerRegistry.RegisterInvoker<TaskOnlyHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<TaskResultHandler, TestMessage, int>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<TaskStringHandler, TestMessage, string>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<TaskBoolTrueHandler, TestMessage, bool>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<TaskBoolFalseHandler, TestMessage, bool>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<ValueTaskOnlyHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<ValueTaskResultHandler, TestMessage, int>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<ValueTaskBoolHandler, TestMessage, bool>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<BatchResultHandler, TestMessage, IReadOnlyList<IMessageResult>>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<ThrowingHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
		HandlerInvokerRegistry.RegisterInvoker<CancellationAwareHandler, TestMessage>(static (h, m, _, ct) => h.HandleAsync(m, ct));
	}

	public void Dispose()
	{
		// Clear cache between tests to ensure isolation
		HandlerInvoker.ClearCache();
	}

	#region Null Argument Validation Tests

	[Fact]
	public async Task ThrowArgumentNullException_WhenHandlerIsNull()
	{
		var message = new TestMessage();

		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_invoker.InvokeAsync(null!, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenMessageIsNull()
	{
		var handler = new TaskOnlyHandler();

		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_invoker.InvokeAsync(handler, null!, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
	}

	#endregion

	#region Task Return Type Tests

	[Fact]
	public async Task InvokeHandlerReturningTaskCompletesWithNullResult()
	{
		var handler = new TaskOnlyHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task InvokeHandlerReturningTaskOfTUnwrapsResult()
	{
		var handler = new TaskResultHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeOfType<int>().ShouldBe(42);
	}

	[Fact]
	public async Task InvokeHandlerReturningTaskOfStringUnwrapsResult()
	{
		var handler = new TaskStringHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeOfType<string>().ShouldBe("hello");
	}

	[Fact]
	public async Task InvokeHandlerReturningTaskOfBoolUseCachedTrueValue()
	{
		var handler = new TaskBoolTrueHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeOfType<bool>().ShouldBeTrue();
	}

	[Fact]
	public async Task InvokeHandlerReturningTaskOfBoolUseCachedFalseValue()
	{
		var handler = new TaskBoolFalseHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeOfType<bool>().ShouldBeFalse();
	}

	#endregion

	#region ValueTask Return Type Tests

	[Fact]
	public async Task InvokeHandlerReturningValueTaskCompletesWithNullResult()
	{
		var handler = new ValueTaskOnlyHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task InvokeHandlerReturningValueTaskOfTUnwrapsResult()
	{
		var handler = new ValueTaskResultHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeOfType<int>().ShouldBe(99);
	}

	[Fact]
	public async Task InvokeHandlerReturningValueTaskOfBoolUseCachedValue()
	{
		var handler = new ValueTaskBoolHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		result.ShouldBeOfType<bool>().ShouldBeTrue();
	}

	[Fact]
	public async Task InvokeHandlerReturningValueTaskOfCollectionPropagatesBatchResults()
	{
		var handler = new BatchResultHandler();
		var message = new TestMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		_ = result.ShouldBeAssignableTo<IReadOnlyList<IMessageResult>>();
		var batchResults = (IReadOnlyList<IMessageResult>)result!;
		batchResults.Count.ShouldBe(1);
		batchResults[0].Succeeded.ShouldBeTrue();
	}

	#endregion

	#region Exception Handling Tests

	[Fact]
	public async Task ThrowInvalidOperationException_WhenHandlerHasNoHandleAsyncMethod()
	{
		var handler = new NoHandleAsyncHandler();
		var message = new TestMessage();

		_ = await Should.ThrowAsync<InvalidOperationException>(() =>
			_invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
	}

	[Fact]
	public async Task PropagateException_WhenHandlerThrows()
	{
		var handler = new ThrowingHandler();
		var message = new TestMessage();

		var exception = await Should.ThrowAsync<InvalidOperationException>(() =>
			_invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));

		exception.Message.ShouldBe("Handler failed");
	}

	[Fact]
	public async Task PropagateOperationCanceledException_WhenCancelled()
	{
		var handler = new CancellationAwareHandler();
		var message = new TestMessage();
		using var cts = new CancellationTokenSource();
		cts.Cancel();

		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), cts.Token));
	}

	#endregion

	#region Caching Tests

	[Fact]
	public async Task CacheInvokerForRepeatedCalls()
	{
		var handler = new TaskResultHandler();
		var message = new TestMessage();

		// First call selects the registered plan
		var result1 = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		result1.ShouldBe(42);

		// Repeated selection must preserve the registered behavior
		var result2 = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		result2.ShouldBe(42);
	}

	[Fact]
	public async Task UseDifferentInvokersForDifferentHandlerTypes()
	{
		var handler1 = new TaskResultHandler();
		var handler2 = new ValueTaskResultHandler();
		var message = new TestMessage();

		var result1 = await _invoker.InvokeAsync(handler1, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		result1.ShouldBe(42);

		var result2 = await _invoker.InvokeAsync(handler2, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		result2.ShouldBe(99);
	}

	[Fact]
	public async Task Prefer_Precompiled_Generated_Invoker_When_Available()
	{
		// Register a synthetic invoker via the public HandlerInvokerRegistry API
		// (generated module initializers now use the complete generated bridge).
		HandlerInvoker.ClearCache();
		HandlerInvokerRegistry.ClearCache();
		_ = Interlocked.Exchange(ref s_syntheticPrecompiledInvocations, 0);

		HandlerInvokerRegistry.RegisterInvoker<PrecompiledPathHandler, PrecompiledPathMessage, int>(
			(handler, message, context, ct) =>
			{
				_ = Interlocked.Increment(ref s_syntheticPrecompiledInvocations);
				return Task.FromResult(777);
			});

		var handler = new PrecompiledPathHandler();
		var message = new PrecompiledPathMessage();

		var result = await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);

		// The registered invoker (returns 777) should be preferred over
		// the handler method (which would return 13).
		result.ShouldBe(777);
		Volatile.Read(ref s_syntheticPrecompiledInvocations).ShouldBe(1);
	}

	#endregion

	#region Test Fixtures

	private static int s_syntheticPrecompiledInvocations;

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

	// Task return type handlers
	private sealed class TaskOnlyHandler
	{
		public Task HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> Task.CompletedTask;
	}

	private sealed class TaskResultHandler
	{
		public async Task<int> HandleAsync(TestMessage message, CancellationToken cancellationToken)
		{
			await global::Tests.Shared.Infrastructure.TestTiming.PauseAsync(10, cancellationToken).ConfigureAwait(false);
			return 42;
		}
	}

	private sealed class TaskStringHandler
	{
		public Task<string> HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> Task.FromResult("hello");
	}

	private sealed class TaskBoolTrueHandler
	{
		public Task<bool> HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> Task.FromResult(true);
	}

	private sealed class TaskBoolFalseHandler
	{
		public Task<bool> HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> Task.FromResult(false);
	}

	// ValueTask return type handlers
	private sealed class ValueTaskOnlyHandler
	{
		public ValueTask HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;
	}

	private sealed class ValueTaskResultHandler
	{
		public ValueTask<int> HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> ValueTask.FromResult(99);
	}

	private sealed class ValueTaskBoolHandler
	{
		public ValueTask<bool> HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> ValueTask.FromResult(true);
	}

	private sealed class BatchResultHandler
	{
		public ValueTask<IReadOnlyList<IMessageResult>> HandleAsync(TestMessage message, CancellationToken cancellationToken)
		{
			IReadOnlyList<IMessageResult> results = new[] { MessageResult.Success() };
			return ValueTask.FromResult(results);
		}
	}

	// Exception/error handlers
	private sealed class NoHandleAsyncHandler
	{
		// Intentionally no HandleAsync method
		public void SomeOtherMethod() { }
	}

	private sealed class ThrowingHandler
	{
		public Task HandleAsync(TestMessage message, CancellationToken cancellationToken)
			=> throw new InvalidOperationException("Handler failed");
	}

	private sealed class CancellationAwareHandler
	{
		public Task HandleAsync(TestMessage message, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return Task.CompletedTask;
		}
	}

	private sealed class PrecompiledPathMessage : IDispatchMessage
	{
		public Guid Id { get; } = Guid.NewGuid();
		public string MessageId { get; } = Guid.NewGuid().ToString();
		public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
		public MessageKinds Kind { get; } = MessageKinds.Action;
		public IReadOnlyDictionary<string, object> Headers { get; } = new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => GetType().FullName ?? "PrecompiledPathMessage";
		public IMessageFeatures Features { get; } = new DefaultMessageFeatures();
	}

	private sealed class PrecompiledPathHandler
	{
		public Task<int> HandleAsync(PrecompiledPathMessage message, CancellationToken cancellationToken)
			=> Task.FromResult(13);
	}

	#endregion
}

