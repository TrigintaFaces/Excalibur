// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Messaging.Tests.Messaging.Configuration;

/// <summary>
/// Binds what <c>WithLightMode()</c> does, through a real container.
/// </summary>
/// <remarks>
/// <para>
/// The method is named for a capability and documented as "light mode with in-memory deduplication
/// only", and it used to turn the one component that deduplicates OFF — the inbox middleware returns
/// straight to the next delegate unless the inbox is operative, and it is the only middleware that
/// deduplicates, choosing in-memory versus store-backed purely by whether a store is registered. So a
/// host that called it got NO deduplication while its configuration said it had some, which is worse
/// than the feature being absent.
/// </para>
/// <para>
/// The arms observe the handler-side effect through a real <see cref="IDispatcher"/> resolved from a
/// real container, because registration presence is not the property: a container can resolve every
/// collaborator and still deduplicate nothing.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Inbox")]
public sealed class LightModeDeduplicatesShould
{
	/// <summary>
	/// SAFETY: a host that asks for light mode deduplicates a redelivery in memory.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Non-vacuity: remove the <c>.UseInbox()</c> call from <c>WithLightMode()</c> and this arm goes RED
	/// with a count of 2, while the control below stays green.
	/// </para>
	/// <para>
	/// <b>The mutation that does NOT work, recorded because it is the obvious one and it is false.</b>
	/// Setting <c>options.Inbox.Enabled = false</c> inside <c>WithLightMode()</c> leaves this arm GREEN.
	/// <c>UseInbox()</c> declares the stage operative through its own configuration callback, which is
	/// registered after this method's and therefore wins — so the flag is overwritten and the key
	/// behaviour is unchanged. The SEATING is what carries the property, not the flag, which is also why
	/// setting the flag alone did not fix the defect. This comment named the flag mutation until it was
	/// run and found not to redden anything.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task SuppressARedeliveryWhenTheHostCallsWithLightMode()
	{
		var admitted = await DispatchTwiceAsync(builder => builder.WithLightMode()).ConfigureAwait(false);

		admitted.ShouldBe(
			1,
			"WithLightMode() is documented as light mode with in-memory deduplication, so the second "
			+ "delivery of one message must not reach the handler.");
	}

	/// <summary>
	/// LIVENESS / CONTROL: a host that asked for no inbox at all is still not deduplicated.
	/// </summary>
	/// <remarks>
	/// This is the arm that stops the fix being "always deduplicate regardless of configuration". Without
	/// it, making the middleware unconditionally operative would satisfy the arm above.
	/// </remarks>
	[Fact]
	public async Task NotSuppressARedeliveryWhenTheHostAskedForNoInbox()
	{
		var admitted = await DispatchTwiceAsync(_ => { }).ConfigureAwait(false);

		admitted.ShouldBe(
			2,
			"a host that never asked for deduplication must not silently get it; otherwise the arm above "
			+ "is satisfied by a middleware that ignores configuration entirely.");
	}

	/// <summary>
	/// SAFETY: a concurrency knob does not decide the delivery guarantee.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>WithPerformanceOptimizations()</c> is about concurrency and its documentation says nothing about
	/// deduplication, yet its default branch used to set <c>Inbox.Enabled = false</c>. The later
	/// configuration callback wins, so the ORDER of two unrelated calls decided whether duplicates were
	/// suppressed, and a host that had asked for deduplication and then asked for performance tuning
	/// silently lost it.
	/// </para>
	/// <para>
	/// Non-vacuity: restore <c>options.Inbox.Enabled = false</c> to that method's else branch and this arm
	/// goes RED with a count of 2.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task NotLoseDeduplicationWhenTheHostAlsoAsksForPerformanceOptimizations()
	{
		var admitted = await DispatchTwiceAsync(builder =>
			builder.WithLightMode().WithPerformanceOptimizations()).ConfigureAwait(false);

		admitted.ShouldBe(
			1,
			"tuning concurrency must not switch off a guarantee the host asked for in a separate call.");
	}

	/// <summary>
	/// LIVENESS: asking for light mode does not make the host refuse to start.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The startup guard refuses a host whose inbox is operative with no <c>IInboxStore</c> registered,
	/// on the reasoning that nothing would persist delivery state. That reasoning is right for a host
	/// that asked for the DURABLE inbox and wrong for one that asked for light mode, and the two were
	/// expressed by the same flag — so making light mode work and letting the host start are one change,
	/// not two.
	/// </para>
	/// <para>
	/// Non-vacuity: let the guard key on the operative flag alone and this arm goes RED, because a
	/// light-mode host registers no store by definition.
	/// </para>
	/// </remarks>
	[Fact]
	public void StartAHostThatAskedForLightModeWithNoStore()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(builder => builder.WithLightMode());

		using var provider = services.BuildServiceProvider();

		Should.NotThrow(() => provider.ValidateStartupGates());
	}

	// Dispatches ONE message twice through a real container and returns how many of the two dispatches
	// were admitted past the inbox stage. The counter sits at a LATER stage than the inbox's
	// PreProcessing, so a suppressed duplicate never reaches it -- the inbox returns its duplicate result
	// without invoking the next delegate.
	private static async Task<int> DispatchTwiceAsync(Action<IDispatchBuilder> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<AdmissionCounter>();
		_ = services.AddDispatch(builder =>
		{
			configure(builder);
			_ = builder.UseMiddleware<CountingMiddleware>();
		});

		await using var provider = services.BuildServiceProvider();

		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var counter = provider.GetRequiredService<AdmissionCounter>();

		// ONE message, so one identity: a DomainEvent's EventId is part of its payload and is therefore
		// identical on every delivery, which is what makes the second dispatch a redelivery rather than a
		// different message.
		var message = new LightModeProbe();

		for (var delivery = 0; delivery < 2; delivery++)
		{
			_ = await dispatcher
				.DispatchAsync(message, DispatchContextInitializer.CreateDefaultContext(provider), CancellationToken.None)
				.ConfigureAwait(false);
		}

		return counter.Admitted;
	}

	private sealed class AdmissionCounter
	{
		private int _admitted;

		internal int Admitted => Volatile.Read(ref _admitted);

		internal void Record() => _ = Interlocked.Increment(ref _admitted);
	}

	private sealed class CountingMiddleware(AdmissionCounter counter) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Validation;

		public MessageKinds ApplicableMessageKinds => MessageKinds.All;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			counter.Record();
			return nextDelegate(message, context, cancellationToken);
		}
	}

	[MessageName("zz.probe.light-mode")]
	private sealed record LightModeProbe : DomainEvent;
}
