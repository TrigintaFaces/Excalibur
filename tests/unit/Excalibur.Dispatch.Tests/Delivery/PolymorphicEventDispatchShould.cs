// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// An event handler registered for an event type receives every event assignable to it: a handler for a base
/// class or an implemented interface also receives derived events, most-derived handlers first, then base classes
/// before interfaces whatever the registration order. The liveness
/// partners: a handler for a derived type never receives its base, and an unrelated handler receives nothing.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class PolymorphicEventDispatchShould
{
	public PolymorphicEventDispatchShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<OrderEvent, BaseHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<IAuditable, AuditHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<OrderShipped, ShippedHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<Unrelated, UnrelatedHandler>();
	}

	internal interface IAuditable : IDispatchEvent;

	internal class OrderEvent : IDispatchEvent;

	internal sealed class OrderShipped : OrderEvent, IAuditable;

	internal sealed class Unrelated : IDispatchEvent;

	internal sealed class Log
	{
		private readonly List<string> _entries = [];

		public IReadOnlyList<string> Entries
		{
			get { lock (_entries) { return [.. _entries]; } }
		}

		public void Add(string entry)
		{
			lock (_entries) { _entries.Add(entry); }
		}
	}

	internal sealed class BaseHandler(Log log) : IEventHandler<OrderEvent>
	{
		public ValueTask HandleAsync(OrderEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			log.Add($"base:{eventMessage.GetType().Name}");
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class AuditHandler(Log log) : IEventHandler<IAuditable>
	{
		public ValueTask HandleAsync(IAuditable eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			log.Add($"audit:{eventMessage.GetType().Name}");
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class ShippedHandler(Log log) : IEventHandler<OrderShipped>
	{
		public ValueTask HandleAsync(OrderShipped eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			log.Add("shipped:OrderShipped");
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class UnrelatedHandler(Log log) : IEventHandler<Unrelated>
	{
		public ValueTask HandleAsync(Unrelated eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			log.Add("unrelated");
			return ValueTask.CompletedTask;
		}
	}

	// Forces the middleware pipeline path.
	internal sealed class PassThrough : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
			=> nextDelegate(message, context, cancellationToken);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task DeliverADerivedEventToHandlersOfItsBaseClassAndInterfacesMostDerivedFirst(bool pipeline)
	{
		await using var provider = Build(pipeline);

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new OrderShipped(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		var log = provider.GetRequiredService<Log>().Entries;
		log.ShouldBe(["shipped:OrderShipped", "base:OrderShipped", "audit:OrderShipped"], ignoreOrder: false);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task NotDeliverABaseEventToAHandlerOfADerivedType(bool pipeline)
	{
		await using var provider = Build(pipeline);

		_ = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new OrderEvent(), new MessageContext(), CancellationToken.None);

		provider.GetRequiredService<Log>().Entries.ShouldBe(["base:OrderEvent"]);
	}

	[Fact]
	public async Task DeliverAnUnrelatedEventOnlyToItsOwnHandler()
	{
		await using var provider = Build(pipeline: false);

		_ = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new Unrelated(), new MessageContext(), CancellationToken.None);

		provider.GetRequiredService<Log>().Entries.ShouldBe(["unrelated"]);
	}

	[Fact]
	public async Task OrderHandlersOfEqualDepthTheSameWhateverTheRegistrationOrder()
	{
		await using var provider = Build(pipeline: false, interfaceHandlerFirst: true);

		_ = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new OrderShipped(), new MessageContext(), CancellationToken.None);

		provider.GetRequiredService<Log>().Entries.ShouldBe(["shipped:OrderShipped", "base:OrderShipped", "audit:OrderShipped"]);
	}

	private static ServiceProvider Build(bool pipeline, bool interfaceHandlerFirst = false)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<Log>();
		if (interfaceHandlerFirst)
		{
			_ = services.AddTransient<IEventHandler<IAuditable>, AuditHandler>();
		}

		_ = services.AddTransient<IEventHandler<OrderEvent>, BaseHandler>();
		if (!interfaceHandlerFirst)
		{
			_ = services.AddTransient<IEventHandler<IAuditable>, AuditHandler>();
		}

		_ = services.AddTransient<IEventHandler<OrderShipped>, ShippedHandler>();
		_ = services.AddTransient<IEventHandler<Unrelated>, UnrelatedHandler>();
		if (pipeline)
		{
			_ = services.AddSingleton<IDispatchMiddleware, PassThrough>();
		}

		_ = services.AddDispatch(configure: null);
		return services.BuildServiceProvider();
	}
}
