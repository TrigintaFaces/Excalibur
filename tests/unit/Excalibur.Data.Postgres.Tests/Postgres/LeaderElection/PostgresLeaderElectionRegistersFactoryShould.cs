// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.LeaderElection.Postgres;

namespace Excalibur.Data.Tests.Postgres.LeaderElection;

/// <summary>
/// The PostgreSQL leader-election registrations expose the election factory under the abstraction, so a
/// component that resolves <see cref="ILeaderElectionFactory"/>, such as the in-place projection rebuild's lease,
/// finds it.
/// </summary>
/// <remarks>
/// Before this, every PostgreSQL entry point registered only the concrete <see cref="PostgresLeaderElectionFactory"/>.
/// A host that registered PostgreSQL leader election and then rebuilt a projection got no lease at all, and nothing
/// said so.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
public sealed class PostgresLeaderElectionRegistersFactoryShould
{
	private const string ConnectionString = "Host=localhost;Database=excalibur_lock_test;Username=u;Password=p";

	[Fact]
	public async Task ResolveTheFactoryAbstraction_FromAddPostgresLeaderElection()
	{
		await using var provider = Build(services => services.AddPostgresLeaderElection(o => o.ConnectionString = ConnectionString));

		AssertFactory(provider);
	}

	[Fact]
	public async Task ResolveTheFactoryAbstraction_FromTheLeaderElectionBuilder()
	{
		await using var provider = Build(services => services.AddExcalibur(x => x.AddLeaderElection(
			b => b.UsePostgres(pg => pg.ConnectionString(ConnectionString)))));

		AssertFactory(provider);
	}

	[Fact]
	public async Task ResolveTheFactoryAbstraction_FromAddPostgresHealthBasedLeaderElection()
	{
		await using var provider = Build(services =>
			services.AddPostgresHealthBasedLeaderElection(o => o.ConnectionString = ConnectionString));

		AssertFactory(provider);
	}

	// LIVENESS of the arms above: without a leader-election registration there is no factory, so the rebuild
	// lease is opt-in and a host that registers nothing is not handed a factory it never configured.
	[Fact]
	public async Task NotRegisterAFactory_WhenNoLeaderElectionIsAdded()
	{
		await using var provider = Build(_ => { });

		provider.GetService<ILeaderElectionFactory>().ShouldBeNull();
	}

	private static ServiceProvider Build(Action<IServiceCollection> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		configure(services);
		return services.BuildServiceProvider(validateScopes: false);
	}

	private static void AssertFactory(IServiceProvider provider)
	{
		var factory = provider.GetService<ILeaderElectionFactory>();
		factory.ShouldNotBeNull("a host that registered PostgreSQL leader election must resolve the factory abstraction");
		factory.ShouldBeSameAs(provider.GetRequiredKeyedService<ILeaderElectionFactory>("postgres"));
		_ = factory.CreateElection("excalibur-test-resource", "candidate").ShouldNotBeNull();
	}
}
