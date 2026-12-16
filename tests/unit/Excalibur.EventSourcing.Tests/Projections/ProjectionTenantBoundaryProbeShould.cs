// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Oracle;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Sqlite;
using Excalibur.EventSourcing.SqlServer;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// The tenant-boundary capability probe answers; it never raises. Every relational provider gives the
/// same answer to the same input.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a consumer-shaped tenant context, and why that is the whole arm.</b> Neither shipped context
/// can construct the failing state — one returns a fixed default identifier and the other returns the
/// explicit untenanted sentinel, so on both the probe has a tenant to name and answers happily whichever
/// way the code behaves. An arm built on either cannot fail. <c>ITenantContext</c> declares a null
/// identifier legal, so a consumer implementing the documented contract is the only thing that reaches
/// this, and the fixture below implements that interface directly to supply it.
/// </para>
/// <para>
/// <b>What was wrong.</b> The capability contract permits one exception and names a null return as the
/// way to decline a capability. All four providers raised instead: two built the boundary eagerly inside
/// the lookup, and two declared the capability on the class and handed back themselves, so the raise
/// surfaced one frame later when the caller read the property. Either way the caller never got to
/// decide, and its own diagnostic — which names the contract a store must implement — was unreachable
/// code.
/// </para>
/// <para>
/// <b>No store here touches its database.</b> Each is constructed against an unreachable connection
/// string and only its capability lookup is exercised; connections are opened lazily and no arm opens
/// one.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionTenantBoundaryProbeShould
{
	/// <summary>Every relational projection store, by the name its failure message should carry.</summary>
	public static TheoryData<string> Providers() => new("SqlServer", "Postgres", "Oracle", "Sqlite");

	/// <summary>
	/// SAFETY. A store that cannot name a tenant declines the capability instead of raising.
	/// </summary>
	/// <param name="provider">The provider under test.</param>
	/// <remarks>
	/// RED when a provider builds the boundary eagerly, or declares the capability on its class and
	/// returns itself: the lookup then raises rather than answering. Restoring either shape reddens this.
	/// </remarks>
	[Theory]
	[MemberData(nameof(Providers))]
	public void DeclineTheBoundaryCapabilityWhenNoTenantIsSet(string provider)
	{
		var store = Create(provider, new NullTenantContext());

		// The lookup itself must not raise. Shouldly's Should.NotThrow is the assertion rather than a bare
		// call, so a raise is reported as this arm's failure and names the provider.
		object? capability = null;
		_ = Should.NotThrow(
			() => capability = store.GetService(typeof(IProjectionTenantBoundary)),
			$"{provider}: a capability lookup must answer, not raise — its contract permits one exception "
			+ "and names a null return as the way to decline");

		capability.ShouldBeNull(
			$"{provider}: with no tenant set there is no partition to name, so the capability is absent and "
			+ "the lookup must say so by returning null");
	}

	/// <summary>
	/// LIVENESS. The declining answer above is not a store that declines everything: a store that CAN
	/// name its tenant still reports the partition it enforces.
	/// </summary>
	/// <param name="provider">The provider under test.</param>
	/// <remarks>
	/// Without this arm the safety arm is satisfied by a provider that returns null unconditionally —
	/// which would silently remove tenant isolation from every projection, since the caller refuses on a
	/// null and a provider that never answers can never be used at all.
	/// </remarks>
	[Theory]
	[MemberData(nameof(Providers))]
	public void ReportTheEnforcedPartitionWhenATenantIsSet(string provider)
	{
		var store = Create(provider, new FixedTenantContext("tenant-a"));

		var boundary = store.GetService(typeof(IProjectionTenantBoundary))
			.ShouldBeOfType<ProjectionTenantBoundary>(
				$"{provider}: a store with a tenant set enforces a partition and must report it");

		boundary.TenantId.ShouldBe(
			"tenant-a",
			$"{provider}: the reported partition must be the tenant the store actually confines writes to");
	}

	/// <summary>
	/// PARITY. The explicit untenanted sentinel is a real answer on every provider, not an error on two
	/// of them.
	/// </summary>
	/// <param name="provider">The provider under test.</param>
	/// <remarks>
	/// <para>
	/// This is the divergence the fix converges, and it is reachable without a consumer-supplied context:
	/// a shipped ambient context yields the untenanted sentinel when no tenant is in scope. Two providers
	/// accepted it and declared an untenanted partition; the other two scoped the identifier before
	/// declaring the partition, and scoping rejects the sentinel because it is reserved — so the same
	/// input produced a partition on two stores and a raise on the other two.
	/// </para>
	/// <para>
	/// RED when a provider scopes the identifier before declaring the partition.
	/// </para>
	/// </remarks>
	[Theory]
	[MemberData(nameof(Providers))]
	public void AcceptTheExplicitUntenantedSentinelOnEveryProvider(string provider)
	{
		var store = Create(provider, new FixedTenantContext(TenantScope.UntenantedSentinel));

		object? capability = null;
		_ = Should.NotThrow(
			() => capability = store.GetService(typeof(IProjectionTenantBoundary)),
			$"{provider}: the untenanted sentinel is an explicit declaration, not a malformed tenant");

		capability.ShouldBeOfType<ProjectionTenantBoundary>().TenantId.ShouldBe(
			TenantScope.UntenantedSentinel,
			$"{provider}: an explicitly untenanted store must report that, so a reader can tell it from a "
			+ "store whose boundary is unknown");
	}

	/// <summary>
	/// The caller's refusal is now reachable. It was dead code while the probe raised first.
	/// </summary>
	/// <param name="provider">The provider under test.</param>
	/// <remarks>
	/// The point of reporting absence rather than raising is that the CALLER decides, and its diagnostic
	/// names the contract a store must implement. While the probe raised, that message could never be
	/// produced on any of these four providers. This arm asserts the message a consumer actually reads.
	/// </remarks>
	[Theory]
	[MemberData(nameof(Providers))]
	public void LetTheCallerRefuseWithItsOwnDiagnostic(string provider)
	{
		var store = Create(provider, new NullTenantContext());

		var thrown = Should.Throw<InvalidOperationException>(
			() => ProjectionTenantValidation.Read(store),
			$"{provider}: an unknown boundary cannot certify projection progress, so the caller must refuse");

		thrown.Message.ShouldContain(
			nameof(IProjectionTenantBoundary),
			Case.Sensitive,
			"the refusal names the contract a store must implement, which is the whole reason the probe "
			+ "reports absence instead of raising");
	}

	private static IProjectionStore<SampleBoundaryProjection> Create(string provider, ITenantContext tenantContext) =>
		provider switch
		{
			"SqlServer" => new SqlServerProjectionStore<SampleBoundaryProjection>(
				"Server=unreachable;Database=TestDb;Integrated Security=true",
				NullLogger<SqlServerProjectionStore<SampleBoundaryProjection>>.Instance,
				tenantContext),
			"Postgres" => new PostgresProjectionStore<SampleBoundaryProjection>(
				"Host=unreachable;Database=TestDb",
				NullLogger<PostgresProjectionStore<SampleBoundaryProjection>>.Instance,
				tenantContext),
			"Oracle" => new OracleProjectionStore<SampleBoundaryProjection>(
				"Data Source=unreachable;User Id=u;Password=p",
				tenantContext,
				"BoundaryProbe"),
			"Sqlite" => new SqliteProjectionStore<SampleBoundaryProjection>(
				"Data Source=:memory:",
				tenantContext,
				"BoundaryProbe"),
			_ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "unknown provider"),
		};

	/// <summary>The read model the probed stores are typed over. Never written by these arms.</summary>
	internal sealed class SampleBoundaryProjection
	{
		public string Id { get; set; } = string.Empty;
	}

	/// <summary>
	/// A consumer's context with no tenant in scope — the state neither shipped context can produce, and
	/// the only one that distinguishes a probe that answers from one that raises.
	/// </summary>
	/// <remarks>
	/// Implements the interface DIRECTLY and inherits no framework base, so the arms bind the interface's
	/// own documented contract — a null identifier is legal there — rather than re-testing a base class
	/// that supplies a value.
	/// </remarks>
	private sealed class NullTenantContext : ITenantContext
	{
		public string? TenantId => null;

		public bool HasTenant => false;
	}

	/// <summary>A consumer's context naming one tenant, including the explicit untenanted sentinel.</summary>
	private sealed class FixedTenantContext(string tenantId) : ITenantContext
	{
		public string? TenantId => tenantId;

		public bool HasTenant => true;
	}
}
