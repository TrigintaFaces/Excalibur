// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// Event handlers for one event share the dispatch's DI scope, so by default they run one after another:
/// two handlers that resolve the same scoped, non-thread-safe service (a connection, a unit of work) never
/// use it at the same time. Running them concurrently is an explicit opt-in.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class EventFanOutScopedServiceShould
{
	public EventFanOutScopedServiceShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<Happened, FirstHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<Happened, SecondHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterEventHandler<Happened, ThrowingHandler>();
	}

	[Fact]
	public async Task NeverOverlapTwoHandlersOnTheSharedScopedServiceByDefault()
	{
		await using var provider = Build(concurrent: null);
		var probe = provider.GetRequiredService<OverlapProbe>();

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(
			new Happened(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		probe.Calls.ShouldBe(2, "both handlers must still run");
		probe.SameInstanceSeenTwice.ShouldBeTrue("the handlers share one scope, which is the premise");
		probe.MaxConcurrent.ShouldBe(1, "the shared scoped service was used concurrently");
	}

	[Fact]
	public async Task RunHandlersConcurrentlyWhenTheConsumerOptsIn()
	{
		// Liveness of the option: opting in really does start the second handler before the first completes.
		await using var provider = Build(concurrent: true);
		var probe = provider.GetRequiredService<OverlapProbe>();

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(
			new Happened(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		probe.Calls.ShouldBe(2);
		probe.MaxConcurrent.ShouldBe(2);
	}

	[Fact]
	public async Task StillRunEveryHandlerAndSurfaceTheFaultWhenTheFirstSequentialHandlerThrows()
	{
		// Sequential must keep fault independence: a throwing first handler does not stop the second.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<OverlapProbe>();
		_ = services.AddScoped<UnitOfWork>();
		_ = services.AddScoped<IEventHandler<Happened>, ThrowingHandler>();
		_ = services.AddScoped<IEventHandler<Happened>, SecondHandler>();
		_ = services.AddDispatch(configure: null);
		await using var provider = services.BuildServiceProvider();

		_ = await Should.ThrowAsync<InvalidOperationException>(() => provider.GetRequiredService<IDispatcher>().DispatchAsync(
			new Happened(), new MessageContext(), CancellationToken.None).AsTask());

		provider.GetRequiredService<OverlapProbe>().Calls.ShouldBe(1, "the handler after the throwing one must still run");
	}

	private static ServiceProvider Build(bool? concurrent)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<OverlapProbe>();
		_ = services.AddScoped<UnitOfWork>();
		_ = services.AddScoped<IEventHandler<Happened>, FirstHandler>();
		_ = services.AddScoped<IEventHandler<Happened>, SecondHandler>();
		if (concurrent is { } value)
		{
			_ = services.Configure<DispatchOptions>(o => o.Features.RunEventHandlersConcurrently = value);
		}

		_ = services.AddDispatch(configure: null);
		return services.BuildServiceProvider();
	}

	internal sealed class Happened : IDispatchEvent;

	internal sealed class OverlapProbe
	{
		private int _active;
		private int _max;
		private int _calls;
		private UnitOfWork? _first;

		public int MaxConcurrent => Volatile.Read(ref _max);

		public int Calls => Volatile.Read(ref _calls);

		public bool SameInstanceSeenTwice { get; private set; }

		public async Task UseAsync(UnitOfWork unitOfWork)
		{
			if (Interlocked.CompareExchange(ref _first, unitOfWork, null) is { } previous)
			{
				SameInstanceSeenTwice = ReferenceEquals(previous, unitOfWork);
			}

			var now = Interlocked.Increment(ref _active);
			int seen;
			while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
			{
			}

			await Task.Delay(50).ConfigureAwait(false);
			_ = Interlocked.Decrement(ref _active);
			_ = Interlocked.Increment(ref _calls);
		}
	}

	internal sealed class UnitOfWork;

	internal sealed class FirstHandler(UnitOfWork unitOfWork, OverlapProbe probe) : IEventHandler<Happened>
	{
		public ValueTask HandleAsync(Happened eventMessage, IMessageContext context, CancellationToken cancellationToken) => new ValueTask(probe.UseAsync(unitOfWork));
	}

	internal sealed class SecondHandler(UnitOfWork unitOfWork, OverlapProbe probe) : IEventHandler<Happened>
	{
		public ValueTask HandleAsync(Happened eventMessage, IMessageContext context, CancellationToken cancellationToken) => new ValueTask(probe.UseAsync(unitOfWork));
	}

	internal sealed class ThrowingHandler(UnitOfWork unitOfWork) : IEventHandler<Happened>
	{
		public ValueTask HandleAsync(Happened eventMessage, IMessageContext context, CancellationToken cancellationToken)
			=> throw new InvalidOperationException($"first handler failed with {unitOfWork.GetType().Name} resolved");
	}
}
