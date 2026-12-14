// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// The context a handler is handed is the context of the dispatch that delivered its message.
/// </summary>
/// <remarks>
/// Every handler takes the context as a parameter, and nothing in a handler's signature can tell the right
/// context from any other non-null one. So each arm dispatches ON a context the test holds and asserts the
/// handler saw that same instance: a path that hands the handler a substitute, or nothing, fails here.
/// </remarks>
public sealed class AHandlerReceivesTheContextOfItsDispatchShould
{
	private sealed record ProbeCommand : IDispatchAction;

	private sealed record ProbeQuery : IDispatchAction<int>;

	private sealed record ProbeEvent : IDispatchEvent;

	private sealed class Seen
	{
		public IMessageContext? Context { get; set; }

		public IMessageContext? BehaviourContext { get; set; }

		public int Calls { get; set; }
	}

	private sealed class CommandHandler(Seen seen) : IActionHandler<ProbeCommand>
	{
		public ValueTask HandleAsync(ProbeCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			seen.Context = context;
			seen.Calls++;
			return ValueTask.CompletedTask;
		}
	}

	private sealed class QueryHandler(Seen seen) : IActionHandler<ProbeQuery, int>
	{
		public ValueTask<int> HandleAsync(ProbeQuery action, IMessageContext context, CancellationToken cancellationToken)
		{
			seen.Context = context;
			seen.Calls++;
			return ValueTask.FromResult(7);
		}
	}

	private sealed class EventHandler(Seen seen) : IEventHandler<ProbeEvent>
	{
		public ValueTask HandleAsync(ProbeEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			seen.Context = context;
			seen.Calls++;
			return ValueTask.CompletedTask;
		}
	}

	[Theory]
	[InlineData("command", ServiceLifetime.Singleton)]
	[InlineData("command", ServiceLifetime.Scoped)]
	[InlineData("query", ServiceLifetime.Singleton)]
	[InlineData("query", ServiceLifetime.Scoped)]
	[InlineData("event", ServiceLifetime.Singleton)]
	[InlineData("event", ServiceLifetime.Scoped)]
	public async Task HandTheHandlerTheContextTheCallerDispatchedOn(string kind, ServiceLifetime lifetime)
	{
		await using var provider = Build(lifetime);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = provider.GetRequiredService<IMessageContextFactory>().CreateContext();

		switch (kind)
		{
			case "command":
				_ = await dispatcher.DispatchAsync(new ProbeCommand(), context, CancellationToken.None);
				break;
			case "query":
				_ = await dispatcher.DispatchAsync<ProbeQuery, int>(new ProbeQuery(), context, CancellationToken.None);
				break;
			default:
				_ = await dispatcher.DispatchAsync(new ProbeEvent(), context, CancellationToken.None);
				break;
		}

		var seen = provider.GetRequiredService<Seen>();
		seen.Calls.ShouldBe(1, "the handler must run exactly once; if this fails the control is broken, not the subject");
		seen.Context.ShouldBeSameAs(context, "the handler must be handed the context its message was dispatched on");
	}

	[Theory]
	[InlineData("command")]
	[InlineData("query")]
	[InlineData("event")]
	public async Task HandTheHandlerAContextWhenTheCallerSuppliedNone(string kind)
	{
		await using var provider = Build(ServiceLifetime.Singleton);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		switch (kind)
		{
			case "command":
				_ = await dispatcher.DispatchAsync(new ProbeCommand(), CancellationToken.None);
				break;
			case "query":
				_ = await dispatcher.DispatchAsync<ProbeQuery, int>(new ProbeQuery(), CancellationToken.None);
				break;
			default:
				_ = await dispatcher.DispatchAsync(new ProbeEvent(), CancellationToken.None);
				break;
		}

		var seen = provider.GetRequiredService<Seen>();
		seen.Calls.ShouldBe(1);
		_ = seen.Context.ShouldNotBeNull("a dispatch with no caller context still hands the handler one");
	}

	[Theory]
	[InlineData(ServiceLifetime.Singleton)]
	[InlineData(ServiceLifetime.Scoped)]
	[InlineData(ServiceLifetime.Transient)]
	public async Task HandTheSameContextToABehaviourAndToTheHandlerBeneathIt(ServiceLifetime lifetime)
	{
		// A behaviour sits between the dispatcher and the handler and passes a context on. Both must be looking
		// at the dispatch's own context, on a host with no ambient context to fall back to.
		await using var provider = Build(lifetime, services => services.AddDispatchBehavior<ProbeQuery, int, RecordingBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = provider.GetRequiredService<IMessageContextFactory>().CreateContext();

		var result = await dispatcher.DispatchAsync<ProbeQuery, int>(new ProbeQuery(), context, CancellationToken.None);

		result.ReturnValue.ShouldBe(7, "the handler beneath the behaviour must have run");
		var seen = provider.GetRequiredService<Seen>();
		seen.BehaviourContext.ShouldBeSameAs(context);
		seen.Context.ShouldBeSameAs(context);
	}

	private sealed class RecordingBehavior(Seen seen) : IDispatchBehavior<ProbeQuery, int>
	{
		public ValueTask<int> HandleAsync(
			ProbeQuery message,
			IMessageContext context,
			DispatchActionDelegate<ProbeQuery, int> next,
			CancellationToken cancellationToken)
		{
			seen.BehaviourContext = context;
			return next(message, context, cancellationToken);
		}
	}

	private static ServiceProvider Build(ServiceLifetime lifetime, Action<IServiceCollection>? configure = null)
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ProbeCommand, CommandHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ProbeQuery, QueryHandler, int>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<ProbeEvent, EventHandler>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<Seen>();
		services.Add(new ServiceDescriptor(typeof(IActionHandler<ProbeCommand>), typeof(CommandHandler), lifetime));
		services.Add(new ServiceDescriptor(typeof(IActionHandler<ProbeQuery, int>), typeof(QueryHandler), lifetime));
		services.Add(new ServiceDescriptor(typeof(IEventHandler<ProbeEvent>), typeof(EventHandler), lifetime));
		configure?.Invoke(services);
		_ = services.AddDispatch(_ => { });
		return services.BuildServiceProvider();
	}
}
