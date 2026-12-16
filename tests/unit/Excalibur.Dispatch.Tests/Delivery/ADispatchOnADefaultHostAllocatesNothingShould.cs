// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Tests.Helpers;

using Microsoft.Extensions.DependencyInjection;

using AllocationCommand = Excalibur.Dispatch.Tests.Delivery.TypedDispatchAllocationShould.AllocationCommand;
using AllocationCommandHandler = Excalibur.Dispatch.Tests.Delivery.TypedDispatchAllocationShould.AllocationCommandHandler;
using AllocationQuery = Excalibur.Dispatch.Tests.Delivery.TypedDispatchAllocationShould.AllocationQuery;
using AllocationQueryHandler = Excalibur.Dispatch.Tests.Delivery.TypedDispatchAllocationShould.AllocationQueryHandler;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A host that has not asked for the ambient message context pays nothing for it: a dispatch to a handler that
/// completes synchronously allocates no bytes, on a context the caller supplies and on one the dispatcher rents.
/// </summary>
/// <remarks>
/// The handler is handed its context as a parameter, so nothing has to be published for it to find. Publishing
/// is an <c>AsyncLocal</c> write, which copies the execution context: that copy is the allocation these arms
/// watch for. Allocation is deterministic on a given build, so an absolute bound is sound here.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ADispatchOnADefaultHostAllocatesNothingShould(ITestOutputHelper output)
{
	private const int WarmupDispatches = 2000;
	private const int MeasuredDispatches = 1000;

	// Absorbs a one-off cost that survived warm-up, spread over the measured dispatches. One publication is 72 B.
	private const double ToleranceBytes = 4;

	[Theory]
	[InlineData("command", false)]
	[InlineData("command", true)]
	[InlineData("query", false)]
	[InlineData("query", true)]
	public void AllocateNothingPerDispatchWithoutTheAccessor(string kind, bool contextFree)
	{
		using var provider = Build(withAccessor: false);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var bytes = Measure(Arm(kind, contextFree, dispatcher, new MessageContext()));
		output.WriteLine($"{kind} contextFree={contextFree}: {bytes:F1} B per dispatch");

		bytes.ShouldBeLessThanOrEqualTo(
			ToleranceBytes,
			$"a {kind} dispatch ({(contextFree ? "context-free" : "on the caller's context")}) allocated {bytes:F1} B on a host with no accessor");
	}

	[Theory]
	[InlineData("command", false)]
	[InlineData("command", true)]
	[InlineData("query", false)]
	[InlineData("query", true)]
	public async Task RunTheHandlerOnTheMeasuredPath(string kind, bool contextFree)
	{
		// Liveness partner: a dispatcher that ran no handler would also allocate nothing.
		using var provider = Build(withAccessor: false);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		if (kind == "query")
		{
			var result = contextFree
				? await dispatcher.DispatchAsync<AllocationQuery, int>(new AllocationQuery(41), CancellationToken.None)
				: await dispatcher.DispatchAsync<AllocationQuery, int>(new AllocationQuery(41), context, CancellationToken.None);
			result.Succeeded.ShouldBeTrue();
			result.ReturnValue.ShouldBe(42);
			return;
		}

		var before = CountingCommandHandler.Calls;
		var outcome = contextFree
			? await dispatcher.DispatchAsync(CountedCommand.Instance, CancellationToken.None)
			: await dispatcher.DispatchAsync(CountedCommand.Instance, context, CancellationToken.None);
		outcome.Succeeded.ShouldBeTrue();
		(CountingCommandHandler.Calls - before).ShouldBe(1);
	}

	[Theory]
	[InlineData("command", false)]
	[InlineData("command", true)]
	[InlineData("query", false)]
	[InlineData("query", true)]
	public void AllocateForThePublicationOnceTheAccessorIsRegistered(string kind, bool contextFree)
	{
		// The other half of the switch: were this to read zero, the accessor would be registered and inert.
		using var provider = Build(withAccessor: true);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var bytes = Measure(Arm(kind, contextFree, dispatcher, new MessageContext()));
		output.WriteLine($"{kind} contextFree={contextFree}: {bytes:F1} B per dispatch");

		bytes.ShouldBeGreaterThan(
			ToleranceBytes,
			$"a {kind} dispatch allocated {bytes:F1} B with the accessor registered: the ambient context was not published");
	}

	[Fact]
	public async Task ExposeTheDispatchContextThroughTheAccessorWhenRegistered()
	{
		using var provider = Build(withAccessor: true);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var accessor = provider.GetRequiredService<IMessageContextAccessor>();
		var context = new MessageContext();
		var probe = new AccessorProbe();

		_ = await dispatcher.DispatchAsync(probe, context, CancellationToken.None);

		probe.FromParameter.ShouldBeSameAs(context);
		probe.FromAccessor.ShouldBeSameAs(context, "inside a handler the accessor returns the context of that dispatch");
		accessor.MessageContext.ShouldBeNull("the ambient context is cleared when the dispatch ends");
	}

	[Fact]
	public void NotRegisterTheAccessorUnlessAsked()
	{
		using var provider = Build(withAccessor: false);

		provider.GetService<IMessageContextAccessor>().ShouldBeNull();
		_ = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IMessageContextAccessor>());
	}

	// See TypedDispatchAllocationShould: the measuring code must allocate nothing of its own, so these are
	// synchronous helpers over handlers that complete synchronously, and the delegate is built once per arm.
	private static double Measure(Func<bool> dispatch)
	{
		for (var i = 0; i < WarmupDispatches; i++)
		{
			dispatch().ShouldBeTrue();
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < MeasuredDispatches; i++)
		{
			_ = dispatch();
		}

		return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)MeasuredDispatches;
	}

	internal static Func<bool> Arm(string kind, bool contextFree, IDispatcher dispatcher, IMessageContext context) =>
		(kind, contextFree) switch
		{
			("command", false) => () => Done(dispatcher.DispatchAsync(AllocationCommand.Instance, context, CancellationToken.None)),
			("command", true) => () => Done(dispatcher.DispatchAsync(AllocationCommand.Instance, CancellationToken.None)),
			("query", false) => () => Done(dispatcher.DispatchAsync<AllocationQuery, int>(AllocationQuery.Instance, context, CancellationToken.None)),
			_ => () => Done(dispatcher.DispatchAsync<AllocationQuery, int>(AllocationQuery.Instance, CancellationToken.None)),
		};

	internal static double MeasureArm(string kind, bool contextFree, IDispatcher dispatcher) =>
		Measure(Arm(kind, contextFree, dispatcher, new MessageContext()));

	private static bool Done<T>(ValueTask<T> pending) => pending.IsCompletedSuccessfully;

	internal static ServiceProvider Build(bool withAccessor)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<AllocationCommand, AllocationCommandHandler>(ServiceLifetime.Singleton);
		_ = services.AddActionHandler<AllocationQuery, int, AllocationQueryHandler>(ServiceLifetime.Singleton);
		_ = services.AddActionHandler<CountedCommand, CountingCommandHandler>(ServiceLifetime.Singleton);
		var subjectContracts = new List<Type>
		{
			typeof(IActionHandler<AllocationCommand>),
			typeof(IActionHandler<AllocationQuery, int>),
			typeof(IActionHandler<CountedCommand>),
		};
		if (withAccessor)
		{
			WithAccessor(services);
			subjectContracts.Add(typeof(IActionHandler<AccessorProbe>));
		}

		HandlerCompositionIsolation.RetainHandlerContracts(services, [.. subjectContracts]);
		return services.BuildServiceProvider();
	}

	private static void WithAccessor(IServiceCollection services)
	{
		_ = services.AddMessageContextAccessor();
		_ = services.AddActionHandler<AccessorProbe, AccessorProbeHandler>(ServiceLifetime.Singleton);
	}

	internal sealed class AccessorProbe : IDispatchAction
	{
		internal IMessageContext? FromAccessor { get; set; }

		internal IMessageContext? FromParameter { get; set; }
	}

	internal sealed class AccessorProbeHandler(IMessageContextAccessor accessor) : IActionHandler<AccessorProbe>
	{
		public ValueTask HandleAsync(AccessorProbe action, IMessageContext context, CancellationToken cancellationToken)
		{
			action.FromAccessor = accessor.MessageContext;
			action.FromParameter = context;
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class CountedCommand : IDispatchAction
	{
		internal static readonly CountedCommand Instance = new();
	}

	internal sealed class CountingCommandHandler : IActionHandler<CountedCommand>
	{
		internal static int Calls;

		public ValueTask HandleAsync(CountedCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Calls);
			return ValueTask.CompletedTask;
		}
	}
}
