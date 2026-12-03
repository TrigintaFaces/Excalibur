// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// Guards that an event-sourcing composition always resolves an <see cref="ITenantContext" />.
/// </summary>
/// <remarks>
/// <para>
/// The repository factories take <see cref="ITenantContext" /> as an OPTIONAL constructor dependency and
/// resolve it with <c>GetService</c>, so a null is not rejected. A null is not a benign default here: the
/// repository resolves one tenant partition when a context is present and a DIFFERENT one when it is
/// absent, so rows written in either state are invisible in the other. Nothing throws on the write or on
/// the read, which makes it the silent class rather than the loud one.
/// </para>
/// <para>
/// A host that called <c>AddEventSourcing</c> and registered no tenant context reached that state through
/// the ordinary dependency-injection path, with no direct construction of the repository at all. The
/// The builder calls <c>AddDefaultTenantContext()</c> so resolution always succeeds, matching
/// what <c>AddOutbox</c> and <c>AddInbox</c> already do.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class EventSourcingTenantContextResolutionShould
{
	[Fact]
	public void ResolveATenantContextWhenTheHostRegisteredNone()
	{
		// SAFETY ARM. This is the composition that produced the partition split: event sourcing
		// registered, no tenant context supplied by the consumer. The repository factories resolve
		// ITenantContext with GetService, so a null was accepted and the repository then addressed a
		// different tenant partition than the same repository built with a context -- rows written in
		// either state invisible in the other, with no error on the write or the read.
		//
		// RED-proven: removing Services.AddDefaultTenantContext() from the builder constructor fails this
		// arm and leaves the liveness arm below passing.
		var services = new ServiceCollection();

		_ = new ExcaliburEventSourcingBuilder(services);

		using var provider = services.BuildServiceProvider();

		provider.GetService<ITenantContext>().ShouldNotBeNull(
			"an event-sourcing composition must always resolve an ITenantContext. A null one makes the "
			+ "repository address a different tenant partition than the same repository built with one.");
	}

	[Fact]
	public void PreferTheConsumersOwnTenantContextOverTheFrameworkDefault()
	{
		// LIVENESS ARM, and the one that keeps the safety arm honest. Guaranteeing resolution must not
		// mean overriding a consumer who supplied their own context -- that would be a worse defect than
		// the null, because it would silently retarget a correctly-configured multi-tenant host. The
		// registration is TryAdd-based, so the consumer's wins.
		var services = new ServiceCollection();
		var supplied = new StubTenantContext();
		services.AddSingleton<ITenantContext>(supplied);

		_ = new ExcaliburEventSourcingBuilder(services);

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<ITenantContext>().ShouldBeSameAs(supplied,
			"the consumer's own ITenantContext must survive; the framework default is a fallback for a "
			+ "host that registered none, never a replacement for one that did.");
	}

	private sealed class StubTenantContext : ITenantContext
	{
		public string? TenantId => "stub-tenant";

		public bool HasTenant => true;
	}
}
