// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// Regression guard for bd-x6rg45: EventSourcing prerequisite validator must fail loud
/// at host start when the consumer calls <c>AddEventSourcing(...)</c> but omits a
/// concrete <see cref="IEventStore"/> provider, and must pass cleanly when a provider
/// is present.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventSourcingPrerequisiteValidatorShould
{
	[Fact]
	public async Task Throw_WhenIEventStoreIsMissing()
	{
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var validator = provider.GetServices<IHostedService>()
			.OfType<EventSourcingPrerequisiteValidator>()
			.SingleOrDefault();
		validator.ShouldNotBeNull(
			"AddEventSourcing(...) must register EventSourcingPrerequisiteValidator as an IHostedService.");

		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => validator!.StartAsync(CancellationToken.None));
		ex.Message.ShouldContain("IEventStore", Case.Sensitive);
		ex.Message.ShouldContain("AddEventSourcing", Case.Sensitive);
	}

	[Fact]
	public async Task Succeed_WhenKeyedIEventStoreIsRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());
		services.AddKeyedSingleton<IEventStore>("default", (_, _) => A.Fake<IEventStore>());

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var validator = provider.GetServices<IHostedService>()
			.OfType<EventSourcingPrerequisiteValidator>()
			.Single();

		await validator.StartAsync(CancellationToken.None);
	}

	[Fact]
	public async Task ResolveNonKeyedIEventStore_WhenKeyedDefaultIsRegistered()
	{
		// The non-keyed IEventStore convenience alias forwards to keyed "default",
		// so consumers can inject IEventStore directly without [FromKeyedServices].
		var fakeStore = A.Fake<IEventStore>();
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());
		services.AddKeyedSingleton<IEventStore>("default", (_, _) => fakeStore);

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var resolved = provider.GetService<IEventStore>();

		resolved.ShouldNotBeNull("Non-keyed IEventStore alias should forward to keyed 'default'.");
		resolved.ShouldBeSameAs(fakeStore);
	}

	[Fact]
	public async Task ResolveNonKeyedISnapshotStore_WhenKeyedDefaultIsRegistered()
	{
		// The non-keyed ISnapshotStore convenience alias forwards to keyed "default",
		// so consumers can inject ISnapshotStore directly without [FromKeyedServices].
		var fakeStore = A.Fake<ISnapshotStore>();
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());
		services.AddKeyedSingleton<ISnapshotStore>("default", (_, _) => fakeStore);

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var resolved = provider.GetService<ISnapshotStore>();

		resolved.ShouldNotBeNull("Non-keyed ISnapshotStore alias should forward to keyed 'default'.");
		resolved.ShouldBeSameAs(fakeStore);
	}

	[Fact]
	public void Register_Once_EvenWhenAddEventSourcingCalledTwice()
	{
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());
		_ = services.AddExcalibur(x => x.AddEventSourcing());

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var count = provider.GetServices<IHostedService>()
			.OfType<EventSourcingPrerequisiteValidator>()
			.Count();

		count.ShouldBe(1);
	}

	/// <summary>
	/// SAFETY: two event-store providers in one container are REFUSED, naming both.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Presence of a reader could not provide this arm.</b> Every provider registers
	/// <c>IGlobalStreamQuery</c> with <c>TryAdd</c>, so the first registration wins and every later one is
	/// a silent no-op. Two validators on this seam asked whether a reader is registered -- which a
	/// displacement satisfies: there IS one, it is simply the wrong one.
	/// </para>
	/// <para>
	/// <b>Why it belongs on THIS validator.</b> The defect is a provider-COUNT problem and is independent
	/// of projection mode. My first placement was the inline projection validator, which only runs for
	/// inline hosts -- so every host using async projections would have kept the defect. This validator is
	/// registered by AddExcaliburEventSourcing, which is the only placement reaching every host.
	/// </para>
	/// <para>
	/// <b>Why it is catastrophic rather than merely wrong.</b> If the surviving reader is the in-memory one
	/// while events go to a relational store it reads an empty stream: nothing is processed, the lag read
	/// model computes head zero with no checkpoints and truthfully reports a measured lag of nothing, and a
	/// dashboard renders that as all-clear. Silence, not severity.
	/// </para>
	/// </remarks>
	[Fact]
	public void Refuse_WhenTwoEventStoreProvidersAreRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());
		services.AddKeyedSingleton<IEventStore>("default", (_, _) => A.Fake<IEventStore>());
		_ = services.DeclareGlobalStreamReader("UseSqlServer");
		_ = services.DeclareGlobalStreamReader("UseInMemory");

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var validator = provider.GetServices<IHostedService>()
			.OfType<EventSourcingPrerequisiteValidator>()
			.Single();

		var error = Should.Throw<InvalidOperationException>(validator.Validate);

		error.Message.ShouldContain("More than one event-store provider");
		error.Message.ShouldContain(
			"UseSqlServer",
			customMessage: "the refusal must name the providers in the words the consumer wrote -- a message "
			+ "naming an internal type tells them nothing about their own registration code.");
		error.Message.ShouldContain("UseInMemory");
		error.Message.ShouldContain(
			"separate containers",
			customMessage: "and it must name the remedy for a consumer who genuinely wants two stores.");
	}

	/// <summary>
	/// LIVENESS: exactly one provider still starts.
	/// </summary>
	/// <remarks>
	/// Without this the arm above is satisfied by a check written as >= 1, which would refuse every
	/// correctly configured host in existence. Measured: that mutant reddens exactly this arm.
	/// </remarks>
	[Fact]
	public void Succeed_WhenExactlyOneEventStoreProviderIsRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddExcalibur(x => x.AddEventSourcing());
		services.AddKeyedSingleton<IEventStore>("default", (_, _) => A.Fake<IEventStore>());
		_ = services.DeclareGlobalStreamReader("UseSqlServer");

		using var provider = services.BuildServiceProvider(validateScopes: false);
		var validator = provider.GetServices<IHostedService>()
			.OfType<EventSourcingPrerequisiteValidator>()
			.Single();

		Should.NotThrow(validator.Validate);
	}

}