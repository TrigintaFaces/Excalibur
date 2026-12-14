// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// The dispatcher invokes the instance registered for the handler interface and sets its context exactly once,
/// even when a different instance of the same concrete type is also registered. Covers the typed invoker path
/// every handler now takes, with and without a scoped dependency.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class RegisteredHandlerInstanceDispatchShould
{
	public RegisteredHandlerInstanceDispatchShould()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Message, Handler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Message, IActionHandler<Message>>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Message, ContextWritingHandler>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<Happened, Reaction>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<Happened, SecondReaction>();
		PrecompiledDirectDispatchRegistry.RegisterDocumentHandler<Report, ReportHandler>();
	}

	internal sealed class Message : IDispatchAction;

	internal sealed class Happened : IDispatchEvent;

	// These handlers are registered as ONE shared instance, which is the property under test. A shared
	// instance therefore READS the context per dispatch through IMessageContextAccessor instead of having it
	// written in via IMessageContextAware: one instance would otherwise hold whichever dispatch wrote last,
	// and AddDispatchHandlers refuses that combination at startup. RefuseASharedInstanceThatReceivesTheContext
	// below is the arm that proves the refusal.
	internal class Reaction : IEventHandler<Happened>
	{
		public IMessageContextAccessor? Accessor { get; set; }

		public int ContextCalls { get; private set; }

		public int HandleCalls { get; private set; }

		public ValueTask HandleAsync(Happened eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			HandleCalls++;
			if (Accessor?.MessageContext is not null)
			{
				ContextCalls++;
			}

			return ValueTask.CompletedTask;
		}
	}

	internal sealed class Handler : IActionHandler<Message>
	{
		public IMessageContextAccessor? Accessor { get; set; }

		// A FIELD read through a METHOD, deliberately not a property: the activator discovers a context sink by
		// looking for a property it can assign an IMessageContext to, so any such property here -- even one
		// typed object with a private setter -- would be written per dispatch and make this shared instance
		// exactly the hazard the startup guard refuses.
		private IMessageContext? _received;

		public int ContextCalls { get; private set; }

		public int HandleCalls { get; private set; }

		public IMessageContext? Received() => _received;

		public ValueTask HandleAsync(Message action, IMessageContext context, CancellationToken cancellationToken)
		{
			HandleCalls++;
			_received = Accessor?.MessageContext;
			if (_received is not null)
			{
				ContextCalls++;
			}

			return ValueTask.CompletedTask;
		}
	}

	// The shape the startup guard refuses: a shared instance with the context written into it.
	internal sealed class ContextWritingHandler : IActionHandler<Message>, IMessageContextAware
	{
		public void SetContext(IMessageContext context)
		{
		}

		public ValueTask HandleAsync(Message action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	internal sealed class SecondReaction : Reaction;

	internal sealed class Report : IDispatchDocument;

	internal sealed class ReportHandler : IDocumentHandler<Report>, IDisposable
	{
		public int HandleCalls { get; private set; }

		public bool Disposed { get; private set; }

		public Task HandleAsync(Report document, IMessageContext context, CancellationToken cancellationToken)
		{
			HandleCalls++;
			return Task.CompletedTask;
		}

		public void Dispose() => Disposed = true;
	}

	[Fact]
	public async Task InvokeTheRegisteredDocumentHandlerInstanceAndLeaveItsDisposalToItsOwner()
	{
		// The instance is the caller's: the dispatcher runs it, and neither the dispatcher nor the container
		// disposes an instance it was handed.
		var selected = new ReportHandler();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IDocumentHandler<Report>>(selected);
		_ = services.AddDispatch(configure: null);
		var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var first = await dispatcher.DispatchAsync(new Report(), new MessageContext(new Report(), provider), CancellationToken.None);
		var second = await dispatcher.DispatchAsync(new Report(), new MessageContext(new Report(), provider), CancellationToken.None);
		await provider.DisposeAsync();

		first.Succeeded.ShouldBeTrue();
		second.Succeeded.ShouldBeTrue();
		selected.HandleCalls.ShouldBe(2);
		selected.Disposed.ShouldBeFalse();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task InvokeTheRegisteredInterfaceInstanceAndSetItsContextExactlyOnce(bool registerDifferentConcreteInstance)
	{
		var selected = new Handler();
		var different = new Handler();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IActionHandler<Message>>(selected);
		if (registerDifferentConcreteInstance)
		{
			_ = services.AddSingleton(different);
		}

		_ = services.AddDispatch(configure: null);
		_ = services.AddMessageContextAccessor();
		await using var provider = services.BuildServiceProvider();
		var accessor = provider.GetRequiredService<IMessageContextAccessor>();
		selected.Accessor = accessor;
		different.Accessor = accessor;
		var context = new MessageContext(new Message(), provider);

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new Message(), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		selected.HandleCalls.ShouldBe(1);
		selected.ContextCalls.ShouldBe(1);
		selected.Received().ShouldBeSameAs(context);
		different.HandleCalls.ShouldBe(0);
		different.ContextCalls.ShouldBe(0);
	}

	[Fact]
	public async Task InvokeTheHandlerAFactoryRegistrationProduces()
	{
		var produced = new Handler();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IActionHandler<Message>>(_ => produced);
		_ = services.AddDispatch(configure: null);
		_ = services.AddMessageContextAccessor();
		await using var provider = services.BuildServiceProvider();
		produced.Accessor = provider.GetRequiredService<IMessageContextAccessor>();
		var context = new MessageContext(new Message(), provider);

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new Message(), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		produced.HandleCalls.ShouldBe(1);
		produced.ContextCalls.ShouldBe(1);
		produced.Received().ShouldBeSameAs(context);
	}

	[Fact]
	public async Task InvokeEachRegisteredEventHandlerInstance()
	{
		var first = new Reaction();
		var second = new SecondReaction();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IEventHandler<Happened>>(first);
		_ = services.AddSingleton<IEventHandler<Happened>>(second);
		_ = services.AddDispatch(configure: null);
		_ = services.AddMessageContextAccessor();
		await using var provider = services.BuildServiceProvider();
		var accessor = provider.GetRequiredService<IMessageContextAccessor>();
		first.Accessor = accessor;
		second.Accessor = accessor;

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new Happened(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		first.HandleCalls.ShouldBe(1);
		second.HandleCalls.ShouldBe(1);
		first.ContextCalls.ShouldBe(1);
		second.ContextCalls.ShouldBe(1);
	}

	[Fact]
	public async Task StillConstructATypeRegisteredHandlerPerDispatch()
	{
		// Liveness: a handler registered by type keeps resolving through the container.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddTransient<IActionHandler<Message>, Handler>();
		_ = services.AddDispatch(configure: null);
		await using var provider = services.BuildServiceProvider();

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new Message(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public void RefuseTwoInstancesOfOneHandlerTypeForAnEvent()
	{
		// Safety: dispatch identifies a handler by its type, so two instances of one type would silently run one
		// of them twice. The container refuses that when the handler index is built.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IEventHandler<Happened>>(new Reaction());
		_ = services.AddSingleton<IEventHandler<Happened>>(new Reaction());
		_ = services.AddDispatch(configure: null);
		using var provider = services.BuildServiceProvider();

		var ex = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IDispatcher>());

		ex.Message.ShouldContain(nameof(Reaction));

		// The refusal must be the DUPLICATE-INSTANCE one. Reaction no longer receives the context, but if it
		// ever did, the shared-context guard would throw first with a message that also names Reaction -- and
		// this arm would pass for the wrong reason.
		ex.Message.ShouldNotContain("receives the message context");
	}

	[Fact]
	public void RefuseASharedInstanceThatReceivesTheContext()
	{
		// Safety for the other half: one shared instance with the context written into it would hold whichever
		// dispatch wrote last, so concurrent dispatches would read each other's tenant and correlation id.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IActionHandler<Message>>(new ContextWritingHandler());
		_ = services.AddDispatch(configure: null);
		using var provider = services.BuildServiceProvider();

		var ex = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IDispatcher>());

		ex.Message.ShouldContain(nameof(ContextWritingHandler));
		ex.Message.ShouldContain("receives the message context");
	}
}
