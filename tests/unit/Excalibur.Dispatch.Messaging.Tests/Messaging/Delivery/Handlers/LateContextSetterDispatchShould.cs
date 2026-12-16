// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Regression")]
public sealed class LateContextSetterDispatchShould
{
	public LateContextSetterDispatchShould()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<SetterCommand, CommandHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<SetterQuery, QueryHandler, int>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<SetterEvent, EventHandlerA>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<SetterEvent, EventHandlerB>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<RetainedCommand, RetainedHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ScopedSetterQuery, ScopedSetterHandler, int>();
	}

	[Fact]
	public async Task PreserveCallerContextAfterCachedCommandQueryAndEventPlansAreWarmed()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		var commandHandler = new CommandHandler();
		var queryHandler = new QueryHandler();
		var eventHandlerA = new EventHandlerA();
		var eventHandlerB = new EventHandlerB();
		services.AddSingleton(commandHandler);
		services.AddSingleton(queryHandler);
		services.AddSingleton(eventHandlerA);
		services.AddSingleton(eventHandlerB);
		services.AddSingleton<IActionHandler<SetterCommand>>(commandHandler);
		services.AddSingleton<IActionHandler<SetterQuery, int>>(queryHandler);
		services.AddSingleton<IEventHandler<SetterEvent>>(eventHandlerA);
		services.AddSingleton<IEventHandler<SetterEvent>>(eventHandlerB);
		services.AddDispatchPipeline();
		services.AddDispatchHandlers();
		using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
		_ = provider.GetRequiredKeyedService<IMessageBus>("Local");
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var command = new SetterCommand();
		var query = new SetterQuery();
		var evt = new SetterEvent();
		async Task Invoke(IMessageContext context, int expectedVersion)
		{
			(await dispatcher.DispatchAsync(command, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
			queryHandler.Observed = null;
			queryHandler.Version = 0;
			(await dispatcher.DispatchAsync<SetterQuery, int>(query, context, CancellationToken.None)).ReturnValue.ShouldBe(42);
			if (expectedVersion > 0)
			{
				queryHandler.Observed.ShouldBeSameAs(context);
				queryHandler.Version.ShouldBe(expectedVersion);
			}
			queryHandler.Observed = null;
			queryHandler.Version = 0;
			(await dispatcher.DispatchAsync((IDispatchMessage)query, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
			if (expectedVersion > 0)
			{
				queryHandler.Observed.ShouldBeSameAs(context);
				queryHandler.Version.ShouldBe(expectedVersion);
			}
			(await dispatcher.DispatchAsync(evt, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
		}
		await Invoke(new MessageContext(command, provider), expectedVersion: 0);
		provider.GetRequiredService<CommandHandler>().Observed.ShouldBeNull();
		for (var version = 1; version <= 2; version++)
		{
			var currentVersion = version;
			HandlerActivatorRegistry.RegisterContextSetter<CommandHandler>((h, c) => h.Set(c, currentVersion));
			HandlerActivatorRegistry.RegisterContextSetter<QueryHandler>((h, c) => h.Set(c, currentVersion));
			HandlerActivatorRegistry.RegisterContextSetter<EventHandlerA>((h, c) => h.Set(c, currentVersion));
			HandlerActivatorRegistry.RegisterContextSetter<EventHandlerB>((h, c) => h.Set(c, currentVersion));
			var context = new MessageContext(command, provider);
			await Invoke(context, version);
			foreach (var handler in new ObservedHandler[] { provider.GetRequiredService<CommandHandler>(), provider.GetRequiredService<QueryHandler>(), provider.GetRequiredService<EventHandlerA>(), provider.GetRequiredService<EventHandlerB>() })
			{
				handler.Observed.ShouldBeSameAs(context);
				handler.Version.ShouldBe(version);
			}
		}
	}

	[Fact]
	public void StopOfferingTheNoContextSlotOnceAFirstOrReplacementSetterArrives()
	{
		var services = new ServiceCollection();
		services.AddSingleton<RetainedHandler>();
		services.AddSingleton(new HandlerLifetimeRegistry(services));
		using var provider = services.BuildServiceProvider();
		var registry = new HandlerRegistry();
		registry.Register(typeof(RetainedCommand), typeof(RetainedHandler), expectsResponse: false);
		var bus = new LocalMessageBus(provider, registry, new HandlerActivator(), new HandlerInvoker(),
			Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalMessageBus>.Instance);

		// Liveness: with no setter the command is offered its no-context slot.
		bus.TryGetDirectLocalSlot(typeof(RetainedCommand), out _, out var requiresContext, out var slot).ShouldBeTrue();
		requiresContext.ShouldBeFalse();
		slot.ShouldBeOfType<CommandSlot>();
		bus.RequiresLiveHandlerContext(typeof(RetainedCommand)).ShouldBeFalse();

		// Safety: once a setter exists the dispatcher's per-dispatch check refuses the slot, so the handler is
		// never run without its context; a replacement setter keeps it refused.
		for (var version = 1; version <= 2; version++)
		{
			var currentVersion = version;
			HandlerActivatorRegistry.RegisterContextSetter<RetainedHandler>((h, c) => h.Set(c, currentVersion));
			bus.RequiresLiveHandlerContext(typeof(RetainedCommand)).ShouldBeTrue();
			bus.TryGetDirectLocalSlot(typeof(RetainedCommand), out _, out requiresContext, out slot).ShouldBeTrue();
			requiresContext.ShouldBeTrue();
			slot.ShouldBeNull();
		}
	}

	[Fact]
	public async Task KeepCallerScopeAndAmbientAccessorWhenSetterArrivesAfterScopedQueryWarmup()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<IMessageContextAccessor>(new MessageContextAccessor());
		services.AddScoped<ScopeIdentity>();
		services.AddScoped<ScopedSetterHandler>();
		services.AddScoped<IActionHandler<ScopedSetterQuery, int>, ScopedSetterHandler>();
		services.AddDispatchPipeline();
		services.AddDispatchHandlers();
		using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
		_ = provider.GetRequiredKeyedService<IMessageBus>("Local");
		using var scope = provider.CreateScope();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var query = new ScopedSetterQuery();
		var context = new MessageContext(query, scope.ServiceProvider);
		var warm = await dispatcher.DispatchAsync<ScopedSetterQuery, int>(query, context, CancellationToken.None);
		warm.Succeeded.ShouldBeTrue();
		HandlerActivatorRegistry.RegisterContextSetter<ScopedSetterHandler>((h, c) => h.Observed = c);
		var result = await dispatcher.DispatchAsync<ScopedSetterQuery, int>(query, context, CancellationToken.None);
		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(84);
		context.RequestServices.ShouldBeSameAs(scope.ServiceProvider);
	}

	internal sealed record ScopedSetterQuery : IDispatchAction<int>;
	internal sealed class ScopeIdentity { public ScopeIdentity() { } }
	internal sealed class ScopedSetterHandler : IActionHandler<ScopedSetterQuery, int>
	{
		private readonly ScopeIdentity _identity;
		private readonly IMessageContextAccessor _accessor;
		public ScopedSetterHandler(ScopeIdentity identity, IMessageContextAccessor accessor)
		{
			_identity = identity;
			_accessor = accessor;
		}
		internal IMessageContext? Observed;
		public ValueTask<int> HandleAsync(ScopedSetterQuery action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(Observed is not null && ReferenceEquals(Observed, _accessor.MessageContext) &&
				ReferenceEquals(_identity, Observed.RequestServices?.GetRequiredService<ScopeIdentity>()) ? 84 : -1);
	}

	internal sealed record RetainedCommand : IDispatchAction;
	internal sealed class RetainedHandler : ObservedHandler, IActionHandler<RetainedCommand>
	{
		public RetainedHandler() { }
		public ValueTask HandleAsync(RetainedCommand action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	internal abstract class ObservedHandler
	{
		internal IMessageContext? Observed;
		internal int Version;
		internal void Set(IMessageContext context, int version) { Observed = context; Version = version; }
	}
	internal sealed record SetterCommand : IDispatchAction;
	internal sealed record SetterQuery : IDispatchAction<int>;
	internal sealed record SetterEvent : IDispatchEvent;
	internal sealed class CommandHandler : ObservedHandler, IActionHandler<SetterCommand>
	{
		public CommandHandler() { }
		public ValueTask HandleAsync(SetterCommand action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}
	internal sealed class QueryHandler : ObservedHandler, IActionHandler<SetterQuery, int>
	{
		public QueryHandler() { }
		public ValueTask<int> HandleAsync(SetterQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}
	internal sealed class EventHandlerA : ObservedHandler, IEventHandler<SetterEvent>
	{
		public EventHandlerA() { }
		public ValueTask HandleAsync(SetterEvent evt, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}
	internal sealed class EventHandlerB : ObservedHandler, IEventHandler<SetterEvent>
	{
		public EventHandlerB() { }
		public ValueTask HandleAsync(SetterEvent evt, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}
}
