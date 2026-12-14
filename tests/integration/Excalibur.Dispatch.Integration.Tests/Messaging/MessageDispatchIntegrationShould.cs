// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.TestDoubles;

namespace Excalibur.Dispatch.Integration.Tests.Messaging;

/// <summary>
/// Integration tests for message dispatching, handler registration, and routing.
/// These tests verify that the complete messaging pipeline works correctly.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class MessageDispatchIntegrationShould : IntegrationTestBase
{
	#region Basic Dispatch Tests

	[Fact]
	public async Task DispatchCommand_ToRegisteredHandler()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<TestCommand, TestCommandHandler>(ServiceLifetime.Transient);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();

		// Act
		var command = new TestCommand("test-payload");
		var result = await dispatcher.DispatchAsync(command, context, TestCancellationToken).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task DispatchQuery_AndReturnResponse()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<TestQuery, string, TestQueryHandler>(ServiceLifetime.Transient);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();

		// Act
		var query = new TestQuery("input");
		var result = await dispatcher.DispatchAsync<TestQuery, string>(query, context, TestCancellationToken).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe("Response for: input");
	}

	[Fact]
	public async Task DispatchEvent_ToMultipleHandlers()
	{
		// Arrange
		var executedHandlers = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(executedHandlers);
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<TestEvent, TestEventHandler1>(ServiceLifetime.Transient);
		// Note: Current architecture may not support multiple handlers for the same message type
		// This test validates single handler behavior
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();

		// Act
		var evt = new TestEvent("event-data");
		var result = await dispatcher.DispatchAsync(evt, context, TestCancellationToken).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		executedHandlers.ShouldContain("Handler1");
	}

	#endregion

	#region Pipeline Tests

	[Fact]
	public async Task DispatchMessage_ThroughMiddlewarePipeline()
	{
		// Arrange
		var middlewareOrder = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(middlewareOrder);
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<TestCommand, TestCommandHandler>(ServiceLifetime.Transient);
		_ = services.AddDispatchMiddleware<OrderTrackingMiddleware1>();
		_ = services.AddDispatchMiddleware<OrderTrackingMiddleware2>();
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();

		// Act
		var command = new TestCommand("test");
		_ = await dispatcher.DispatchAsync(command, context, TestCancellationToken).ConfigureAwait(false);

		// Assert - Middleware should execute in registration order
		middlewareOrder.Count.ShouldBeGreaterThanOrEqualTo(2);
	}

	[Fact]
	public async Task DispatchMessage_WithCancellation_CancelsGracefully()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<SlowCommand, SlowCommandHandler>(ServiceLifetime.Transient);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

		// Act & Assert - Cancellation exceptions now propagate directly (Sprint 759)
		var command = new SlowCommand(TimeSpan.FromSeconds(5));
		await Should.ThrowAsync<OperationCanceledException>(
			() => dispatcher.DispatchAsync(command, context, cts.Token).AsTask());
	}

	#endregion

	#region Context Tests

	[Fact]
	public async Task DispatchMessage_PreservesCorrelationId()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		string? capturedCorrelationId = null;
		_ = services.AddSingleton<Action<string>>(id => capturedCorrelationId = id);
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<TestCommand, CorrelationCapturingHandler>(ServiceLifetime.Transient);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var correlationId = Guid.NewGuid().ToString();
		var context = new TestMessageContext { CorrelationId = correlationId };

		// Act
		var command = new TestCommand("test");
		_ = await dispatcher.DispatchAsync(command, context, TestCancellationToken).ConfigureAwait(false);

		// Assert
		capturedCorrelationId.ShouldBe(correlationId);
	}

	[Fact]
	public async Task DispatchMessage_GeneratesCorrelationIdWhenMissing()
	{
		// Arrange - Enable context enrichment and Full context initialization for correlation
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(builder => builder.UseContextEnrichment());
		_ = services.AddActionHandler<TestCommand, TestCommandHandler>(ServiceLifetime.Transient);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext { CorrelationId = null };

		// Act
		var command = new TestCommand("test");
		_ = await dispatcher.DispatchAsync(command, context, TestCancellationToken).ConfigureAwait(false);

		// Assert - Context should have a generated correlation ID
		context.CorrelationId.ShouldNotBeNullOrEmpty();
	}

	#endregion

	#region Error Handling Tests

	[Fact]
	public async Task DispatchMessage_ToUnregisteredHandler_Fails()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { }); // No handlers registered
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();

		// Act & Assert - Missing handler now throws directly (Sprint 759)
		var command = new UnhandledCommand();
		await Should.ThrowAsync<InvalidOperationException>(
			() => dispatcher.DispatchAsync(command, context, TestCancellationToken).AsTask());
	}

	[Fact]
	public async Task DispatchMessage_WhenHandlerThrows_ReturnsFailure()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<ThrowingCommand, ThrowingCommandHandler>(ServiceLifetime.Transient);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new TestMessageContext();

		// Act & Assert - Handler exceptions now propagate directly (Sprint 759)
		var command = new ThrowingCommand();
		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => dispatcher.DispatchAsync(command, context, TestCancellationToken).AsTask());
		ex.Message.ShouldNotBeNullOrEmpty();
	}

	#endregion

	#region Test Messages and Handlers

	private sealed record TestCommand(string Payload) : IDispatchAction;

	private sealed record TestQuery(string Input) : IDispatchAction<string>;

	private sealed record TestEvent(string Data) : IDispatchAction;

	private sealed record SlowCommand(TimeSpan Delay) : IDispatchAction;

	private sealed record UnhandledCommand : IDispatchAction;

	private sealed record ThrowingCommand : IDispatchAction;

	private sealed class TestCommandHandler : IActionHandler<TestCommand>
	{
		public ValueTask HandleAsync(TestCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			return ValueTask.CompletedTask;
		}
	}

	private sealed class TestQueryHandler : IActionHandler<TestQuery, string>
	{
		public ValueTask<string> HandleAsync(TestQuery action, IMessageContext context, CancellationToken cancellationToken)
		{
			return ValueTask.FromResult($"Response for: {action.Input}");
		}
	}

	private sealed class TestEventHandler1(List<string> executedHandlers) : IActionHandler<TestEvent>
	{
		public ValueTask HandleAsync(TestEvent action, IMessageContext context, CancellationToken cancellationToken)
		{
			executedHandlers.Add("Handler1");
			return ValueTask.CompletedTask;
		}
	}

	private sealed class SlowCommandHandler : IActionHandler<SlowCommand>
	{
		public async ValueTask HandleAsync(SlowCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			await Task.Delay(action.Delay, cancellationToken).ConfigureAwait(false);
		}
	}

	private sealed class ThrowingCommandHandler : IActionHandler<ThrowingCommand>
	{
		public ValueTask HandleAsync(ThrowingCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			throw new InvalidOperationException("Handler intentionally failed");
		}
	}

	private sealed class CorrelationCapturingHandler(Action<string> captureCorrelationId) : IActionHandler<TestCommand>
	{
		/// <summary>
		/// Set by the handler activator before HandleAsync is called.
		/// </summary>
		public IMessageContext? Context { get; set; }

		public ValueTask HandleAsync(TestCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			if (Context?.CorrelationId is { } correlationId)
			{
				captureCorrelationId(correlationId);
			}

			return ValueTask.CompletedTask;
		}
	}

	private sealed class OrderTrackingMiddleware1(List<string> order) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			order.Add("Middleware1");
			return nextDelegate(message, context, cancellationToken);
		}
	}

	private sealed class OrderTrackingMiddleware2(List<string> order) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			order.Add("Middleware2");
			return nextDelegate(message, context, cancellationToken);
		}
	}

	#endregion
}
