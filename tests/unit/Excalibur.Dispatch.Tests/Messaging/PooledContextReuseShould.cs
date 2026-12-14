// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// A pooled root context is reset and handed to the next message when its dispatch returns, while a
/// continuation the handler started can still read it through the ambient holder. The interleaving: handler
/// A (tenant acme) starts work that outlives it; A returns; B (tenant globex) rents the same instance; the
/// leftover work dispatches a nested message. That nested dispatch must not run as globex.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Collection("PooledContextReuse")]
public sealed class PooledContextReuseShould
{
	public PooledContextReuseShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<ParentA, ParentAHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<ParentB, ParentBHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<ParentInline, ParentInlineHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Child, ChildHandler>();
	}

	[Fact]
	public async Task Not_hand_a_continuation_that_outlived_its_message_the_next_messages_tenant()
	{
		var probe = new ReuseProbe();
		await using var provider = BuildProvider(probe);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		// Both parents complete synchronously on this thread, so B rents the instance A returned.
		_ = await dispatcher.DispatchAsync(new ParentA(), CancellationToken.None);
		_ = await dispatcher.DispatchAsync(new ParentB(), CancellationToken.None);
		await probe.Leftover!.WaitAsync(TimeSpan.FromSeconds(10));

		// Precondition: the pool really did recycle A's context into B. Without it the arm proves nothing.
		probe.ContextB.ShouldBeSameAs(probe.ContextA);

		probe.LeftoverChildRan.ShouldBeTrue("the leftover child never ran, so no tenant was observed");
		probe.LeftoverChildTenant.ShouldNotBe("globex");
	}

	[Fact]
	public async Task Still_hand_a_nested_dispatch_inside_the_handler_its_parents_tenant()
	{
		// Liveness: while the parent is still being dispatched, a nested dispatch is its child.
		var probe = new ReuseProbe();
		await using var provider = BuildProvider(probe);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		_ = await dispatcher.DispatchAsync(new ParentInline(), CancellationToken.None);

		probe.InlineChildTenant.ShouldBe("acme");
	}

	private static ServiceProvider BuildProvider(ReuseProbe probe)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(configure: null);
		_ = services.AddMessageContextAccessor();
		_ = services.AddSingleton(probe);
		_ = services.AddTransient<ParentAHandler>();
		_ = services.AddTransient<ParentBHandler>();
		_ = services.AddTransient<ParentInlineHandler>();
		_ = services.AddTransient<ChildHandler>();
		_ = services.AddTransient<IActionHandler<ParentA>, ParentAHandler>();
		_ = services.AddTransient<IActionHandler<ParentB>, ParentBHandler>();
		_ = services.AddTransient<IActionHandler<ParentInline>, ParentInlineHandler>();
		_ = services.AddTransient<IActionHandler<Child>, ChildHandler>();
		return services.BuildServiceProvider();
	}

	private sealed class ReuseProbe
	{
		public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public ManualResetEventSlim ChildSeen { get; } = new();
		public Task? Leftover { get; set; }
		public IMessageContext? ContextA { get; set; }
		public IMessageContext? ContextB { get; set; }
		public string? LeftoverChildTenant { get; set; }
		public bool LeftoverChildRan { get; set; }
		public string? InlineChildTenant { get; set; }
		public bool Inline { get; set; }
	}

	private sealed record ParentA : IDispatchAction;

	private sealed record ParentB : IDispatchAction;

	private sealed record ParentInline : IDispatchAction;

	private sealed record Child : IDispatchAction;

	private sealed class ParentAHandler(IMessageContextAccessor accessor, IDispatcher dispatcher, ReuseProbe probe)
		: IActionHandler<ParentA>
	{
		public ValueTask HandleAsync(ParentA action, IMessageContext messageContext, CancellationToken cancellationToken)
		{
			var context = accessor.MessageContext!;
			context.GetOrCreateIdentityFeature().TenantId = "acme";
			probe.ContextA = context;

			// Work that outlives the handler: it captures the ambient context now and dispatches later.
			probe.Leftover = Task.Run(async () =>
			{
				await probe.Gate.Task.ConfigureAwait(false);
				_ = await dispatcher.DispatchAsync(new Child(), CancellationToken.None).ConfigureAwait(false);
			}, CancellationToken.None);

			return ValueTask.CompletedTask;
		}
	}

	private sealed class ParentBHandler(IMessageContextAccessor accessor, ReuseProbe probe) : IActionHandler<ParentB>
	{
		public ValueTask HandleAsync(ParentB action, IMessageContext messageContext, CancellationToken cancellationToken)
		{
			var context = accessor.MessageContext!;
			context.GetOrCreateIdentityFeature().TenantId = "globex";
			probe.ContextB = context;

			// Hold B in flight while A's leftover work dispatches, so the recycled instance is B's live context.
			probe.Gate.SetResult();
			_ = probe.ChildSeen.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class ParentInlineHandler(IMessageContextAccessor accessor, IDispatcher dispatcher, ReuseProbe probe)
		: IActionHandler<ParentInline>
	{
		public async ValueTask HandleAsync(ParentInline action, IMessageContext context, CancellationToken cancellationToken)
		{
			accessor.MessageContext!.GetOrCreateIdentityFeature().TenantId = "acme";
			probe.Inline = true;
			_ = await dispatcher.DispatchAsync(new Child(), cancellationToken).ConfigureAwait(false);
		}
	}

	private sealed class ChildHandler(IMessageContextAccessor accessor, ReuseProbe probe) : IActionHandler<Child>
	{
		public ValueTask HandleAsync(Child action, IMessageContext context, CancellationToken cancellationToken)
		{
			var tenant = accessor.MessageContext?.GetTenantId();
			if (probe.Inline)
			{
				probe.InlineChildTenant = tenant;
			}
			else
			{
				probe.LeftoverChildTenant = tenant;
				probe.LeftoverChildRan = true;
				probe.ChildSeen.Set();
			}

			return ValueTask.CompletedTask;
		}
	}
}
