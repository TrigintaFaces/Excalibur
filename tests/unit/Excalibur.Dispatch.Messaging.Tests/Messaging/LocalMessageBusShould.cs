// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Threading.Tasks.Sources;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// Unit tests for LocalMessageBus class covering send, publish, document operations.
/// </summary>
/// <remarks>
/// Sprint 411 - Core Pipeline Coverage (T411.2).
/// Target: Increase LocalMessageBus coverage from 39.1% to 70%.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Priority", "0")]
public sealed class LocalMessageBusShould
{
	private readonly IServiceProvider _serviceProvider;
	private readonly IHandlerRegistry _registry;
	private readonly IHandlerActivator _activator;
	private readonly IHandlerInvoker _invoker;
	private readonly ILogger<LocalMessageBus> _logger;
	private readonly LocalMessageBus _bus;

	public LocalMessageBusShould()
	{
		_serviceProvider = A.Fake<IServiceProvider>();
		var services = new ServiceCollection();
		_ = services.AddTransient<TestActionHandler>();
		_ = services.AddTransient<TestDocumentHandler>();
		_ = services.AddTransient<TestEventHandler1>();
		_ = services.AddTransient<TestEventHandler2>();
		_ = services.AddTransient<TestEventHandler3>();
		_ = A.CallTo(() => _serviceProvider.GetService(typeof(HandlerLifetimeRegistry)))
			.Returns(new HandlerLifetimeRegistry(services));
		_registry = A.Fake<IHandlerRegistry>();
		_activator = A.Fake<IHandlerActivator>();
		_invoker = A.Fake<IHandlerInvoker>();
		_logger = A.Fake<ILogger<LocalMessageBus>>();
		_bus = new LocalMessageBus(_serviceProvider, _registry, _activator, _invoker, _logger);
	}

	#region SendAsync Tests

	[Fact]
	public async Task SendAsync_Should_Throw_For_Null_Action()
	{
		// Arrange
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_bus.SendAsync(null!, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task SendAsync_Should_Throw_For_Null_Context()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_bus.SendAsync(action, null!, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task SendAsync_Should_Throw_When_No_Handler_Registered()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		_ = A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());

		IHandlerRegistryEntry? entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out entry))
			.Returns(false);

		// Act & Assert
		_ = await Should.ThrowAsync<InvalidOperationException>(() =>
			_bus.SendAsync(action, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task SendAsync_Should_Invoke_Handler_When_Registered()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);

		var handlerType = typeof(TestActionHandler);
		var entry = new HandlerRegistryEntry(typeof(IDispatchAction), handlerType, false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);

		var handler = new TestActionHandler();
		_ = A.CallTo(() => _activator.ActivateHandler(handlerType, context, _serviceProvider))
			.Returns(handler);

		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await _bus.SendAsync(action, context, CancellationToken.None);

		// Assert
		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task SendAsync_Should_Return_The_Response_When_Handler_Expects_One()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);

		var handlerType = typeof(TestActionHandler);
		var entry = new HandlerRegistryEntry(typeof(IDispatchAction), handlerType, expectsResponse: true);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);

		var handler = new TestActionHandler();
		_ = A.CallTo(() => _activator.ActivateHandler(handlerType, context, _serviceProvider))
			.Returns(handler);

		var result = new { Success = true };
		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(result));

		// Act
		var response = await _bus.SendAsync(action, context, CancellationToken.None);
		var published = await _bus.PublishAsync(action, context, CancellationToken.None);

		// Assert: the response travels on the return value; nothing is written to the context.
		response.ShouldBe(result);
		published.Succeeded.ShouldBeTrue();
		published.UntypedReturnValue.ShouldBe(result);
		items.ShouldBeEmpty();
	}

	[Fact]
	public async Task SendAsync_Should_Skip_Handler_When_Cache_Hit()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		// The cache hit is a typed feature on the context.
		var features = new Dictionary<Type, object>();
		_ = A.CallTo(() => context.Features).Returns(features);
		context.SetCacheHit("cached-result");

		// Act
		var response = await _bus.SendAsync(action, context, CancellationToken.None);

		// Assert - the staged response is returned and the handler is not invoked
		response.ShouldBe("cached-result");
		// Note: Cannot use A<HandlerRegistryEntry>._ in out parameter position,
		// so we verify via the invoker not being called instead
		A.CallTo(() => _invoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task SendAsync_Should_Respect_CancellationToken()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);

		var handlerType = typeof(TestActionHandler);
		var entry = new HandlerRegistryEntry(typeof(IDispatchAction), handlerType, false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);

		var handler = new TestActionHandler();
		_ = A.CallTo(() => _activator.ActivateHandler(handlerType, context, _serviceProvider))
			.Returns(handler);

		using var cts = new CancellationTokenSource();
		var token = cts.Token;

		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, token))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await _bus.SendAsync(action, context, token);

		// Assert - Verify the correct token was passed
		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, token))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region PublishAsync (Event) Tests

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	[InlineData(5)]
	[Trait("Pattern", "Handler")]
	public async Task PublishAsync_Should_Start_All_SourceBacked_Handlers_And_Consume_Each_Once_When_Concurrency_Is_Opted_In(int count)
	{
		var evt = new TestEvent();
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var entries = Enumerable.Range(0, count)
			.Select(_ => (IHandlerRegistryEntry)new HandlerRegistryEntry(typeof(TestEvent), typeof(TestEventHandler1), false))
			.ToArray();
		A.CallTo(() => _registry.GetAll()).Returns(entries);
		A.CallTo(() => _activator.ActivateHandler(typeof(TestEventHandler1), context, _serviceProvider))
			.Returns(new TestEventHandler1());
		var sources = Enumerable.Range(0, count).Select(_ => new SingleConsumptionSource()).ToArray();
		var started = 0;
		var invoker = new SourceBackedInvoker(_ => sources[started++].Invocation);
		OptInToConcurrentEventHandlers();
		var bus = new LocalMessageBus(_serviceProvider, _registry, _activator, invoker, _logger);

		var publishing = bus.PublishAsync(evt, context, CancellationToken.None).AsTask();
		try
		{
			started.ShouldBe(count);
			if (count > 0)
			{
				publishing.IsCompleted.ShouldBeFalse();
			}
		}
		finally
		{
			foreach (var source in sources)
			{
				source.Complete();
			}
		}

		await publishing.WaitAsync(TimeSpan.FromSeconds(5));
		foreach (var source in sources)
		{
			source.ConsumptionCount.ShouldBe(1);
		}
	}

	[Theory]
	[InlineData(2, false)]
	[InlineData(2, true)]
	[InlineData(4, false)]
	[InlineData(4, true)]
	[InlineData(5, false)]
	[InlineData(5, true)]
	[Trait("Pattern", "Handler")]
	public async Task PublishAsync_Should_Observe_All_Faults_And_Cancellation_When_Concurrency_Is_Opted_In(int count, bool synchronousFault)
	{
		var evt = new TestEvent();
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		A.CallTo(() => _registry.GetAll()).Returns(Enumerable.Range(0, count)
			.Select(_ => (IHandlerRegistryEntry)new HandlerRegistryEntry(typeof(TestEvent), typeof(TestEventHandler1), false))
			.ToArray());
		A.CallTo(() => _activator.ActivateHandler(typeof(TestEventHandler1), context, _serviceProvider))
			.Returns(new TestEventHandler1());
		var sources = Enumerable.Range(0, count).Select(_ => new SingleConsumptionSource()).ToArray();
		using var cancellation = new CancellationTokenSource();
		var fault = new InvalidOperationException("First handler failed");
		var started = 0;
		var invoker = new SourceBackedInvoker(token =>
		{
			token.ShouldBe(cancellation.Token);
			var index = started++;
			if (index == 0 && synchronousFault)
			{
				throw fault;
			}

			return sources[index].Invocation;
		});
		OptInToConcurrentEventHandlers();
		var bus = new LocalMessageBus(_serviceProvider, _registry, _activator, invoker, _logger);
		var publishing = bus.PublishAsync(evt, context, cancellation.Token).AsTask();
		started.ShouldBe(count);
		publishing.IsCompleted.ShouldBeFalse();
		await cancellation.CancelAsync();
		for (var index = 0; index < count; index++)
		{
			if (index == 0 && !synchronousFault)
			{
				sources[index].Fail(fault);
			}
			else if (index == count - 1)
			{
				sources[index].Fail(new OperationCanceledException(cancellation.Token));
			}
			else
			{
				sources[index].Complete();
			}
		}

		var aggregate = await Should.ThrowAsync<AggregateException>(() => publishing.WaitAsync(TimeSpan.FromSeconds(5)));
		aggregate.InnerExceptions.Count.ShouldBe(2);
		aggregate.InnerExceptions[0].ShouldBeSameAs(fault);
		aggregate.InnerExceptions[1].ShouldBeOfType<OperationCanceledException>().CancellationToken.ShouldBe(cancellation.Token);
		for (var index = 0; index < count; index++)
		{
			sources[index].ConsumptionCount.ShouldBe(index == 0 && synchronousFault ? 0 : 1);
		}
	}

	// These arms pin the concurrent fan-out, which is an explicit opt-in; the sequential default is pinned
	// through a real container by EventFanOutScopedServiceShould.
	private void OptInToConcurrentEventHandlers() =>
		A.CallTo(() => _serviceProvider.GetService(typeof(IOptions<DispatchOptions>)))
			.Returns(Microsoft.Extensions.Options.Options.Create(new DispatchOptions { Features = { RunEventHandlersConcurrently = true } }));

	[Fact]
	public async Task PublishAsync_Event_Should_Throw_For_Null_Event()
	{
		// Arrange
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_bus.PublishAsync((IDispatchEvent)null!, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task PublishAsync_Event_Should_Throw_For_Null_Context()
	{
		// Arrange
		var evt = A.Fake<IDispatchEvent>();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_bus.PublishAsync(evt, null!, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task PublishAsync_Event_Should_Return_When_No_Handlers_Registered()
	{
		// Arrange
		var evt = A.Fake<IDispatchEvent>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		_ = A.CallTo(() => _registry.GetAll())
			.Returns(Array.Empty<IHandlerRegistryEntry>());

		// Act - Should not throw
		await _bus.PublishAsync(evt, context, CancellationToken.None);

		// Assert - No handler activation should occur
		A.CallTo(() => _activator.ActivateHandler(A<Type>._, A<IMessageContext>._, A<IServiceProvider>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task PublishAsync_Event_Should_Use_Captured_Plan_For_Activation_Context_After_Manual_Replacement()
	{
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<ActivationContextEvent, ActivationContextEventHandler>();
		var services = new ServiceCollection();
		_ = services.AddTransient<ActivationContextEventHandler>();
		var provider = A.Fake<IServiceProvider>();
		_ = A.CallTo(() => provider.GetService(typeof(HandlerLifetimeRegistry)))
			.Returns(new HandlerLifetimeRegistry(services));
		var registry = new HandlerRegistry();
		registry.Register(typeof(ActivationContextEvent), typeof(ActivationContextEventHandler), expectsResponse: false);
		var activator = A.Fake<IHandlerActivator>();
		var handler = new ActivationContextEventHandler();
		var contexts = new List<IMessageContext>();
		var context = new MessageContext { RequestServices = provider };
		var manualCalls = 0;
		_ = A.CallTo(() => activator.ActivateHandler(typeof(ActivationContextEventHandler), A<IMessageContext>._, provider))
			.Invokes((Type _, IMessageContext observed, IServiceProvider _) =>
			{
				contexts.Add(observed);
				if (contexts.Count == 1)
				{
					// This dispatch already captured the typed plan; only the next dispatch uses this adapter.
					HandlerInvokerRegistry.RegisterInvoker<ActivationContextEventHandler, ActivationContextEvent>((_, _, current, _) =>
					{
						current.ShouldBeSameAs(context);
						manualCalls++;
						return ValueTask.CompletedTask;
					});
				}
			})
			.Returns(handler);
		var bus = new LocalMessageBus(provider, registry, activator, new HandlerInvoker(), A.Fake<ILogger<LocalMessageBus>>());

		(await bus.PublishAsync(new ActivationContextEvent(), context, CancellationToken.None)).Succeeded.ShouldBeTrue();
		contexts.Count.ShouldBe(1);
		contexts[0].ShouldNotBeSameAs(context);
		handler.Calls.ShouldBe(1);

		manualCalls.ShouldBe(0);
		(await bus.PublishAsync(new ActivationContextEvent(), context, CancellationToken.None)).Succeeded.ShouldBeTrue();
		contexts.Count.ShouldBe(2);
		contexts[1].ShouldBeSameAs(context);
		manualCalls.ShouldBe(1);
		handler.Calls.ShouldBe(1);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task PublishAsync_Event_Should_Capture_All_Registrations_Before_First_Handler_Activation(bool concurrently) =>
		concurrently ? VerifyFanoutSnapshot<ConcurrentFanout>(true) : VerifyFanoutSnapshot<SequentialFanout>(false);

	private static async Task VerifyFanoutSnapshot<TMode>(bool concurrently)
	{
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<FanoutSnapshotEvent<TMode>, FirstFanoutHandler<TMode>>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<FanoutSnapshotEvent<TMode>, SecondFanoutHandler<TMode>>();
		var services = new ServiceCollection();
		_ = services.AddTransient<FirstFanoutHandler<TMode>>();
		_ = services.AddTransient<SecondFanoutHandler<TMode>>();
		var provider = A.Fake<IServiceProvider>();
		_ = A.CallTo(() => provider.GetService(typeof(HandlerLifetimeRegistry))).Returns(new HandlerLifetimeRegistry(services));
		var options = new DispatchOptions();
		options.Features.RunEventHandlersConcurrently = concurrently;
		_ = A.CallTo(() => provider.GetService(typeof(IOptions<DispatchOptions>)))
			.Returns(Microsoft.Extensions.Options.Options.Create(options));
		var registry = new HandlerRegistry();
		registry.Register(typeof(FanoutSnapshotEvent<TMode>), typeof(FirstFanoutHandler<TMode>), expectsResponse: false);
		registry.Register(typeof(FanoutSnapshotEvent<TMode>), typeof(SecondFanoutHandler<TMode>), expectsResponse: false);
		var activator = A.Fake<IHandlerActivator>();
		var first = new FirstFanoutHandler<TMode>();
		var second = new SecondFanoutHandler<TMode>();
		var context = new MessageContext { RequestServices = provider };
		var secondActivationContexts = new List<IMessageContext>();
		var replaced = false;
		var manualCalls = 0;
		_ = A.CallTo(() => activator.ActivateHandler(typeof(FirstFanoutHandler<TMode>), A<IMessageContext>._, provider))
			.Invokes(() =>
			{
				if (!replaced)
				{
					replaced = true;
					HandlerInvokerRegistry.RegisterInvoker<SecondFanoutHandler<TMode>, FanoutSnapshotEvent<TMode>>((_, _, observed, _) =>
					{
						observed.ShouldBeSameAs(context);
						manualCalls++;
						return ValueTask.CompletedTask;
					});
				}
			})
			.Returns(first);
		_ = A.CallTo(() => activator.ActivateHandler(typeof(SecondFanoutHandler<TMode>), A<IMessageContext>._, provider))
			.Invokes((Type _, IMessageContext observed, IServiceProvider _) => secondActivationContexts.Add(observed))
			.Returns(second);
		var bus = new LocalMessageBus(provider, registry, activator, new HandlerInvoker(), A.Fake<ILogger<LocalMessageBus>>());

		var current = await bus.PublishAsync(new FanoutSnapshotEvent<TMode>(), context, CancellationToken.None);
		current.Succeeded.ShouldBeTrue();
		current.UntypedReturnValue.ShouldBeNull();
		replaced.ShouldBeTrue();
		first.Calls.ShouldBe(1);
		second.Calls.ShouldBe(1);
		second.Observed.ShouldBeSameAs(context);
		secondActivationContexts.Count.ShouldBe(1);
		secondActivationContexts[0].ShouldNotBeSameAs(context);
		manualCalls.ShouldBe(0);

		var next = await bus.PublishAsync(new FanoutSnapshotEvent<TMode>(), context, CancellationToken.None);
		next.Succeeded.ShouldBeTrue();
		next.UntypedReturnValue.ShouldBeNull();
		first.Calls.ShouldBe(2);
		second.Calls.ShouldBe(1);
		secondActivationContexts.Count.ShouldBe(2);
		secondActivationContexts[1].ShouldBeSameAs(context);
		manualCalls.ShouldBe(1);
	}

	[Fact]
	public async Task PublishAsync_Event_Should_Invoke_All_Matching_Handlers()
	{
		// Arrange
		var evt = new TestEvent();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		var handler1Type = typeof(TestEventHandler1);
		var handler2Type = typeof(TestEventHandler2);
		var entries = new IHandlerRegistryEntry[]
		{
			new HandlerRegistryEntry(typeof(TestEvent), handler1Type, false),
			new HandlerRegistryEntry(typeof(TestEvent), handler2Type, false)
		};

		_ = A.CallTo(() => _registry.GetAll())
			.Returns(entries);

		var handler1 = new TestEventHandler1();
		var handler2 = new TestEventHandler2();

		_ = A.CallTo(() => _activator.ActivateHandler(handler1Type, context, _serviceProvider))
			.Returns(handler1);
		_ = A.CallTo(() => _activator.ActivateHandler(handler2Type, context, _serviceProvider))
			.Returns(handler2);

		_ = A.CallTo(() => _invoker.InvokeAsync(A<object>._, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await _bus.PublishAsync(evt, context, CancellationToken.None);

		// Assert - Both handlers should be invoked
		_ = A.CallTo(() => _invoker.InvokeAsync(handler1, evt, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		_ = A.CallTo(() => _invoker.InvokeAsync(handler2, evt, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task PublishAsync_Event_Should_Run_All_Handlers_And_Surface_The_Sole_Fault_Unwrapped()
	{
		// Arrange - three handlers; the FIRST faults. Fault-independence (Liskov note 07): the other two
		// MUST still run. With exactly one fault the handler's own exception surfaces UNWRAPPED, so the
		// exception type a consumer observes does not change with the number of registered handlers.
		var evt = new TestEvent();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		var handler1Type = typeof(TestEventHandler1);
		var handler2Type = typeof(TestEventHandler2);
		var handler3Type = typeof(TestEventHandler3);
		var entries = new IHandlerRegistryEntry[]
		{
			new HandlerRegistryEntry(typeof(TestEvent), handler1Type, false),
			new HandlerRegistryEntry(typeof(TestEvent), handler2Type, false),
			new HandlerRegistryEntry(typeof(TestEvent), handler3Type, false)
		};
		_ = A.CallTo(() => _registry.GetAll()).Returns(entries);

		var handler1 = new TestEventHandler1();
		var handler2 = new TestEventHandler2();
		var handler3 = new TestEventHandler3();
		_ = A.CallTo(() => _activator.ActivateHandler(handler1Type, context, _serviceProvider)).Returns(handler1);
		_ = A.CallTo(() => _activator.ActivateHandler(handler2Type, context, _serviceProvider)).Returns(handler2);
		_ = A.CallTo(() => _activator.ActivateHandler(handler3Type, context, _serviceProvider)).Returns(handler3);

		var boom = new InvalidOperationException("handler1 failed");
		_ = A.CallTo(() => _invoker.InvokeAsync(handler1, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromException<object?>(boom));
		_ = A.CallTo(() => _invoker.InvokeAsync(handler2, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));
		_ = A.CallTo(() => _invoker.InvokeAsync(handler3, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
			_bus.PublishAsync(evt, context, CancellationToken.None).AsTask());

		// Assert - the fault surfaced as ITSELF, AND the other two handlers still ran.
		ex.ShouldBeSameAs(boom);
		_ = A.CallTo(() => _invoker.InvokeAsync(handler2, evt, A<IMessageContext>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		_ = A.CallTo(() => _invoker.InvokeAsync(handler3, evt, A<IMessageContext>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task PublishAsync_Event_Should_Aggregate_When_More_Than_One_Handler_Throws()
	{
		// Arrange - three handlers; TWO fault. A genuine multi-fault fan-out has no single exception to
		// surface, so it still aggregates and every fault must be present.
		var evt = new TestEvent();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		var handler1Type = typeof(TestEventHandler1);
		var handler2Type = typeof(TestEventHandler2);
		var handler3Type = typeof(TestEventHandler3);
		var entries = new IHandlerRegistryEntry[]
		{
			new HandlerRegistryEntry(typeof(TestEvent), handler1Type, false),
			new HandlerRegistryEntry(typeof(TestEvent), handler2Type, false),
			new HandlerRegistryEntry(typeof(TestEvent), handler3Type, false)
		};
		_ = A.CallTo(() => _registry.GetAll()).Returns(entries);

		var handler1 = new TestEventHandler1();
		var handler2 = new TestEventHandler2();
		var handler3 = new TestEventHandler3();
		_ = A.CallTo(() => _activator.ActivateHandler(handler1Type, context, _serviceProvider)).Returns(handler1);
		_ = A.CallTo(() => _activator.ActivateHandler(handler2Type, context, _serviceProvider)).Returns(handler2);
		_ = A.CallTo(() => _activator.ActivateHandler(handler3Type, context, _serviceProvider)).Returns(handler3);

		var boom1 = new InvalidOperationException("handler1 failed");
		var boom3 = new TimeoutException("handler3 failed");
		_ = A.CallTo(() => _invoker.InvokeAsync(handler1, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromException<object?>(boom1));
		_ = A.CallTo(() => _invoker.InvokeAsync(handler2, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));
		_ = A.CallTo(() => _invoker.InvokeAsync(handler3, evt, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromException<object?>(boom3));

		// Act
		var ex = await Should.ThrowAsync<AggregateException>(() =>
			_bus.PublishAsync(evt, context, CancellationToken.None).AsTask());

		// Assert - EVERY fault surfaced, and the non-faulting sibling still ran.
		ex.InnerExceptions.ShouldContain(boom1);
		ex.InnerExceptions.ShouldContain(boom3);
		_ = A.CallTo(() => _invoker.InvokeAsync(handler2, evt, A<IMessageContext>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	#endregion

	#region SendDocumentAsync Tests

	[Fact]
	public async Task SendDocumentAsync_Should_Throw_For_Null_Document()
	{
		// Arrange
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_bus.SendDocumentAsync(null!, context, CancellationToken.None));
	}

	[Fact]
	public async Task SendDocumentAsync_Should_Throw_For_Null_Context()
	{
		// Arrange
		var doc = A.Fake<IDispatchDocument>();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() =>
			_bus.SendDocumentAsync(doc, null!, CancellationToken.None));
	}

	[Fact]
	public async Task SendDocumentAsync_Should_Throw_When_No_Handler_Registered()
	{
		// Arrange
		var doc = A.Fake<IDispatchDocument>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		IHandlerRegistryEntry? entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out entry))
			.Returns(false);

		// Act & Assert
		_ = await Should.ThrowAsync<InvalidOperationException>(() =>
			_bus.SendDocumentAsync(doc, context, CancellationToken.None));
	}

	[Fact]
	public async Task SendDocumentAsync_Should_Invoke_Handler_When_Registered()
	{
		// Arrange
		var doc = A.Fake<IDispatchDocument>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		var handlerType = typeof(TestDocumentHandler);
		var entry = new HandlerRegistryEntry(typeof(IDispatchDocument), handlerType, false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);

		var handler = new TestDocumentHandler();
		_ = A.CallTo(() => _activator.ActivateHandler(handlerType, context, _serviceProvider))
			.Returns(handler);

		_ = A.CallTo(() => _invoker.InvokeAsync(handler, doc, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await _bus.SendDocumentAsync(doc, context, CancellationToken.None);

		// Assert
		_ = A.CallTo(() => _invoker.InvokeAsync(handler, doc, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region PublishAsync Delegation Tests

	[Fact]
	public async Task PublishAsync_Action_Should_Delegate_To_SendAsync()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);

		var handlerType = typeof(TestActionHandler);
		var entry = new HandlerRegistryEntry(typeof(IDispatchAction), handlerType, false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);

		var handler = new TestActionHandler();
		_ = A.CallTo(() => _activator.ActivateHandler(handlerType, context, _serviceProvider))
			.Returns(handler);

		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await _bus.PublishAsync(action, context, CancellationToken.None);

		// Assert - Verify it delegates to SendAsync path
		_ = A.CallTo(() => _invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task PublishAsync_Document_Should_Delegate_To_SendDocumentAsync()
	{
		// Arrange
		var doc = A.Fake<IDispatchDocument>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);

		var handlerType = typeof(TestDocumentHandler);
		var entry = new HandlerRegistryEntry(typeof(IDispatchDocument), handlerType, false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => _registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);

		var handler = new TestDocumentHandler();
		_ = A.CallTo(() => _activator.ActivateHandler(handlerType, context, _serviceProvider))
			.Returns(handler);

		_ = A.CallTo(() => _invoker.InvokeAsync(handler, doc, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await _bus.PublishAsync(doc, context, CancellationToken.None);

		// Assert - Verify it delegates to SendDocumentAsync path
		_ = A.CallTo(() => _invoker.InvokeAsync(handler, doc, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region Singleton Fast Path Tests

	[Fact]
	public async Task TryInvokeUltraLocal_Should_Use_Typed_Direct_Handler_Path_Without_Runtime_Invoker()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<TypedUltraLocalAction, TypedUltraLocalHandler>();
		// Arrange
		var action = new TypedUltraLocalAction();
		var services = new ServiceCollection();
		_ = services.AddSingleton<TypedUltraLocalHandler>();
		_ = services.AddSingleton(new HandlerLifetimeRegistry(services));
		var provider = services.BuildServiceProvider();
		var registry = A.Fake<IHandlerRegistry>();
		var invoker = A.Fake<IHandlerInvoker>();
		var logger = A.Fake<ILogger<LocalMessageBus>>();
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), invoker, logger);

		var entry = new HandlerRegistryEntry(typeof(TypedUltraLocalAction), typeof(TypedUltraLocalHandler), expectsResponse: false);
		_ = A.CallTo(() => registry.GetAll()).Returns([entry]);

		// Recreate bus after registry setup so direct plan cache precomputes entry.
		bus = new LocalMessageBus(provider, registry, new HandlerActivator(), invoker, logger);

		// Act
		var invoked = bus.TryInvokeUltraLocal(action, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None, out var invocation);
		_ = await invocation;

		// Assert
		invoked.ShouldBeTrue();
		var handler = provider.GetRequiredService<TypedUltraLocalHandler>();
		handler.CallCount.ShouldBe(1);
		A.CallTo(() => invoker.InvokeAsync(A<object>._, A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task TryGetDirectLocalSlot_Should_Return_A_Command_Slot_For_NoContext_Handler()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<FastInvokerNoResponseAction, FastInvokerNoResponseHandler>();
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<FastInvokerNoResponseHandler>();
		_ = services.AddSingleton(new HandlerLifetimeRegistry(services));
		var provider = services.BuildServiceProvider();
		var registry = new HandlerRegistry();
		registry.Register(typeof(FastInvokerNoResponseAction), typeof(FastInvokerNoResponseHandler), expectsResponse: false);
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), new HandlerInvoker(), A.Fake<ILogger<LocalMessageBus>>());

		// Act
		var resolved = bus.TryGetDirectLocalSlot(
			typeof(FastInvokerNoResponseAction),
			out var expectsResponse,
			out var requiresContext,
			out var slot);

		// Assert
		resolved.ShouldBeTrue();
		expectsResponse.ShouldBeFalse();
		requiresContext.ShouldBeFalse();
		var command = slot.ShouldBeOfType<CommandSlot>();

		await command.Invoke(bus, command.Capture(bus), new FastInvokerNoResponseAction(), null, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		provider.GetRequiredService<FastInvokerNoResponseHandler>().CallCount.ShouldBe(1);
	}

	[Fact]
	public async Task TryGetDirectLocalSlot_Should_Return_A_Response_Slot_For_NoContext_Handler()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<FastInvokerResponseAction, FastInvokerResponseHandler, int>();
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<FastInvokerResponseHandler>();
		_ = services.AddSingleton(new HandlerLifetimeRegistry(services));
		var provider = services.BuildServiceProvider();
		var registry = new HandlerRegistry();
		registry.Register(typeof(FastInvokerResponseAction), typeof(FastInvokerResponseHandler), expectsResponse: true);
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), new HandlerInvoker(), A.Fake<ILogger<LocalMessageBus>>());
		var action = new FastInvokerResponseAction { Value = 21 };

		// Act
		var resolved = bus.TryGetDirectLocalSlot(
			typeof(FastInvokerResponseAction),
			out var expectsResponse,
			out var requiresContext,
			out var slot);

		// Assert
		resolved.ShouldBeTrue();
		expectsResponse.ShouldBeTrue();
		requiresContext.ShouldBeFalse();
		slot.ShouldNotBeNull();
		slot.ShouldNotBeOfType<CommandSlot>();

		var result = await slot.InvokeObject(bus, slot.Capture(bus), action, null, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
		result.ShouldBe(42);
		provider.GetRequiredService<FastInvokerResponseHandler>().CallCount.ShouldBe(1);
	}

	[Fact]
	public void TryGetDirectLocalSlot_Should_Return_No_Slot_When_Handler_Requires_Context()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<FastInvokerContextAction, FastInvokerContextHandler>();
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<FastInvokerContextHandler>();
		_ = services.AddSingleton(new HandlerLifetimeRegistry(services));
		var provider = services.BuildServiceProvider();
		var registry = new HandlerRegistry();
		registry.Register(typeof(FastInvokerContextAction), typeof(FastInvokerContextHandler), expectsResponse: false);
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), new HandlerInvoker(), A.Fake<ILogger<LocalMessageBus>>());

		// Act
		var resolved = bus.TryGetDirectLocalSlot(
			typeof(FastInvokerContextAction),
			out var expectsResponse,
			out var requiresContext,
			out var slot);

		// Assert: a handler that needs a context never takes the no-context slot path.
		resolved.ShouldBeTrue();
		expectsResponse.ShouldBeFalse();
		requiresContext.ShouldBeTrue();
		slot.ShouldBeNull();
	}

	[Fact]
	public void TryGetDirectLocalSlot_Should_Return_False_For_Unregistered_Action()
	{
		// Arrange
		var services = new ServiceCollection().BuildServiceProvider();
		var bus = new LocalMessageBus(services, new HandlerRegistry(), new HandlerActivator(), new HandlerInvoker(), A.Fake<ILogger<LocalMessageBus>>());

		// Act
		var resolved = bus.TryGetDirectLocalSlot(
			typeof(UnregisteredUltraLocalAction),
			out var expectsResponse,
			out var requiresContext,
			out var slot);

		// Assert
		resolved.ShouldBeFalse();
		expectsResponse.ShouldBeFalse();
		requiresContext.ShouldBeFalse();
		slot.ShouldBeNull();
	}

	[Fact]
	public async Task SendAsync_Should_Use_Singleton_NoContext_Instance_Cache_When_Eligible()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);
		// No cache-hit feature is set, so this is not a cache hit.

		var handler = new SingletonNoContextHandler();
		var provider = new CountingServiceProvider(typeof(SingletonNoContextHandler), handler);
		_ = A.CallTo(() => context.RequestServices).Returns(provider);
		var registry = A.Fake<IHandlerRegistry>();
		var invoker = A.Fake<IHandlerInvoker>();
		var logger = A.Fake<ILogger<LocalMessageBus>>();
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), invoker, logger);

		var entry = new HandlerRegistryEntry(action.GetType(), typeof(SingletonNoContextHandler), false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);
		_ = A.CallTo(() => invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await bus.SendAsync(action, context, CancellationToken.None);
		await bus.SendAsync(action, context, CancellationToken.None);
		await bus.SendAsync(action, context, CancellationToken.None);

		// Assert
		provider.ResolutionCount.ShouldBe(2);
	}

	[Fact]
	public async Task SendAsync_Should_Not_Use_Singleton_NoContext_Cache_When_Handler_Requires_Context()
	{
		// Arrange
		var action = A.Fake<IDispatchAction>();
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);
		// No cache-hit feature is set, so this is not a cache hit.

		var handler = new SingletonWithContextHandler();
		var provider = new CountingServiceProvider(typeof(SingletonWithContextHandler), handler);
		_ = A.CallTo(() => context.RequestServices).Returns(provider);
		var registry = A.Fake<IHandlerRegistry>();
		var invoker = A.Fake<IHandlerInvoker>();
		var logger = A.Fake<ILogger<LocalMessageBus>>();
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), invoker, logger);

		var entry = new HandlerRegistryEntry(action.GetType(), typeof(SingletonWithContextHandler), false);
		IHandlerRegistryEntry? outEntry = entry;
		_ = A.CallTo(() => registry.TryGetHandler(A<Type>._, out outEntry))
			.Returns(true)
			.AssignsOutAndRefParameters(entry);
		_ = A.CallTo(() => invoker.InvokeAsync(handler, action, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult<object?>(null));

		// Act
		await bus.SendAsync(action, context, CancellationToken.None);
		await bus.SendAsync(action, context, CancellationToken.None);
		await bus.SendAsync(action, context, CancellationToken.None);

		// Assert
		provider.ResolutionCount.ShouldBe(3);
		handler.Context.ShouldBe(context);
	}

	[Fact]
	public async Task SendAsync_Should_Fallback_To_RootProvider_When_RequestServices_Cannot_Resolve_Handler_Dependencies()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<RequestServicesFallbackAction, RequestServicesFallbackHandler>();
		// Arrange
		string? capturedCorrelationId = null;
		var services = new ServiceCollection();
		_ = services.AddSingleton<Action<string>>(value => capturedCorrelationId = value);
		_ = services.AddTransient<RequestServicesFallbackHandler>();
		var rootProvider = services.BuildServiceProvider();
		var registry = new HandlerRegistry();
		registry.Register(typeof(RequestServicesFallbackAction), typeof(RequestServicesFallbackHandler), expectsResponse: false);
		var bus = new LocalMessageBus(
			rootProvider,
			registry,
			new HandlerActivator(),
			new HandlerInvoker(),
			A.Fake<ILogger<LocalMessageBus>>());
		var context = new MessageContext
		{
			CorrelationId = Guid.NewGuid().ToString(),
			RequestServices = new NullServiceProvider(),
		};
		var action = new RequestServicesFallbackAction();

		// Act
		await bus.SendAsync(action, context, CancellationToken.None);

		// Assert
		capturedCorrelationId.ShouldBe(context.CorrelationId);
	}

	#endregion

	#region Test Helpers

	private sealed class TestActionHandler { }
	private sealed class TestDocumentHandler { }
	private sealed class SourceBackedInvoker(Func<CancellationToken, ValueTask<object?>> invoke) : IHandlerInvoker, IValueTaskHandlerInvoker
	{
		public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("The ValueTask invocation path must be used.");

		public ValueTask<object?> InvokeValueTaskAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) => invoke(cancellationToken);
	}

	private sealed class SingleConsumptionSource : IValueTaskSource<object?>
	{
		private ManualResetValueTaskSourceCore<object?> _source = new() { RunContinuationsAsynchronously = true };

		public int ConsumptionCount { get; private set; }

		public ValueTask<object?> Invocation => new(this, _source.Version);

		public void Complete() => _source.SetResult(null);

		public void Fail(Exception exception) => _source.SetException(exception);

		public object? GetResult(short token)
		{
			ConsumptionCount++;
			if (ConsumptionCount != 1)
			{
				throw new InvalidOperationException("ValueTask source consumed more than once.");
			}

			return _source.GetResult(token);
		}

		public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

		public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
			_source.OnCompleted(continuation, state, token, flags);
	}

	private sealed class SequentialFanout;
	private sealed class ConcurrentFanout;
	private sealed class FanoutSnapshotEvent<TMode> : IDispatchEvent;
	private sealed class FirstFanoutHandler<TMode> : IEventHandler<FanoutSnapshotEvent<TMode>>
	{
		public int Calls { get; private set; }
		public ValueTask HandleAsync(FanoutSnapshotEvent<TMode> message, IMessageContext context, CancellationToken token)
		{
			Calls++;
			return ValueTask.CompletedTask;
		}
	}
	private sealed class SecondFanoutHandler<TMode> : IEventHandler<FanoutSnapshotEvent<TMode>>
	{
		public int Calls { get; private set; }
		internal IMessageContext? Observed;
		public ValueTask HandleAsync(FanoutSnapshotEvent<TMode> message, IMessageContext context, CancellationToken token)
		{
			Calls++;
			Observed = context;
			return ValueTask.CompletedTask;
		}
	}

	private sealed class ActivationContextEvent : IDispatchEvent;
	private sealed class ActivationContextEventHandler : IEventHandler<ActivationContextEvent>
	{
		public int Calls { get; private set; }
		public ValueTask HandleAsync(ActivationContextEvent message, IMessageContext context, CancellationToken token)
		{
			Calls++;
			return ValueTask.CompletedTask;
		}
	}

	private sealed class TestEventHandler1 { }
	private sealed class TestEventHandler2 { }
	private sealed class TestEventHandler3 { }
	private sealed class SingletonNoContextHandler { }
	private sealed class SingletonWithContextHandler
	{
		public IMessageContext? Context { get; set; }
	}
	private sealed class TypedUltraLocalAction : IDispatchAction
	{
		public string MessageId => nameof(TypedUltraLocalAction);
		public DateTimeOffset Timestamp => DateTimeOffset.UtcNow;
		public IReadOnlyDictionary<string, object> Headers => new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => nameof(TypedUltraLocalAction);
		public IMessageFeatures Features => A.Fake<IMessageFeatures>();
		public Guid Id => Guid.NewGuid();
		public MessageKinds Kind => MessageKinds.Action;
	}

	private sealed class TypedUltraLocalHandler : IActionHandler<TypedUltraLocalAction>
	{
		public int CallCount { get; private set; }

		public ValueTask HandleAsync(TypedUltraLocalAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			CallCount++;
			return ValueTask.CompletedTask;
		}
	}

	private sealed record FastInvokerNoResponseAction : IDispatchAction;
	private sealed record FastInvokerContextAction : IDispatchAction;
	private sealed record UnregisteredUltraLocalAction : IDispatchAction;

	private sealed record FastInvokerResponseAction : IDispatchAction<int>
	{
		public int Value { get; init; }
	}

	private sealed class FastInvokerNoResponseHandler : IActionHandler<FastInvokerNoResponseAction>
	{
		public int CallCount { get; private set; }

		public ValueTask HandleAsync(FastInvokerNoResponseAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = action;
			_ = cancellationToken;
			CallCount++;
			return ValueTask.CompletedTask;
		}
	}

	private sealed class FastInvokerResponseHandler : IActionHandler<FastInvokerResponseAction, int>
	{
		public int CallCount { get; private set; }

		public ValueTask<int> HandleAsync(FastInvokerResponseAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = cancellationToken;
			CallCount++;
			return ValueTask.FromResult(action.Value * 2);
		}
	}

	private sealed class FastInvokerContextHandler : IActionHandler<FastInvokerContextAction>
	{
		public IMessageContext? Context { get; set; }

		public ValueTask HandleAsync(FastInvokerContextAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = action;
			_ = cancellationToken;
			return ValueTask.CompletedTask;
		}
	}

	private sealed class CountingServiceProvider(Type trackedType, object instance) : IServiceProvider, IServiceProviderIsService
	{
		private readonly HandlerLifetimeRegistry _lifetimes = new(
			new ServiceCollection().AddSingleton(trackedType, instance));

		public int ResolutionCount { get; private set; }

		public object? GetService(Type serviceType)
		{
			if (serviceType == typeof(HandlerLifetimeRegistry))
			{
				return _lifetimes;
			}

			if (serviceType == typeof(IServiceProviderIsService))
			{
				return this;
			}

			if (serviceType == trackedType)
			{
				ResolutionCount++;
				return instance;
			}

			return null;
		}

	public bool IsService(Type serviceType)
		=> serviceType == typeof(IServiceProviderIsService) || serviceType == trackedType;
	}

	private sealed class NullServiceProvider : IServiceProvider
	{
		public object? GetService(Type serviceType) => null;
	}

	private sealed class RequestServicesFallbackAction : IDispatchAction
	{
		public string MessageId => Guid.NewGuid().ToString();
		public DateTimeOffset Timestamp => DateTimeOffset.UtcNow;
		public IReadOnlyDictionary<string, object> Headers => new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => nameof(RequestServicesFallbackAction);
		public IMessageFeatures Features => A.Fake<IMessageFeatures>();
		public Guid Id => Guid.NewGuid();
		public MessageKinds Kind => MessageKinds.Action;
	}

	private sealed class RequestServicesFallbackHandler(Action<string> captureCorrelationId) : IActionHandler<RequestServicesFallbackAction>
	{
		public IMessageContext? Context { get; set; }

		public ValueTask HandleAsync(RequestServicesFallbackAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			if (Context?.CorrelationId is { } correlationId)
			{
				captureCorrelationId(correlationId);
			}

			return ValueTask.CompletedTask;
		}
	}

	private sealed class TestEvent : IDispatchEvent
	{
		public string MessageId => "test-message-id";
		public DateTimeOffset Timestamp => DateTimeOffset.UtcNow;
		public IReadOnlyDictionary<string, object> Headers => new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => nameof(TestEvent);
		public IMessageFeatures Features => A.Fake<IMessageFeatures>();
		public Guid Id => Guid.NewGuid();
		public MessageKinds Kind => MessageKinds.Event;
	}

	#endregion
}
