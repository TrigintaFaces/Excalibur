// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Pooling;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// Work a handler started and did not await dispatches TWICE, and the pooled context is handed to another
/// tenant's message between the two. The dispatcher saves the ambient value around each dispatch and puts
/// it back afterwards; what it puts back must be the value the flow held, never a value rebuilt from the
/// pooled instance, which by then belongs to the other message.
/// </summary>
/// <remarks>
/// The interleaving, every step forced by a gate:
/// <list type="number">
/// <item>A (tenant acme) is dispatched on pooled context C; its handler starts flow F and waits.</item>
/// <item>F dispatches child1 while A is alive. child1's handler blocks, so the dispatcher's restore of
/// F's ambient value is still pending.</item>
/// <item>A returns. C is reset and goes back to the pool.</item>
/// <item>B (tenant globex) rents the same C (asserted by reference) and is HELD inside its handler.</item>
/// <item>child1 is released; the dispatcher restores F's ambient value.</item>
/// <item>F dispatches child2, which records the tenant it runs under, and only then is B released.</item>
/// </list>
/// B is held mid-handler rather than completed: that is the ordering in which C is a live context carrying
/// globex at the moment F dispatches again.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Collection("PooledContextReuse")]
public sealed class AFlowThatOutlivedItsMessageShould
{
	public AFlowThatOutlivedItsMessageShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<ParentA, ParentAHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<ParentB, ParentBHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<ParentLive, ParentLiveHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Child1, Child1Handler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Child2, Child2Handler>();
	}

	private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Not_dispatch_under_the_next_messages_tenant_after_an_earlier_dispatch_of_its_own_returned(
		bool configuredPool)
	{
		var probe = new Probe();
		await using var provider = BuildProvider(probe, configuredPool);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		// Both parents complete synchronously on this thread, so B rents the instance A returned.
		_ = await dispatcher.DispatchAsync(new ParentA(), CancellationToken.None);
		_ = await dispatcher.DispatchAsync(new ParentB(), CancellationToken.None);
		await probe.Leftover!.WaitAsync(Limit);

		// Preconditions. Without each of them the arm proves nothing.
		probe.Child1WasRunningWhenAReturned.ShouldBeTrue("child1 never started while A was alive");
		probe.Child1Tenant.ShouldBe("acme", "child1 was not dispatched as a child of the live A");
		probe.ContextB.ShouldBeSameAs(probe.ContextA, "the pool did not hand A's instance to B");
		probe.BWasHeldUntilChild2Ran.ShouldBeTrue("B was not in its handler when child2 ran");

		// Safety. The flow has no ambient parent after A returned, so child2 is a new root with no tenant.
		probe.Child2Ran.ShouldBeTrue("child2's handler never ran, so the tenant below was never observed");
		probe.Child2Tenant.ShouldBeNull();
	}

	[Fact]
	public async Task Still_hand_a_second_nested_dispatch_its_live_parent_after_the_first_returned()
	{
		// Liveness: inside a handler that is still running, the ambient value put back after one nested
		// dispatch is the parent, so the next nested dispatch is the parent's child too.
		var probe = new Probe();
		probe.Child1Release.Set();
		await using var provider = BuildProvider(probe, configuredPool: false);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		_ = await dispatcher.DispatchAsync(new ParentLive(), CancellationToken.None);

		probe.Child2Ran.ShouldBeTrue();
		probe.AmbientAfterFirstNestedDispatch.ShouldBeSameAs(probe.ContextA);
		probe.Child2Tenant.ShouldBe("acme");
		probe.Child2CausationId.ShouldBe(probe.ParentMessageId);
	}

	private static ServiceProvider BuildProvider(Probe probe, bool configuredPool)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (configuredPool)
		{
			// The pool a consumer registers in place of the default one. No pre-warming, so A's instance is in
			// its first lifetime: only the reset the pool applies when it creates an instance covers it.
			_ = services.AddSingleton<IMessageContextPool>(static sp =>
				new MessageContextPoolAdapter(
					sp, Microsoft.Extensions.Options.Options.Create(new ContextPoolingOptions())));
		}

		_ = services.AddDispatch(configure: null);
		_ = services.AddMessageContextAccessor();
		_ = services.AddSingleton(probe);
		_ = services.AddTransient<ParentAHandler>();
		_ = services.AddTransient<ParentBHandler>();
		_ = services.AddTransient<ParentLiveHandler>();
		_ = services.AddTransient<Child1Handler>();
		_ = services.AddTransient<Child2Handler>();
		_ = services.AddTransient<IActionHandler<ParentA>, ParentAHandler>();
		_ = services.AddTransient<IActionHandler<ParentB>, ParentBHandler>();
		_ = services.AddTransient<IActionHandler<ParentLive>, ParentLiveHandler>();
		_ = services.AddTransient<IActionHandler<Child1>, Child1Handler>();
		_ = services.AddTransient<IActionHandler<Child2>, Child2Handler>();
		return services.BuildServiceProvider();
	}

	private sealed class Probe
	{
		public ManualResetEventSlim Child1Entered { get; } = new();
		public ManualResetEventSlim Child1Release { get; } = new();
		public ManualResetEventSlim Child2Seen { get; } = new();
		public Task? Leftover { get; set; }
		public IMessageContext? ContextA { get; set; }
		public IMessageContext? ContextB { get; set; }
		public IMessageContext? AmbientAfterFirstNestedDispatch { get; set; }
		public string? ParentMessageId { get; set; }
		public bool Child1WasRunningWhenAReturned { get; set; }
		public bool BWasHeldUntilChild2Ran { get; set; }
		public string? Child1Tenant { get; set; }
		public bool Child2Ran { get; set; }
		public string? Child2Tenant { get; set; }
		public string? Child2CausationId { get; set; }
	}

	private sealed record ParentA : IDispatchAction;

	private sealed record ParentB : IDispatchAction;

	private sealed record ParentLive : IDispatchAction;

	private sealed record Child1 : IDispatchAction;

	private sealed record Child2 : IDispatchAction;

	private sealed class ParentAHandler(IMessageContextAccessor accessor, IDispatcher dispatcher, Probe probe)
		: IActionHandler<ParentA>
	{
		public ValueTask HandleAsync(ParentA action, IMessageContext messageContext, CancellationToken cancellationToken)
		{
			var context = accessor.MessageContext!;
			context.GetOrCreateIdentityFeature().TenantId = "acme";
			probe.ContextA = context;

			// Work that outlives the handler. Both dispatches complete synchronously, so the flow never
			// suspends between them and keeps whatever ambient value the first dispatch left behind.
			probe.Leftover = Task.Run(async () =>
			{
				_ = await dispatcher.DispatchAsync(new Child1(), CancellationToken.None).ConfigureAwait(false);
				_ = await dispatcher.DispatchAsync(new Child2(), CancellationToken.None).ConfigureAwait(false);
			}, CancellationToken.None);

			// Stay alive until child1 is inside its handler, then return with child1 still running.
			probe.Child1WasRunningWhenAReturned = probe.Child1Entered.Wait(Limit, CancellationToken.None);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class ParentBHandler(IMessageContextAccessor accessor, Probe probe) : IActionHandler<ParentB>
	{
		public ValueTask HandleAsync(ParentB action, IMessageContext messageContext, CancellationToken cancellationToken)
		{
			var context = accessor.MessageContext!;
			context.GetOrCreateIdentityFeature().TenantId = "globex";
			probe.ContextB = context;

			// Let child1 return, and stay in flight until child2 has run.
			probe.Child1Release.Set();
			probe.BWasHeldUntilChild2Ran = probe.Child2Seen.Wait(Limit, CancellationToken.None);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class ParentLiveHandler(IMessageContextAccessor accessor, IDispatcher dispatcher, Probe probe)
		: IActionHandler<ParentLive>
	{
		public async ValueTask HandleAsync(ParentLive action, IMessageContext context, CancellationToken cancellationToken)
		{
			var ambient = accessor.MessageContext!;
			ambient.GetOrCreateIdentityFeature().TenantId = "acme";
			probe.ContextA = ambient;
			probe.ParentMessageId = ambient.MessageId;

			_ = await dispatcher.DispatchAsync(new Child1(), cancellationToken).ConfigureAwait(false);
			probe.AmbientAfterFirstNestedDispatch = accessor.MessageContext;
			_ = await dispatcher.DispatchAsync(new Child2(), cancellationToken).ConfigureAwait(false);
		}
	}

	private sealed class Child1Handler(IMessageContextAccessor accessor, Probe probe) : IActionHandler<Child1>
	{
		public ValueTask HandleAsync(Child1 action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Child1Tenant = accessor.MessageContext?.GetTenantId();
			probe.Child1Entered.Set();
			_ = probe.Child1Release.Wait(Limit, CancellationToken.None);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class Child2Handler(IMessageContextAccessor accessor, Probe probe) : IActionHandler<Child2>
	{
		public ValueTask HandleAsync(Child2 action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Child2Tenant = accessor.MessageContext?.GetTenantId();
			probe.Child2CausationId = accessor.MessageContext?.CausationId;
			probe.Child2Ran = true;
			probe.Child2Seen.Set();
			return ValueTask.CompletedTask;
		}
	}
}
