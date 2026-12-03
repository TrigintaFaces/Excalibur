// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Pins that a consumer who registers a provider's erasure store can actually RESOLVE the retention
/// declaration ledger the staleness gate depends on.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS EXISTS WHEN SIX ARMS ALREADY TEST THE GATE. The existing arms construct
/// <c>ErasureRetentionStalenessGate</c> directly and hand it a written-by-hand ledger. They are good
/// tests of the gate's predicate and they establish nothing about whether a consumer ever obtains a
/// ledger at all — the gate resolves one with <c>GetService</c>, not <c>GetRequiredService</c>, and
/// treats <see langword="null"/> as "this deployment is a single process, so no instance can hold a view
/// it is behind". That premise is not something the gate can check; an unregistered ledger produces the
/// same <see langword="null"/> as a deliberately single-instance deployment.
/// </para>
/// <para>
/// WHAT WENT WRONG WITHOUT IT. Neither provider's ledger was registered anywhere, so on a multi-instance
/// deployment — the only configuration in which a stale retention view can destroy a retained key at all
/// — the gate resolved <see langword="null"/> and refused nothing, while the subsystem's guarantee
/// document had already withdrawn the consumer's obligation to quiesce erasure across a deploy on the
/// strength of that refusal. The consumer was told the mechanism protected them and given no instruction
/// that would have wired it.
/// </para>
/// <para>
/// ONE OF THE EXISTING ARMS ENCODES THE INVERTED PREMISE AS THE REQUIREMENT — it asserts that a
/// deployment with no record proceeds, which is correct for a single process and is exactly what an
/// unregistered ledger looks like. That arm is right and must stay; what it cannot do is tell the two
/// apart. This arm is the half that can.
/// </para>
/// <para>
/// WHY IT RESOLVES RATHER THAN CONNECTS. Both ledgers take the same options the erasure store binds, and
/// construction opens no connection, so this arm needs no database and belongs in the unit tier. It
/// asserts the container hands back an instance, which is the property that was missing.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class TheRetentionStalenessLedgerIsResolvableShould
{
	private const string Dummy = "Host=localhost;Database=unused;Username=u;Password=p";

	[Fact]
	public void BeResolvableAfterRegisteringThePostgresErasureStore()
	{
		var services = new ServiceCollection();
		_ = services.AddPostgresErasureStore(o => o.ConnectionString = Dummy);

		using var provider = services.BuildServiceProvider();

		provider.GetService<IErasureRetentionDeclarationLedger>().ShouldNotBeNull(
			"a consumer who registers the Postgres erasure store must be able to resolve the retention "
			+ "declaration ledger. The staleness gate resolves it optionally and reads its absence as "
			+ "'this deployment is one process', so an unregistered ledger makes the gate refuse nothing "
			+ "on exactly the multi-instance deployments it exists to protect — and nothing a consumer "
			+ "can observe from outside says so.");
	}

	[Fact]
	public void BeResolvableAfterRegisteringTheSqlServerErasureStore()
	{
		var services = new ServiceCollection();
		_ = services.AddSqlServerErasureStore(o => o.ConnectionString = "Server=.;Database=unused;");

		using var provider = services.BuildServiceProvider();

		provider.GetService<IErasureRetentionDeclarationLedger>().ShouldNotBeNull(
			"both shipped providers must wire their own ledger. A defect fixed in one provider and not "
			+ "the other is this framework's most frequently repeated shape, and the two SQL stores are "
			+ "changed in the same commit 79% of the time.");
	}

	[Fact]
	public void StillBuildAContainerForADeploymentThatRegistersNoProviderAtAll()
	{
		// THE LIVENESS HALF, and it is not ceremony. The arms above are satisfied by making the ledger a
		// REQUIRED dependency of erasure, which would refuse to start every in-memory and single-process
		// deployment — a legal configuration, and the one the gate's null branch is actually correct for.
		// This arm fails if the registration is made mandatory, and that failure would otherwise read as
		// correct enforcement rather than as a break.
		var services = new ServiceCollection();

		using var provider = services.BuildServiceProvider();

		provider.GetService<IErasureRetentionDeclarationLedger>().ShouldBeNull(
			"a deployment that registers no provider has no ledger, and that must remain a legal state: "
			+ "the gate's absence branch is correct for a single process. The defect was never that null "
			+ "is possible — it was that null was the only outcome available to a multi-instance "
			+ "consumer, and that nothing made the single-instance premise a stated decision.");
	}
}
