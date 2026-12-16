// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A typed query whose handler completes synchronously must cost no more per dispatch than a command through
/// the same container and the same reused context: its response travels typed in <see cref="MessageResult{T}" />,
/// so there is no response box, no result object and no task to pay for.
/// </summary>
/// <remarks>
/// The arms compare two dispatches that share everything except the response, so the comparison stays true if
/// the shared cost (handler activation, the ambient-context write) legitimately moves. Allocation is
/// deterministic on a given build, which makes an equality bound sound where a timing bound would not be.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TypedDispatchAllocationShould
{
	private const int WarmupDispatches = 2000;
	private const int MeasuredDispatches = 1000;

	// A few bytes absorb a one-off cost that survived warmup; a response box alone is 24 B per dispatch.
	private const double ToleranceBytes = 4;

	[Fact]
	public void AllocateNoMoreForATypedQueryThanForACommand()
	{
		using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		var command = Measure(() => DispatchCommand(dispatcher, context));
		var query = Measure(() => DispatchQuery(dispatcher, context));

		(query - command).ShouldBeLessThanOrEqualTo(
			ToleranceBytes,
			$"a typed query allocated {query:F1} B per dispatch against {command:F1} B for a command over the same context");
	}

	[Fact]
	public async Task ReturnTheHandlersResponseTypedOnEveryMeasuredDispatch()
	{
		// Liveness partner: the measured path must be the one that runs the handler and carries its value.
		using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		for (var i = 0; i < 3; i++)
		{
			var result = await dispatcher.DispatchAsync<AllocationQuery, int>(new AllocationQuery(i), context, CancellationToken.None);
			result.Succeeded.ShouldBeTrue();
			result.ReturnValue.ShouldBe(i + 1);
		}
	}

	// THE MEASURING CODE MUST ALLOCATE NOTHING OF ITS OWN, AND "async" DOES NOT QUALIFY. These helpers used to
	// be async methods awaiting the dispatch. In an unoptimised build the compiler emits an async state
	// machine as a heap object, and the two helpers awaited different result types, so their state machines
	// were different sizes: the arm read 264 B against 248 B in Debug and passed in Release, measuring its own
	// helpers rather than the dispatcher. Both handlers complete synchronously, so each helper only observes
	// that the dispatch completed, which needs no state machine in either configuration. The VALUE a
	// dispatch returns is checked by the liveness arm above, not here.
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

	// True when the dispatch completed synchronously and successfully. An incomplete task would mean the
	// arm was measuring a continuation, so the warm-up loop asserts this on every call.
	private static bool DispatchCommand(IDispatcher dispatcher, IMessageContext context) =>
		CompletedSynchronously(dispatcher.DispatchAsync(AllocationCommand.Instance, context, CancellationToken.None));

	private static bool DispatchQuery(IDispatcher dispatcher, IMessageContext context) =>
		CompletedSynchronously(dispatcher.DispatchAsync<AllocationQuery, int>(AllocationQuery.Instance, context, CancellationToken.None));

	private static bool CompletedSynchronously<T>(ValueTask<T> pending) => pending.IsCompletedSuccessfully;

	private static ServiceProvider Build()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<AllocationCommand, AllocationCommandHandler>(ServiceLifetime.Singleton);
		_ = services.AddActionHandler<AllocationQuery, int, AllocationQueryHandler>(ServiceLifetime.Singleton);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<AllocationCommand>), typeof(IActionHandler<AllocationQuery, int>));
		return services.BuildServiceProvider();
	}

	internal sealed class AllocationCommand : IDispatchAction
	{
		internal static readonly AllocationCommand Instance = new();
	}

	internal sealed class AllocationQuery(int value) : IDispatchAction<int>
	{
		internal static readonly AllocationQuery Instance = new(0);

		internal int Value { get; } = value;
	}

	internal sealed class AllocationCommandHandler : IActionHandler<AllocationCommand>
	{
		public ValueTask HandleAsync(AllocationCommand action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	internal sealed class AllocationQueryHandler : IActionHandler<AllocationQuery, int>
	{
		public ValueTask<int> HandleAsync(AllocationQuery action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value + 1);
	}
}
