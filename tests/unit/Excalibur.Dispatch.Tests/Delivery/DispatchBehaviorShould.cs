// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// Typed per-action dispatch behaviours, registered through the real container and composed into the action's
/// handler slot.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class DispatchBehaviorShould
{
	[Fact]
	public async Task WrapTheTypedHandlerCallWithTheTypedResponseInHand()
	{
		using var provider = Build(services => services.AddDispatchBehavior<Doubling, int, AddOneBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		var result = await dispatcher.DispatchAsync<Doubling, int>(new Doubling(20), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(41);
		provider.GetRequiredService<AddOneBehavior>().SeenContexts.ShouldBe([context]);
	}

	[Fact]
	public async Task RunTheFirstRegisteredBehaviourOutermost()
	{
		using var provider = Build(services => services
			.AddDispatchBehavior<Doubling, int, AddOneBehavior>()
			.AddDispatchBehavior<Doubling, int, TimesTenBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<Doubling, int>(new Doubling(2), new MessageContext(), CancellationToken.None);

		// handler 4, inner behaviour x10 -> 40, outer behaviour +1 -> 41
		result.ReturnValue.ShouldBe(41);
	}

	[Fact]
	public async Task RunOnTheUntypedDispatchPathToo()
	{
		using var provider = Build(services => services.AddDispatchBehavior<Doubling, int, AddOneBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		var result = await dispatcher.DispatchAsync(new Doubling(5), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.UntypedReturnValue.ShouldBe(11);
	}

	[Fact]
	public async Task LetABehaviourShortCircuitTheHandler()
	{
		using var provider = Build(services => services.AddDispatchBehavior<Doubling, int, ShortCircuitBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		DoublingHandler.Calls = 0;

		var result = await dispatcher.DispatchAsync<Doubling, int>(new Doubling(5), new MessageContext(), CancellationToken.None);

		result.ReturnValue.ShouldBe(-1);
		DoublingHandler.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task LeaveAnActionWithoutABehaviourUntouched()
	{
		// Liveness partner: a behaviour is scoped to its action. Another action in the same container runs bare.
		using var provider = Build(services => services.AddDispatchBehavior<Doubling, int, AddOneBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<Tripling, int>(new Tripling(5), new MessageContext(), CancellationToken.None);

		result.ReturnValue.ShouldBe(15);
	}

	[Fact]
	public async Task ApplyARepeatedRegistrationOnce()
	{
		using var provider = Build(services => services
			.AddDispatchBehavior<Doubling, int, AddOneBehavior>()
			.AddDispatchBehavior<Doubling, int, AddOneBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<Doubling, int>(new Doubling(1), new MessageContext(), CancellationToken.None);

		result.ReturnValue.ShouldBe(3);
	}

	[Fact]
	public async Task RefuseABehaviourForAnActionWithNoHandler()
	{
		using var provider = Build(services => services.AddDispatchBehavior<Orphan, int, OrphanBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => dispatcher.DispatchAsync<Doubling, int>(new Doubling(1), new MessageContext(), CancellationToken.None).AsTask());

		error.Message.ShouldContain(typeof(Orphan).FullName!);
	}

	[Fact]
	public async Task AllocateNothingForTheChainOnATypedQuery()
	{
		// The chain is composed once per container: a dispatch through a behaviour that allocates nothing itself
		// costs the same as a dispatch of an action with no behaviour.
		using var provider = Build(services => services.AddDispatchBehavior<Doubling, int, PassThroughBehavior>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		var bare = await MeasureAsync(() => dispatcher.DispatchAsync<Tripling, int>(Tripling.One, context, CancellationToken.None));
		var wrapped = await MeasureAsync(() => dispatcher.DispatchAsync<Doubling, int>(Doubling.One, context, CancellationToken.None));

		(wrapped - bare).ShouldBeLessThanOrEqualTo(4, $"a dispatch through a behaviour allocated {wrapped:F1} B against {bare:F1} B without one");
	}

	private static async Task<double> MeasureAsync(Func<ValueTask<MessageResult<int>>> dispatch)
	{
		for (var i = 0; i < 2000; i++)
		{
			(await dispatch()).Succeeded.ShouldBeTrue();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
		{
			_ = await dispatch();
		}

		return (GC.GetAllocatedBytesForCurrentThread() - before) / 1000.0;
	}

	private static ServiceProvider Build(Action<IServiceCollection> register)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Doubling, int, DoublingHandler>(ServiceLifetime.Singleton);
		_ = services.AddActionHandler<Tripling, int, TriplingHandler>(ServiceLifetime.Singleton);
		register(services);
		return services.BuildServiceProvider();
	}

	internal sealed class Doubling(int value) : IDispatchAction<int>
	{
		internal static readonly Doubling One = new(1);

		internal int Value { get; } = value;
	}

	internal sealed class Tripling(int value) : IDispatchAction<int>
	{
		internal static readonly Tripling One = new(1);

		internal int Value { get; } = value;
	}

	internal sealed class Orphan : IDispatchAction<int>;

	internal sealed class DoublingHandler : IActionHandler<Doubling, int>
	{
		internal static int Calls;

		public ValueTask<int> HandleAsync(Doubling action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Calls);
			return new(action.Value * 2);
		}
	}

	internal sealed class TriplingHandler : IActionHandler<Tripling, int>
	{
		public ValueTask<int> HandleAsync(Tripling action, IMessageContext context, CancellationToken cancellationToken) => new(action.Value * 3);
	}

	internal sealed class AddOneBehavior : IDispatchBehavior<Doubling, int>
	{
		internal List<IMessageContext> SeenContexts { get; } = [];

		public async ValueTask<int> HandleAsync(Doubling message, IMessageContext context, DispatchActionDelegate<Doubling, int> next, CancellationToken cancellationToken)
		{
			SeenContexts.Add(context);
			return await next(message, context, cancellationToken).ConfigureAwait(false) + 1;
		}
	}

	internal sealed class TimesTenBehavior : IDispatchBehavior<Doubling, int>
	{
		public async ValueTask<int> HandleAsync(Doubling message, IMessageContext context, DispatchActionDelegate<Doubling, int> next, CancellationToken cancellationToken) =>
			await next(message, context, cancellationToken).ConfigureAwait(false) * 10;
	}

	internal sealed class ShortCircuitBehavior : IDispatchBehavior<Doubling, int>
	{
		public ValueTask<int> HandleAsync(Doubling message, IMessageContext context, DispatchActionDelegate<Doubling, int> next, CancellationToken cancellationToken) =>
			new(-1);
	}

	internal sealed class PassThroughBehavior : IDispatchBehavior<Doubling, int>
	{
		public ValueTask<int> HandleAsync(Doubling message, IMessageContext context, DispatchActionDelegate<Doubling, int> next, CancellationToken cancellationToken) =>
			next(message, context, cancellationToken);
	}

	internal sealed class OrphanBehavior : IDispatchBehavior<Orphan, int>
	{
		public ValueTask<int> HandleAsync(Orphan message, IMessageContext context, DispatchActionDelegate<Orphan, int> next, CancellationToken cancellationToken) =>
			next(message, context, cancellationToken);
	}
}
