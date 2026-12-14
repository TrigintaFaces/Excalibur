// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// Requires that every composition registering an inline projection names exactly one bearer of the
/// cursor obligation, and that the bearer is decided from what the composition root registered.
/// </summary>
/// <remarks>
/// <para>
/// Two hosts that register the same inline projections both advance the same projection rows. That is
/// SAFE — the positioned compare-and-set admits one fold per position — but it is wasted work and it
/// produces a contention signal an operator must interpret. A deployment that means one host to poll
/// needs a way to say so, and the way it says so is which host-level method it called.
/// </para>
/// <para>
/// <b>The three arms below are a partition, not a sample, and the third is the one that matters most.</b>
/// "Neither method called" is a published composition — the inline quick start states in prose that
/// neither entry point is required — so it must keep its cursor. An earlier draft of this feature
/// removed the cursor from the registration entirely and would have frozen exactly those consumers'
/// read models with no error anywhere. The arm exists so that cannot be reintroduced quietly.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class InlineProjectionCursorBearerShould
{
	// THE OPT-OUT. A host that registered the pull processor and no background cursor has said it
	// drives projections itself, so its inline cursor stands down and stops competing.
	[Fact]
	public void StandDownWhenTheHostRegisteredOnlyThePullProcessor()
	{
		using var provider = Compose(enableBackground: false, addPullProcessor: true);

		ProjectionCursorBearer.ShouldStandDown(provider).ShouldBeTrue();
	}

	// LIVENESS 1. Enabling background processing must keep the cursor, or the opt-in silently opts out.
	// EnableProjectionProcessing routes through AddProjectionProcessor, so this host carries BOTH
	// markers -- which is precisely why the decision is a conjunction and not a single flag.
	[Fact]
	public void RunWhenTheHostEnabledBackgroundProcessing()
	{
		using var provider = Compose(enableBackground: true, addPullProcessor: false);

		provider.GetService<PullProjectionProcessorRegistered>().ShouldNotBeNull(
			"EnableProjectionProcessing routes through AddProjectionProcessor, so the pull marker is "
			+ "present here too; if that ever stops being true this arm is no longer testing the "
			+ "conjunction it was written for");
		ProjectionCursorBearer.ShouldStandDown(provider).ShouldBeFalse();
	}

	// LIVENESS 2, AND THE REGRESSION THIS FEATURE MUST NOT CAUSE. The published inline quick start calls
	// neither method. That consumer has chosen nothing, so nothing may be taken away: the cursor runs,
	// exactly as it does today. Without this arm, "stand down whenever no background cursor was
	// registered" looks correct and silently freezes every default inline deployment.
	[Fact]
	public void RunWhenTheHostCalledNeitherEntryPoint()
	{
		using var provider = Compose(enableBackground: false, addPullProcessor: false);

		ProjectionCursorBearer.ShouldStandDown(provider).ShouldBeFalse();
	}

	// THE WIRING HALF. The three arms above test the DECISION; this tests that the hosted service
	// actually consults it. Without this, ShouldStandDown could be correct and called by nobody --
	// the advertised-but-unwired shape, pointed at a decision instead of a feature.
	//
	// The discriminator is behavioural and needs no mock: the coordinator resolves
	// IEventNotificationBroker with GetRequiredService on its way to building a host, and this
	// container has none. A cursor that RUNS therefore throws; one that STANDS DOWN returns without
	// touching the provider. So the two states are told apart by what the real code does, not by
	// inspecting a flag.
	[Fact]
	public async Task ConsultTheBearerDecisionRatherThanStartingUnconditionally()
	{
		// AWAIT USING, and it is a real property of the subject rather than test hygiene: resolving
		// InlineProjectionCoordinator makes the container async-dispose-only, so a synchronous Dispose
		// throws naming the type. Anything that builds this composition itself inherits that.
		await using var standDown = Compose(enableBackground: false, addPullProcessor: true);
		await using var runs = Compose(enableBackground: false, addPullProcessor: false);

		await Should.NotThrowAsync(
			() => Service(standDown).StartAsync(CancellationToken.None));

		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => Service(runs).StartAsync(CancellationToken.None));
	}

	private static InlineProjectionHostedService Service(IServiceProvider provider) =>
		new(provider.GetRequiredService<InlineProjectionCoordinator>(), provider);

	/// <summary>
	/// Composes a container through the REAL registration entry points, never by placing the markers
	/// by hand.
	/// </summary>
	/// <remarks>
	/// Hand-registering a marker would assert that <see cref="ProjectionCursorBearer"/> reads two
	/// service types, which nobody doubts. What is actually under test is that
	/// <c>EnableProjectionProcessing</c> and <c>AddProjectionProcessor</c> EMIT them — the property that
	/// makes a marker impossible to hold without the wiring it attests.
	/// </remarks>
	private static ServiceProvider Compose(bool enableBackground, bool addPullProcessor)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		// What AddProjection<T>(p => p.Inline()) wires, reached through its own registration method so
		// the coordinator and its hosted service come from production code.
		InlineProjectionCoordinator.Register(services);

		var builder = A.Fake<IEventSourcingBuilder>();
		A.CallTo(() => builder.Services).Returns(services);

		if (enableBackground)
		{
			_ = builder.EnableProjectionProcessing(opts => opts.SubscriptionScope = "unit-test");
		}

		if (addPullProcessor)
		{
			_ = builder.AddProjectionProcessor(opts => opts.SubscriptionScope = "unit-test");
		}

		return services.BuildServiceProvider();
	}
}
