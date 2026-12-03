// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// A lifetime the consumer names for a handler is the lifetime the dispatch path observes, whatever order
/// registration happened in.
/// </summary>
/// <remarks>
/// <para>
/// Two registrations claim the same concrete handler type. <c>AddDispatch()</c>'s assembly scan registers
/// every handler it discovers so the activator can resolve them, and it has to: a consumer who never names a
/// handler explicitly still needs it resolvable. <c>AddActionHandler</c> registers the handler the consumer
/// named, at the lifetime they named.
/// </para>
/// <para>
/// Both used <c>TryAdd</c>, which yields to whatever is already there — so whichever ran first won. Run the
/// scan first, which is the documented order, and the consumer's explicit lifetime was silently discarded.
/// It survived only on the INTERFACE descriptor while the dispatch path reads the CONCRETE one, so the
/// container's answer to the only question that matters contradicted what the consumer asked for, and
/// nothing reported it.
/// </para>
/// <para>
/// THE DISCRIMINATOR IS PROVENANCE, NOT EXPLICITNESS. An earlier ruling of mine said "an explicit lifetime
/// replaces the existing registration", and a review found the client that breaks: a consumer who registers
/// a handler INSTANCE and then calls with an explicit lifetime would have had their configured object
/// discarded and replaced by type activation. <c>TryAdd</c> is the right primitive; the defect was that the
/// framework's own scan registration was indistinguishable from a consumer's. So the scan marks its own, and
/// only its own is ever displaced.
/// </para>
/// <para>
/// ASSERT THE CONCRETE DESCRIPTOR, NEVER THE INTERFACE ONE. The interface descriptor already reports the
/// requested lifetime against the live defect, so an arm reading it passes either way.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class AnExplicitHandlerLifetimeIsHonouredShould
{
	[Fact]
	public void HonourAnExplicitLifetimeWhenTheScanRegisteredTheHandlerFirst()
	{
		// The documented order, and the one that used to lose.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ProbeHandler>(ServiceLifetime.Singleton);

		ConcreteLifetimeOf<ProbeHandler>(services).ShouldBe(
			ServiceLifetime.Singleton,
			"the lifetime the dispatch path observes must be the one the consumer named");
	}

	[Fact]
	public void HonourAnExplicitLifetimeWhenTheHandlerWasRegisteredBeforeTheScan()
	{
		// The same outcome from the other order. Order-independence IS the contract -- the defect's whole
		// signature was that the result depended on which call came first.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddActionHandler<Probe, int, ProbeHandler>(ServiceLifetime.Singleton);
		_ = services.AddDispatch();

		ConcreteLifetimeOf<ProbeHandler>(services).ShouldBe(ServiceLifetime.Singleton);
	}

	[Fact]
	public void LeaveAConsumersOwnRegistrationAlone()
	{
		// NON-INTERFERENCE, and the arm that keeps the fix from overreaching: only the framework's own scan
		// registration may be displaced. A consumer who registered the handler themselves keeps it, even
		// when they go on to name a lifetime -- which is exactly the shape a review found my first ruling
		// would have broken.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(new ProbeHandler());
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ProbeHandler>(ServiceLifetime.Transient);

		using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<ProbeHandler>()
			.ShouldBeSameAs(
				provider.GetRequiredService<ProbeHandler>(),
				"a consumer's own instance registration must survive a later explicit lifetime");
	}

	[Fact]
	public void StillResolveAHandlerTheConsumerNeverNamed()
	{
		// LIVENESS. The scan must keep registering: a fix that stopped it would make every arm above pass
		// while breaking the consumer who relies on discovery and names nothing.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();

		using var provider = services.BuildServiceProvider();
		provider.GetService<UnnamedHandler>().ShouldNotBeNull(
			"a handler discovered by the scan must remain resolvable without an explicit registration");
	}

	private static ServiceLifetime ConcreteLifetimeOf<THandler>(IServiceCollection services)
	{
		var concrete = services.Where(descriptor => descriptor.ServiceType == typeof(THandler)).ToList();
		concrete.ShouldNotBeEmpty($"{typeof(THandler).Name} must be registered as its own service type");
		return concrete[^1].Lifetime;
	}

	internal sealed class Probe(int value) : IDispatchAction<int>
	{
		internal int Value { get; } = value;
	}

	internal sealed class ProbeHandler : IActionHandler<Probe, int>
	{
		public ValueTask<int> HandleAsync(Probe action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value * 2);
	}

	internal sealed class Unnamed(int value) : IDispatchAction<int>
	{
		internal int Value { get; } = value;
	}

	internal sealed class UnnamedHandler : IActionHandler<Unnamed, int>
	{
		public ValueTask<int> HandleAsync(Unnamed action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value);
	}
}
