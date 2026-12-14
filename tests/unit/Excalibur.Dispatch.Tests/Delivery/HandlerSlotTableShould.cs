// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// One slot table serves every in-process action: a command, a typed query and an untyped dispatch of a
/// query all resolve their handler through the bus's slot for the action type, and the dispatcher's direct
/// path runs that slot.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class HandlerSlotTableShould
{
	internal sealed class Counter
	{
		public int Commands;
	}

	internal sealed class Ping : IDispatchAction;

	internal sealed class Next : IDispatchAction<int>;

	internal sealed class Unhandled : IDispatchAction;

	internal sealed class PingHandler(Counter counter) : IActionHandler<Ping>
	{
		public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref counter.Commands);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class NextHandler : IActionHandler<Next, int>
	{
		public ValueTask<int> HandleAsync(Next action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(7);
	}

	[Fact]
	public void HoldASlotForACommandAndForAQuery()
	{
		using var provider = Build();
		var bus = provider.GetRequiredService<LocalMessageBus>();

		bus.GetSlot(typeof(Ping)).ShouldBeOfType<CommandSlot>();
		bus.GetSlot(typeof(Next)).ShouldBeOfType<HandlerSlot<int>>();
	}

	[Fact]
	public void HoldNoSlotForAnActionWithoutAHandler()
	{
		// Liveness partner of the table: it is keyed by the registered handlers, not by every action asked about.
		using var provider = Build();

		provider.GetRequiredService<LocalMessageBus>().GetSlot(typeof(Unhandled)).ShouldBeNull();
	}

	[Fact]
	public async Task RunTheCommandAndBothQueryShapesThroughTheirSlots()
	{
		using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		(await dispatcher.DispatchAsync(new Ping(), context, CancellationToken.None)).Succeeded.ShouldBeTrue();
		(await dispatcher.DispatchAsync<Next, int>(new Next(), context, CancellationToken.None)).ReturnValue.ShouldBe(7);
		IDispatchMessage untyped = new Next();
		(await dispatcher.DispatchAsync(untyped, context, CancellationToken.None)).UntypedReturnValue.ShouldBe(7);

		provider.GetRequiredService<Counter>().Commands.ShouldBe(1);
	}

	private static ServiceProvider Build()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Ping, PingHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Next, NextHandler, int>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<Counter>();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<Ping, PingHandler>(ServiceLifetime.Singleton);
		_ = services.AddActionHandler<Next, int, NextHandler>(ServiceLifetime.Singleton);
		return services.BuildServiceProvider();
	}
}
