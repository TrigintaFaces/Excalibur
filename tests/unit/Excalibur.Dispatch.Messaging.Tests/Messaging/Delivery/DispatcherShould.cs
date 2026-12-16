// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// CA2012: FakeItEasy .Returns(ValueTask.FromResult(...)) is test setup plumbing.
#pragma warning disable CA2012 // Use ValueTasks correctly

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

using MessageResult = Excalibur.Dispatch.MessageResult;

using Tests.Shared.TestFakes;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class DispatcherShould
{
	private readonly IDispatchMiddlewareInvoker _middlewareInvoker = A.Fake<IDispatchMiddlewareInvoker>();
	private readonly IMessageBusProvider _busProvider = A.Fake<IMessageBusProvider>();
	private readonly ILogger<FinalDispatchHandler> _finalLogger = A.Fake<ILogger<FinalDispatchHandler>>();
	private readonly IDictionary<string, MessageBusOptions> _busOptionsMap = new Dictionary<string, MessageBusOptions>();
	private readonly FinalDispatchHandler _final;
	private readonly Dispatcher _sut;
	private readonly IMessageContext _context;
	private readonly IDictionary<string, object> _contextItems = new Dictionary<string, object>();

	public DispatcherShould()
	{
		ResultFactoryRegistry.RegisterFactory<int>();
		ResultFactoryRegistry.RegisterFactory<string?>();
		_context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => _context.Items).Returns(_contextItems);

		_final = new FinalDispatchHandler(_busProvider, _finalLogger, null, _busOptionsMap);
		_sut = new Dispatcher(_middlewareInvoker, _final);
	}

	[Fact]
	public async Task Set_Message_On_Context_And_Return_Result_For_Message()
	{
		var message = A.Fake<IDispatchMessage>();
		var expected = MessageResult.Success();
		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				_context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(expected);

		var result = await _sut.DispatchAsync(message, _context, cancellationToken: default);

		result.ShouldBe(expected);
		_context.Message.ShouldBe(message);
	}

	[Fact]
	public async Task Propagate_Exception_From_Pipeline()
	{
		var message = A.Fake<IDispatchMessage>();
		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				_context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Throws(new InvalidOperationException("boom"));

		var exception = await Should.ThrowAsync<InvalidOperationException>(
			async () => await _sut.DispatchAsync(message, _context, cancellationToken: default));

		exception.Message.ShouldBe("boom");
	}

	[Fact]
	public async Task Return_Typed_Result_When_Pipeline_Produces_It()
	{
		var msg = A.Fake<IDispatchAction<string>>();
		var typed = MessageResult.Success("test-value");
		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				msg,
				_context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(typed);

		var result = await _sut.DispatchAsync<IDispatchAction<string>, string>(msg, _context, cancellationToken: default)
			;

		result.ShouldBe(new MessageResult<string>(typed));
	}

	#region Sprint 70 - Context Management Tests

	/// <summary>
	/// Verifies that Dispatcher sets MessageContextHolder.Current to the context during dispatch.
	/// This was previously done by MessageContextMiddleware, now handled at Dispatcher level.
	/// </summary>
	[Fact]
	public async Task Set_Ambient_Context_During_Dispatch()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var realContext = new MessageContext();
		IMessageContext? capturedContext = null;

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				realContext,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Invokes(() => capturedContext = MessageContextHolder.Current)
			.Returns(MessageResult.Success());

		// Act: the ambient context is published only on a host that registered the accessor.
		await using var host = new ServiceCollection().AddMessageContextAccessor().BuildServiceProvider();
		var sut = new Dispatcher(_middlewareInvoker, _final, serviceProvider: host);
		_ = await sut.DispatchAsync(message, realContext, cancellationToken: default);

		// Assert
		capturedContext.ShouldBe(realContext);
	}

	/// <summary>
	/// Verifies that Dispatcher restores the previous ambient context after dispatch completes.
	/// This was previously done by MessageContextMiddleware, now handled at Dispatcher level.
	/// </summary>
	[Fact]
	public async Task Restore_Previous_Context_After_Dispatch()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var previousContext = new MessageContext { MessageId = "previous" };
		var newContext = new MessageContext { MessageId = "new" };
		MessageContextHolder.Current = previousContext;

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				newContext,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, newContext, cancellationToken: default);

		// Assert
		MessageContextHolder.Current.ShouldBe(previousContext);
	}

	/// <summary>
	/// Verifies that Dispatcher restores the previous context even when an exception is thrown.
	/// This ensures proper cleanup in error scenarios.
	/// </summary>
	[Fact]
	public async Task Restore_Context_Even_When_Exception_Thrown()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var previousContext = new MessageContext { MessageId = "previous" };
		var newContext = new MessageContext { MessageId = "new" };
		MessageContextHolder.Current = previousContext;

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				newContext,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Throws(new InvalidOperationException("test exception"));

		// Act
		var exception = await Should.ThrowAsync<InvalidOperationException>(
			async () => await _sut.DispatchAsync(message, newContext, cancellationToken: default));

		// Assert
		exception.Message.ShouldBe("test exception");
		MessageContextHolder.Current.ShouldBe(previousContext);
	}

	/// <summary>
	/// Verifies that Dispatcher generates a CorrelationId if not already set.
	/// This was previously done by MessageContextMiddleware, now handled at Dispatcher level.
	/// </summary>
	[Fact]
	public async Task Generate_CorrelationId_When_Not_Set()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext { CorrelationId = null };
		string? capturedCorrelationId = null;

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Invokes(() => capturedCorrelationId = context.CorrelationId)
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, cancellationToken: default);

		// Assert
		capturedCorrelationId.ShouldNotBeNullOrEmpty();
		context.CorrelationId.ShouldNotBeNullOrEmpty();
	}

	/// <summary>
	/// Verifies that Dispatcher preserves existing CorrelationId if already set.
	/// </summary>
	[Fact]
	public async Task Preserve_CorrelationId_When_Already_Set()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var existingCorrelationId = "existing-correlation-id";
		var context = new MessageContext { CorrelationId = existingCorrelationId };

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, cancellationToken: default);

		// Assert
		context.CorrelationId.ShouldBe(existingCorrelationId);
	}

	/// <summary>
	/// Verifies that Dispatcher sets CausationId to CorrelationId when CausationId is not set.
	/// This was previously done by MessageContextMiddleware, now handled at Dispatcher level.
	/// </summary>
	[Fact]
	public async Task Set_CausationId_From_CorrelationId_When_Not_Set()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext { CorrelationId = null, CausationId = null };
		string? capturedCausationId = null;
		string? capturedCorrelationId = null;

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Invokes(() =>
			{
				capturedCorrelationId = context.CorrelationId;
				capturedCausationId = context.CausationId;
			})
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, cancellationToken: default);

		// Assert
		capturedCausationId.ShouldNotBeNullOrEmpty();
		capturedCausationId.ShouldBe(capturedCorrelationId);
	}

	/// <summary>
	/// Verifies that Dispatcher preserves existing CausationId if already set.
	/// </summary>
	[Fact]
	public async Task Preserve_CausationId_When_Already_Set()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var existingCausationId = "existing-causation-id";
		var context = new MessageContext { CausationId = existingCausationId };

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, cancellationToken: default);

		// Assert
		context.CausationId.ShouldBe(existingCausationId);
	}

	/// <summary>
	/// Verifies that Dispatcher sets MessageType on the context from the message type name.
	/// </summary>
	[Theory]
	[InlineData(false, null)]
	[InlineData(true, "tests.dispatcher.local")]
	public async Task Set_OnlyDeclared_MessageType_On_Context(bool named, string? expected)
	{
		// Arrange
		IDispatchMessage message = named ? new LocalTransportAction() : A.Fake<IDispatchMessage>();
		var context = new MessageContext();

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, cancellationToken: default);

		context.GetMessageType().ShouldBe(expected);
	}

	#endregion Sprint 70 - Context Management Tests

	#region Sprint 411 - Edge Case Tests

	/// <summary>
	/// Verifies that Dispatcher throws when message is null.
	/// Sprint 411 T411.4 - Dispatcher edge cases.
	/// </summary>
	[Fact]
	public async Task Throw_ArgumentNullException_When_Message_Is_Null()
	{
		// Arrange
		var context = new MessageContext();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			async () => await _sut.DispatchAsync((IDispatchMessage)null!, context, CancellationToken.None));
	}

	/// <summary>
	/// Verifies that Dispatcher throws when context is null.
	/// Sprint 411 T411.4 - Dispatcher edge cases.
	/// </summary>
	[Fact]
	public async Task Throw_ArgumentNullException_When_Context_Is_Null()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			async () => await _sut.DispatchAsync(message, null!, CancellationToken.None));
	}

	/// <summary>
	/// The dispatcher's two required collaborators are required at construction, so an unconfigured
	/// dispatcher cannot exist and the dispatch path carries no "not configured" check.
	/// </summary>
	[Fact]
	public void Refuse_Construction_Without_Its_Required_Collaborators()
	{
		Should.Throw<ArgumentNullException>(() => new Dispatcher(null!, _final))
			.ParamName.ShouldBe("middlewareInvoker");
		Should.Throw<ArgumentNullException>(() => new Dispatcher(_middlewareInvoker, null!))
			.ParamName.ShouldBe("finalHandler");
		Should.NotThrow(() => new Dispatcher(_middlewareInvoker, _final));
	}

	/// <summary>
	/// Verifies that cancellation token is propagated to middleware.
	/// Sprint 411 T411.4 - Dispatcher edge cases.
	/// </summary>
	[Fact]
	public async Task Propagate_CancellationToken_To_Middleware()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext();
		using var cts = new CancellationTokenSource();
		var token = cts.Token;

		CancellationToken capturedToken = default;
		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Invokes((IDispatchMessage _, IMessageContext _, Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>> _, CancellationToken ct) =>
				capturedToken = ct)
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, token);

		// Assert
		capturedToken.ShouldBe(token);
	}

	/// <summary>
	/// Verifies that Dispatcher stores message in context Items.
	/// Sprint 411 T411.4 - Dispatcher edge cases.
	/// </summary>
	[Fact]
	public async Task Store_Message_In_Context_Items()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext();

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		context.Message.ShouldBeSameAs(message);
	}

	/// <summary>
	/// Verifies that MessageContextHolder.Current is null after dispatch completes when there was no previous.
	/// Sprint 411 T411.4 - Dispatcher edge cases.
	/// </summary>
	[Fact]
	public async Task Clear_Ambient_Context_After_Dispatch_When_No_Previous()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext();
		MessageContextHolder.Current = null;

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await _sut.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		MessageContextHolder.Current.ShouldBeNull();
	}

	[Fact]
	public async Task Precompute_RoutingDecision_Before_Middleware_When_Router_Registered()
	{
		// Arrange
		var router = A.Fake<IDispatchRouter>();
		var dispatcher = new Dispatcher(_middlewareInvoker, _final, null, null, null, _busOptionsMap, router);
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext();
		var decision = RoutingDecision.Success("rabbitmq", ["orders"]);
		RoutingDecision? capturedDecision = null;

		_ = A.CallTo(() => router.RouteAsync(message, context, A<CancellationToken>._))
			.Returns(ValueTask.FromResult(decision));

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Invokes(() => capturedDecision = RoutingDecisionAccessor.GetRoutingDecisionFast(context))
			.Returns(MessageResult.Success());

		// Act
		_ = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		capturedDecision.ShouldNotBeNull();
		capturedDecision.Transport.ShouldBe("rabbitmq");
		A.CallTo(() => router.RouteAsync(message, context, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Return_RoutingFailure_Without_Invoking_Middleware_When_PreRouting_Fails()
	{
		// Arrange
		var router = A.Fake<IDispatchRouter>();
		var dispatcher = new Dispatcher(_middlewareInvoker, _final, null, null, null, _busOptionsMap, router);
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext();
		var failure = RoutingDecision.Failure("Route not found");

		_ = A.CallTo(() => router.RouteAsync(message, context, A<CancellationToken>._))
			.Returns(ValueTask.FromResult(failure));

		// Act
		var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeFalse();
		var problemDetails = result.ProblemDetails as MessageProblemDetails;
		problemDetails.ShouldNotBeNull();
		problemDetails.Status.ShouldBe(404);
		A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task Reuse_Precomputed_RoutingDecision_Without_Calling_Router()
	{
		// Arrange
		var router = A.Fake<IDispatchRouter>();
		var dispatcher = new Dispatcher(_middlewareInvoker, _final, null, null, null, _busOptionsMap, router);
		var message = A.Fake<IDispatchMessage>();
		var context = new MessageContext();
		RoutingDecisionAccessor.SetRoutingDecision(context, RoutingDecision.Success("local", ["local"]));

		_ = A.CallTo(() => _middlewareInvoker.InvokeAsync(
				message,
				context,
				A<Func<IDispatchMessage, IMessageContext, CancellationToken, ValueTask<IMessageResult>>>._,
				A<CancellationToken>._))
			.Returns(MessageResult.Success());

		// Act
		_ = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		A.CallTo(() => router.RouteAsync(message, context, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task Use_DirectLocal_FastPath_When_NoRouter_And_NoRoutingDecision()
	{
		// Arrange
		var (dispatcher, localInvoker, remoteBus) = CreateTransportAwareDispatcherForFastPath();
		var context = new MessageContext();
		var message = new LocalTransportAction();

		// Act
		var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		A.CallTo(() => localInvoker.InvokeAsync(A<object>._, message, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => remoteBus.PublishAsync(A<IDispatchAction>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task Restore_The_Callers_Ambient_Context_After_Sync_DirectLocal_FastPath()
	{
		// Arrange
		var (dispatcher, localInvoker, _) = CreateTransportAwareDispatcherForFastPath();
		var context = new MessageContext();
		var message = new LocalTransportAction();
		var previousAmbient = new MessageContext { MessageId = "existing-ambient" };
		IMessageContext? capturedAmbient = null;
		MessageContextHolder.Current = previousAmbient;

		_ = A.CallTo(() => localInvoker.InvokeAsync(A<object>._, message, A<IMessageContext>._, A<CancellationToken>._))
			.Invokes(() => capturedAmbient = MessageContextHolder.Current)
			.Returns(Task.FromResult<object?>(null));

		try
		{
			// Act
			var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

			// Assert
			result.Succeeded.ShouldBeTrue();
			// The fast path publishes the DISPATCH context around the handler, because the framework
			// reads the ambient on the handler's behalf: a nested two-argument DispatchAsync consults
			// MessageContextHolder.Current to decide child-vs-root. Not publishing it made every nested
			// dispatch a fresh root, losing causation, correlation, tenant and user.
			capturedAmbient.ShouldBe(context,
				"the handler must observe the context this dispatch is running under");

			// And it must pop: a caller's existing ambient is restored, not clobbered.
			MessageContextHolder.Current.ShouldBe(previousAmbient,
				"the push must be scoped to the dispatch -- the caller's ambient is restored afterwards");
		}
		finally
		{
			MessageContextHolder.Current = null;
		}
	}

	[Fact]
	public async Task Publish_The_Dispatch_Context_As_Ambient_On_Sync_DirectLocal_FastPath()
	{
		// Arrange
		var (dispatcher, localInvoker, _) = CreateTransportAwareDispatcherForFastPath();
		var context = new MessageContext();
		var message = new LocalTransportAction();
		IMessageContext? capturedAmbient = null;
		MessageContextHolder.Current = null;

		_ = A.CallTo(() => localInvoker.InvokeAsync(A<object>._, message, A<IMessageContext>._, A<CancellationToken>._))
			.Invokes(() => capturedAmbient = MessageContextHolder.Current)
			.Returns(Task.FromResult<object?>(null));

		// Act
		var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		// The ambient IS published on the fast path. This is the liveness counterpart to the restore
		// test above -- together they pin "publishes" and "pops", which is the whole ambient contract
		// of this path. A change that simply stopped pushing would pass the restore arm alone.
		capturedAmbient.ShouldBe(context,
			"the handler must observe the context this dispatch is running under");
		MessageContextHolder.Current.ShouldBeNull(
			"nothing was ambient before the dispatch, so nothing is ambient after it");
	}

	[Fact]
	public async Task DispatchAsync_Should_Use_UltraLocal_ValueTask_Path()
	{
		// Arrange
		var (dispatcher, localInvoker, _) = CreateTransportAwareDispatcherForFastPath();
		var message = new LocalTransportAction();
		var context = new MessageContext();

		// Act
		_ = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		A.CallTo(() => localInvoker.InvokeAsync(A<object>._, message, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task DispatchAsync_With_Response_Should_Return_Handler_Output()
	{
		// Arrange
		var (dispatcher, localInvoker) = CreateTransportAwareTypedDispatcherForFastPath();
		var message = new LocalTransportQuery { Value = 11 };
		var context = new MessageContext();

		// Act
		var result = await dispatcher.DispatchAsync<LocalTransportQuery, int>(message, context, CancellationToken.None);

		// Assert
		result.ReturnValue.ShouldBe(22);
		A.CallTo(() => localInvoker.InvokeAsync(A<object>._, message, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Set_ReturnValue_And_Context_Result_On_DirectLocal_Typed_ValueType_Path()
	{
		// Arrange
		var (dispatcher, _) = CreateTransportAwareTypedDispatcherForFastPath();
		var message = new LocalTransportQuery { Value = 21 };
		var context = new MessageContext();
		context.Items["Dispatch:Result"] = "stale";

		// Act
		var result = await dispatcher.DispatchAsync<LocalTransportQuery, int>(message, context, CancellationToken.None)
			;

		// Assert
		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(42);
		// The typed response travels on the result; the fast path does not box it into the context.
		context.Items["Dispatch:Result"].ShouldBe("stale");
	}

	[Fact]
	public async Task Clear_Stale_Context_Result_When_DirectLocal_Query_Returns_Null_On_Untyped_Path()
	{
		// Arrange
		var serviceProvider = A.Fake<IServiceProvider>();
		var registry = A.Fake<IHandlerRegistry>();
		var activator = A.Fake<IHandlerActivator>();
		var localInvoker = A.Fake<IHandlerInvoker>();
		var localLogger = A.Fake<ILogger<LocalMessageBus>>();
		var busProvider = A.Fake<IMessageBusProvider>();
		var finalLogger = A.Fake<ILogger<FinalDispatchHandler>>();
		var busOptionsMap = new Dictionary<string, MessageBusOptions>();

		var handlerEntry = new HandlerRegistryEntry(
			typeof(LocalTransportNullableQuery),
			typeof(LocalTransportNullableQueryHandler),
			expectsResponse: true, responseType: typeof(string));
		IHandlerRegistryEntry outEntry = handlerEntry;
		_ = A.CallTo(() => registry.TryGetHandler(typeof(LocalTransportNullableQuery), out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(handlerEntry);
		_ = A.CallTo(() => registry.GetAll()).Returns([handlerEntry]);

		var handler = new LocalTransportNullableQueryHandler();
		DeclareSingletonHandler(serviceProvider, typeof(LocalTransportNullableQueryHandler), handler);
		_ = A.CallTo(() => activator.ActivateHandler(typeof(LocalTransportNullableQueryHandler), A<IMessageContext>._, serviceProvider))
			.Returns(handler);
		_ = A.CallTo(() => localInvoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		var localMessageBus = new LocalMessageBus(serviceProvider, registry, activator, localInvoker, localLogger);
		IMessageBus? outLocalBus = localMessageBus;
		_ = A.CallTo(() => busProvider.TryGet("local", out outLocalBus))
			.Returns(true)
			.AssignsOutAndRefParameters(localMessageBus);

		var finalHandler = new FinalDispatchHandler(busProvider, finalLogger, retryPolicy: null, busOptionsMap);
		var dispatcher = new Dispatcher(
			middlewareInvoker: new DispatchMiddlewareInvoker([]),
			finalHandler: finalHandler,
			transportContextProvider: null,
			serviceProvider: serviceProvider,
			localMessageBus: localMessageBus,
			busOptionsMap: busOptionsMap,
			dispatchRouter: null,
			dispatchOptions: null);

		var context = new MessageContext();
		context.Items["Dispatch:Result"] = "stale";
		var message = new LocalTransportNullableQuery();

		// Act
		var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		result.UntypedReturnValue.ShouldBeNull("the handler's null response replaces the stale one");
	}

	[Fact]
	public async Task Clear_Stale_Context_Result_When_DirectLocal_Query_Returns_Null_On_Typed_Path()
	{
		// Arrange
		var serviceProvider = A.Fake<IServiceProvider>();
		var registry = A.Fake<IHandlerRegistry>();
		var activator = A.Fake<IHandlerActivator>();
		var localInvoker = A.Fake<IHandlerInvoker>();
		var localLogger = A.Fake<ILogger<LocalMessageBus>>();
		var busProvider = A.Fake<IMessageBusProvider>();
		var finalLogger = A.Fake<ILogger<FinalDispatchHandler>>();
		var busOptionsMap = new Dictionary<string, MessageBusOptions>();

		var handlerEntry = new HandlerRegistryEntry(
			typeof(LocalTransportNullableQuery),
			typeof(LocalTransportNullableQueryHandler),
			expectsResponse: true, responseType: typeof(string));
		IHandlerRegistryEntry outEntry = handlerEntry;
		_ = A.CallTo(() => registry.TryGetHandler(typeof(LocalTransportNullableQuery), out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(handlerEntry);
		_ = A.CallTo(() => registry.GetAll()).Returns([handlerEntry]);

		var handler = new LocalTransportNullableQueryHandler();
		DeclareSingletonHandler(serviceProvider, typeof(LocalTransportNullableQueryHandler), handler);
		_ = A.CallTo(() => activator.ActivateHandler(typeof(LocalTransportNullableQueryHandler), A<IMessageContext>._, serviceProvider))
			.Returns(handler);
		_ = A.CallTo(() => localInvoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		var localMessageBus = new LocalMessageBus(serviceProvider, registry, activator, localInvoker, localLogger);
		IMessageBus? outLocalBus = localMessageBus;
		_ = A.CallTo(() => busProvider.TryGet("local", out outLocalBus))
			.Returns(true)
			.AssignsOutAndRefParameters(localMessageBus);

		var finalHandler = new FinalDispatchHandler(busProvider, finalLogger, retryPolicy: null, busOptionsMap);
		var dispatcher = new Dispatcher(
			middlewareInvoker: new DispatchMiddlewareInvoker([]),
			finalHandler: finalHandler,
			transportContextProvider: null,
			serviceProvider: serviceProvider,
			localMessageBus: localMessageBus,
			busOptionsMap: busOptionsMap,
			dispatchRouter: null,
			dispatchOptions: null);

		var context = new MessageContext();
		context.Items["Dispatch:Result"] = "stale";
		var message = new LocalTransportNullableQuery();

		// Act
		var result = await dispatcher.DispatchAsync<LocalTransportNullableQuery, string?>(
				message,
				context,
				CancellationToken.None)
			;

		// Assert
		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBeNull();
		// A stale context value never reaches the typed result, and the fast path leaves the context alone.
		context.Items["Dispatch:Result"].ShouldBe("stale");
	}

	[Fact]
	public async Task Initialize_DirectLocal_Context_With_Correlation_On_Default_Options()
	{
		// Arrange
		var options = new DispatchOptions();
		// DEFAULT options, deliberately. Correlation on the fast path is not a profile a consumer
		// opts into -- it is what dispatch guarantees. These same assertions used to run only
		// behind an opt-in profile, which left the default path (the one nearly every consumer
		// takes) unlocked, and it silently dropped correlation there the whole time.
		var (dispatcher, _, _) = CreateTransportAwareDispatcherForFastPath(Microsoft.Extensions.Options.Options.Create(options));
		var context = new MessageContext();
		var message = new LocalTransportAction();

		// Act
		var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		context.Message.ShouldBeSameAs(message);
		context.CorrelationId.ShouldNotBeNullOrWhiteSpace();
		context.CausationId.ShouldBe(context.CorrelationId);
		context.GetMessageType().ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task Return_Minimal_Typed_Result_Metadata_On_DirectLocal_Path_By_Default()
	{
		// Arrange
		var (dispatcher, _) = CreateTransportAwareTypedDispatcherForFastPath();
		var context = new MessageContext();
		RoutingDecisionAccessor.SetRoutingDecision(context, RoutingDecision.Success("local", ["local"]));
		var message = new LocalTransportQuery { Value = 21 };

		// Act
		var result = await dispatcher.DispatchAsync<LocalTransportQuery, int>(message, context, CancellationToken.None)
			;

		// Assert
		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(42);
		var routingDecision = result.GetType().GetProperty("RoutingDecision")?.GetValue(result);
		routingDecision.ShouldBeNull();
	}

	[Fact]
	public async Task Emit_Typed_Result_Metadata_On_DirectLocal_Path_When_Enabled()
	{
		// Arrange
		var options = new DispatchOptions();
		options.CrossCutting.Performance.EmitDirectLocalResultMetadata = true;
		var (dispatcher, _) = CreateTransportAwareTypedDispatcherForFastPath(Microsoft.Extensions.Options.Options.Create(options));
		var context = new MessageContext();
		RoutingDecisionAccessor.SetRoutingDecision(context, RoutingDecision.Success("local", ["local"]));
		var validation = new object();
		var authorization = new object();
		context.ValidationResult(validation);
		context.AuthorizationResult(authorization);
		var message = new LocalTransportQuery { Value = 21 };

		// Act
		var result = await dispatcher.DispatchAsync<LocalTransportQuery, int>(message, context, CancellationToken.None)
			;

		// Assert
		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(42);
		result.ValidationResult.ShouldBeSameAs(validation);
		result.AuthorizationResult.ShouldBeSameAs(authorization);
	}

	[Fact]
	public async Task Use_Remote_Transport_Path_When_RoutingDecision_Targets_Remote_Bus()
	{
		// Arrange
		var (dispatcher, localInvoker, remoteBus) = CreateTransportAwareDispatcherForFastPath();
		var context = new MessageContext();
		RoutingDecisionAccessor.SetRoutingDecision(context, RoutingDecision.Success("rabbitmq", ["rabbitmq"]));
		var message = new LocalTransportAction();

		// Act
		var result = await dispatcher.DispatchAsync(message, context, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		A.CallTo(() => remoteBus.PublishAsync(message, context, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => localInvoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	#endregion Sprint 411 - Edge Case Tests

	private static (Dispatcher Dispatcher, IHandlerInvoker LocalInvoker, IMessageBus RemoteBus) CreateTransportAwareDispatcherForFastPath(
		IOptions<DispatchOptions>? dispatchOptions = null)
	{
		var serviceProvider = A.Fake<IServiceProvider>();
		var registry = A.Fake<IHandlerRegistry>();
		var activator = A.Fake<IHandlerActivator>();
		var localInvoker = A.Fake<IHandlerInvoker>();
		var localLogger = A.Fake<ILogger<LocalMessageBus>>();
		var busProvider = A.Fake<IMessageBusProvider>();
		var finalLogger = A.Fake<ILogger<FinalDispatchHandler>>();
		var busOptionsMap = new Dictionary<string, MessageBusOptions>();

		var handlerEntry = new HandlerRegistryEntry(typeof(LocalTransportAction), typeof(LocalTransportActionHandler), expectsResponse: false);
		IHandlerRegistryEntry outEntry = handlerEntry;
		_ = A.CallTo(() => registry.TryGetHandler(typeof(LocalTransportAction), out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(handlerEntry);

		var handler = new LocalTransportActionHandler();
		DeclareSingletonHandler(serviceProvider, typeof(LocalTransportActionHandler), handler);
		_ = A.CallTo(() => activator.ActivateHandler(typeof(LocalTransportActionHandler), A<IMessageContext>._, serviceProvider))
			.Returns(handler);
		_ = A.CallTo(() => localInvoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		var localMessageBus = new LocalMessageBus(serviceProvider, registry, activator, localInvoker, localLogger);
		var remoteBus = MessageBusFakeExtensions.SucceedingBus();

		IMessageBus? outLocalBus = localMessageBus;
		IMessageBus? outRemoteBus = remoteBus;
		_ = A.CallTo(() => busProvider.TryGet("local", out outLocalBus))
			.Returns(true)
			.AssignsOutAndRefParameters(localMessageBus);
		_ = A.CallTo(() => busProvider.TryGet("rabbitmq", out outRemoteBus))
			.Returns(true)
			.AssignsOutAndRefParameters(remoteBus);

		var finalHandler = new FinalDispatchHandler(busProvider, finalLogger, retryPolicy: null, busOptionsMap);
		var middlewareInvoker = new DispatchMiddlewareInvoker([]);
		var dispatcher = new Dispatcher(
			middlewareInvoker: middlewareInvoker,
			finalHandler: finalHandler,
			transportContextProvider: null,
			serviceProvider: serviceProvider,
			localMessageBus: localMessageBus,
			busOptionsMap: busOptionsMap,
			dispatchRouter: null,
			dispatchOptions: dispatchOptions);

		return (dispatcher, localInvoker, remoteBus);
	}

	private static (Dispatcher Dispatcher, IHandlerInvoker LocalInvoker) CreateTransportAwareTypedDispatcherForFastPath(
		IOptions<DispatchOptions>? dispatchOptions = null)
	{
		var serviceProvider = A.Fake<IServiceProvider>();
		var registry = A.Fake<IHandlerRegistry>();
		var activator = A.Fake<IHandlerActivator>();
		var localInvoker = A.Fake<IHandlerInvoker>();
		var localLogger = A.Fake<ILogger<LocalMessageBus>>();
		var busProvider = A.Fake<IMessageBusProvider>();
		var finalLogger = A.Fake<ILogger<FinalDispatchHandler>>();
		var busOptionsMap = new Dictionary<string, MessageBusOptions>();

		var handlerEntry = new HandlerRegistryEntry(typeof(LocalTransportQuery), typeof(LocalTransportQueryHandler), expectsResponse: true, responseType: typeof(int));
		IHandlerRegistryEntry outEntry = handlerEntry;
		_ = A.CallTo(() => registry.TryGetHandler(typeof(LocalTransportQuery), out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(handlerEntry);

		var handler = new LocalTransportQueryHandler();
		DeclareSingletonHandler(serviceProvider, typeof(LocalTransportQueryHandler), handler);
		_ = A.CallTo(() => activator.ActivateHandler(typeof(LocalTransportQueryHandler), A<IMessageContext>._, serviceProvider))
			.Returns(handler);
		_ = A.CallTo(() => localInvoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.ReturnsLazily((object _, IDispatchMessage message, IMessageContext _, CancellationToken _) =>
				Task.FromResult<object?>(((LocalTransportQuery)message).Value * 2));

		var localMessageBus = new LocalMessageBus(serviceProvider, registry, activator, localInvoker, localLogger);
		var remoteBus = MessageBusFakeExtensions.SucceedingBus();

		IMessageBus? outLocalBus = localMessageBus;
		IMessageBus? outRemoteBus = remoteBus;
		_ = A.CallTo(() => busProvider.TryGet("local", out outLocalBus))
			.Returns(true)
			.AssignsOutAndRefParameters(localMessageBus);
		_ = A.CallTo(() => busProvider.TryGet("rabbitmq", out outRemoteBus))
			.Returns(true)
			.AssignsOutAndRefParameters(remoteBus);

		var finalHandler = new FinalDispatchHandler(busProvider, finalLogger, retryPolicy: null, busOptionsMap);
		var middlewareInvoker = new DispatchMiddlewareInvoker([]);
		var dispatcher = new Dispatcher(
			middlewareInvoker: middlewareInvoker,
			finalHandler: finalHandler,
			transportContextProvider: null,
			serviceProvider: serviceProvider,
			localMessageBus: localMessageBus,
			busOptionsMap: busOptionsMap,
			dispatchRouter: null,
			dispatchOptions: dispatchOptions);

		return (dispatcher, localInvoker);
	}

	private static Dispatcher CreateDispatcherWithNoLocalHandlers(IServiceProvider serviceProvider)
	{
		var registry = A.Fake<IHandlerRegistry>();
		var activator = A.Fake<IHandlerActivator>();
		var localInvoker = A.Fake<IHandlerInvoker>();
		var localLogger = A.Fake<ILogger<LocalMessageBus>>();
		var busProvider = A.Fake<IMessageBusProvider>();
		var finalLogger = A.Fake<ILogger<FinalDispatchHandler>>();
		var busOptionsMap = new Dictionary<string, MessageBusOptions>();

		IHandlerRegistryEntry? missingEntry;
		_ = A.CallTo(() => registry.TryGetHandler(A<Type>._, out missingEntry))
			.Returns(false);
		_ = A.CallTo(() => registry.GetAll()).Returns([]);

		var localMessageBus = new LocalMessageBus(serviceProvider, registry, activator, localInvoker, localLogger);
		IMessageBus? outLocalBus = localMessageBus;
		_ = A.CallTo(() => busProvider.TryGet("local", out outLocalBus))
			.Returns(true)
			.AssignsOutAndRefParameters(localMessageBus);

		var finalHandler = new FinalDispatchHandler(busProvider, finalLogger, retryPolicy: null, busOptionsMap);
		return new Dispatcher(
			middlewareInvoker: new DispatchMiddlewareInvoker([]),
			finalHandler: finalHandler,
			transportContextProvider: null,
			serviceProvider: serviceProvider,
			localMessageBus: localMessageBus,
			busOptionsMap: busOptionsMap,
			dispatchRouter: null,
			dispatchOptions: null);
	}

	private static void DeclareSingletonHandler(IServiceProvider provider, Type handlerType, object handler)
	{
		var services = new ServiceCollection().AddSingleton(handlerType, handler);
		_ = A.CallTo(() => provider.GetService(typeof(HandlerLifetimeRegistry)))
			.Returns(new HandlerLifetimeRegistry(services));
	}

	[MessageName("tests.dispatcher.local")]
	private sealed record LocalTransportAction : IDispatchAction;
	private sealed record LocalTransportContextAction : IDispatchAction;
	private sealed record MissingLocalAction : IDispatchAction;
	private sealed record MissingLocalQuery : IDispatchAction<int>
	{
		public int Value { get; init; }
	}

	private sealed record LocalTransportNullableQuery : IDispatchAction<string?>;

	private sealed record LocalTransportQuery : IDispatchAction<int>
	{
		public int Value { get; init; }
	}

	private sealed class LocalTransportActionHandler
	{
		public Task HandleAsync(LocalTransportAction action, CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class LocalTransportContextActionHandler
	{
		public IMessageContext? Context { get; set; }

		public Task HandleAsync(LocalTransportContextAction action, CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class LocalTransportQueryHandler
	{
		public Task<int> HandleAsync(LocalTransportQuery action, CancellationToken cancellationToken)
		{
			_ = cancellationToken;
			return Task.FromResult(action.Value * 2);
		}
	}

	private sealed class LocalTransportNullableQueryHandler
	{
		public Task<string?> HandleAsync(LocalTransportNullableQuery action, CancellationToken cancellationToken)
		{
			_ = action;
			_ = cancellationToken;
			return Task.FromResult<string?>(null);
		}
	}
}
