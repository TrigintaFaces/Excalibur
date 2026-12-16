// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// Two concurrent dispatches must never observe each other's per-message state, whichever promotion path
/// could have shared the handler: the descriptor rewrite inside <c>AddDispatch</c> (handler registered
/// before it) or the runtime substitution during dispatch (handler registered after it).
/// </summary>
/// <remarks>
/// Each handler writes the dispatch's tenant into its own state, waits until BOTH dispatches have done so,
/// and then reads its state back. A shared instance reads the other dispatch's tenant. The rendezvous is what
/// makes the interleaving certain rather than lucky: without it, two dispatches could run back to back and a
/// shared instance would pass.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class PromotionNeverSharesPerMessageStateShould
{
	public enum Shape
	{
		BaseClassProperty,
		ReadonlyList,
	}

	private sealed record TenantAction(string Tenant) : IDispatchAction;

	private abstract class TenantHandlerBase
	{
		public string? Tenant { get; set; }
	}

	/// <summary>The state lives on the base class, as a private backing field the derived type cannot see.</summary>
	private sealed class BaseClassStateHandler : TenantHandlerBase, IActionHandler<TenantAction>
	{
		public async ValueTask HandleAsync(TenantAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			Tenant = action.Tenant;
			await Rendezvous.ArriveAsync().ConfigureAwait(false);
			Probe.Record(this, action.Tenant, Tenant);
		}
	}

	/// <summary>The state is a mutable collection behind a readonly reference.</summary>
	private sealed class ReadonlyListStateHandler : IActionHandler<TenantAction>
	{
		private readonly List<string> _tenants = [];

		public async ValueTask HandleAsync(TenantAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			lock (_tenants)
			{
				_tenants.Add(action.Tenant);
			}

			await Rendezvous.ArriveAsync().ConfigureAwait(false);

			lock (_tenants)
			{
				Probe.Record(this, action.Tenant, string.Join(",", _tenants));
			}
		}
	}

	/// <summary>No state at all: the one shape promotion exists for.</summary>
	private sealed class StatelessHandler : IActionHandler<TenantAction>
	{
		public async ValueTask HandleAsync(TenantAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			await Rendezvous.ArriveAsync().ConfigureAwait(false);
			Probe.Record(this, action.Tenant, action.Tenant);
		}
	}

	// ---- SAFETY: promotion explicitly enabled, through both paths. ----

	[Theory]
	[InlineData(Shape.BaseClassProperty, true)]
	[InlineData(Shape.BaseClassProperty, false)]
	[InlineData(Shape.ReadonlyList, true)]
	[InlineData(Shape.ReadonlyList, false)]
	public async Task NeverShareStateBetweenConcurrentDispatchesWhenPromotionIsEnabled(Shape shape, bool registerBeforeAddDispatch)
	{
		var seen = shape == Shape.BaseClassProperty
			? await DispatchConcurrentlyAsync<BaseClassStateHandler>(promote: true, registerBeforeAddDispatch)
			: await DispatchConcurrentlyAsync<ReadonlyListStateHandler>(promote: true, registerBeforeAddDispatch);

		AssertIsolated(seen, $"{shape}, promotion enabled, registered {(registerBeforeAddDispatch ? "before" : "after")} AddDispatch");
	}

	// ---- SAFETY: the default composition, with no option named at all. ----

	[Theory]
	[InlineData(Shape.BaseClassProperty, true)]
	[InlineData(Shape.BaseClassProperty, false)]
	[InlineData(Shape.ReadonlyList, true)]
	[InlineData(Shape.ReadonlyList, false)]
	public async Task NeverShareStateBetweenConcurrentDispatchesByDefault(Shape shape, bool registerBeforeAddDispatch)
	{
		var seen = shape == Shape.BaseClassProperty
			? await DispatchConcurrentlyAsync<BaseClassStateHandler>(promote: null, registerBeforeAddDispatch)
			: await DispatchConcurrentlyAsync<ReadonlyListStateHandler>(promote: null, registerBeforeAddDispatch);

		AssertIsolated(seen, $"{shape}, default composition, registered {(registerBeforeAddDispatch ? "before" : "after")} AddDispatch");
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task GiveATransientHandlerTheLifetimeItWasRegisteredWithByDefault(bool registerBeforeAddDispatch)
	{
		// The default honours the registration as Microsoft dependency injection defines it: Transient is a
		// new instance per resolution. Sharing is something a consumer opts into, not something done to them.
		var seen = await DispatchConcurrentlyAsync<StatelessHandler>(promote: null, registerBeforeAddDispatch);

		seen[1].Handler.ShouldNotBeSameAs(
			seen[0].Handler,
			"a Transient handler was shared between two dispatches with no option set, so the default changed "
			+ "the lifetime the consumer registered");
	}

	// ---- LIVENESS: every arm above is satisfied by never promoting anything. ----

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StillShareAStatelessHandlerWhenPromotionIsEnabled(bool registerBeforeAddDispatch)
	{
		var seen = await DispatchConcurrentlyAsync<StatelessHandler>(promote: true, registerBeforeAddDispatch);

		seen[1].Handler.ShouldBeSameAs(
			seen[0].Handler,
			"a stateless Transient handler was activated twice with promotion enabled, so the stricter state "
			+ "rule switched the optimisation off instead of narrowing it");
	}

	// ---- Helpers. ----

	private static void AssertIsolated(IReadOnlyList<Probe.Observation> seen, string arm)
	{
		seen[1].Handler.ShouldNotBeSameAs(
			seen[0].Handler,
			$"two concurrent dispatches ran on ONE handler instance ({arm}); the handler holds per-message state");

		foreach (var observation in seen)
		{
			observation.Observed.ShouldBe(
				observation.Expected,
				$"the dispatch for tenant '{observation.Expected}' read '{observation.Observed}' back from its "
				+ $"handler ({arm}): another dispatch's state leaked into it");
		}
	}

	private static async Task<IReadOnlyList<Probe.Observation>> DispatchConcurrentlyAsync<THandler>(
		bool? promote,
		bool registerBeforeAddDispatch)
		where THandler : class, IActionHandler<TenantAction>
	{
		Probe.Reset();
		Rendezvous.Reset(participants: 2);

		IServiceCollection services = new ServiceCollection();
		_ = services.AddLogging();

		if (registerBeforeAddDispatch)
		{
			Register<THandler>(services);
		}

		_ = promote is { } value
			? services.AddDispatch(dispatch => dispatch.WithOptions(options =>
				options.CrossCutting.Performance.AutoPromoteStatelessHandlersToSingleton = value))
			: services.AddDispatch(static _ => { });

		if (!registerBeforeAddDispatch)
		{
			Register<THandler>(services);
		}

		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var first = dispatcher.DispatchAsync(new TenantAction("tenant-a"), CancellationToken.None);
		var second = dispatcher.DispatchAsync(new TenantAction("tenant-b"), CancellationToken.None);
		var results = await Task.WhenAll(first.AsTask(), second.AsTask());

		foreach (var result in results)
		{
			result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		}

		var seen = Probe.Captured;
		seen.Count.ShouldBe(2, "both dispatches must reach the handler for instance identity to mean anything");
		return seen;
	}

	private static void Register<THandler>(IServiceCollection services)
		where THandler : class, IActionHandler<TenantAction>
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<TenantAction, THandler>();
		_ = services.AddTransient<THandler>();
		_ = services.AddTransient<IActionHandler<TenantAction>, THandler>();
	}

	/// <summary>Releases every participant once all of them have arrived.</summary>
	private static class Rendezvous
	{
		private static TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private static int _participants;
		private static int _arrived;

		public static void Reset(int participants)
		{
			_released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_participants = participants;
			_arrived = 0;
		}

		public static Task ArriveAsync()
		{
			if (Interlocked.Increment(ref _arrived) >= _participants)
			{
				_ = _released.TrySetResult();
			}

			// Bounded: if dispatch ever serialised the two handlers, this fails loudly instead of hanging.
			return _released.Task.WaitAsync(TimeSpan.FromSeconds(10));
		}
	}

	/// <summary>Static because the stateless handler cannot hold a recorder without becoming stateful.</summary>
	private static class Probe
	{
		private static readonly List<Observation> Seen = [];

		public static void Reset()
		{
			lock (Seen)
			{
				Seen.Clear();
			}
		}

		public static void Record(object handler, string expected, string? observed)
		{
			lock (Seen)
			{
				Seen.Add(new Observation(handler, expected, observed));
			}
		}

		public static IReadOnlyList<Observation> Captured
		{
			get
			{
				lock (Seen)
				{
					return [.. Seen];
				}
			}
		}

		public sealed record Observation(object Handler, string Expected, string? Observed);
	}
}
