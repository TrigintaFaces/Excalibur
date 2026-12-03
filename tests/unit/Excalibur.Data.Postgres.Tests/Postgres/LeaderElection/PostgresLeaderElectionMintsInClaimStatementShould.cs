// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.LeaderElection.Postgres;

namespace Excalibur.Data.Tests.Postgres.LeaderElection;

/// <summary>
/// Wiring lock: the elections a consumer resolves from the real registration draw their fencing token in the
/// claim statement. If DI hands the election the selected-issuer view instead of the built-in provider, the
/// election falls back to minting on a separate connection after the claim, where token order can invert
/// tenure order. RED when the registrations resolve <c>IFencingTokenIssuer</c> directly.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
public sealed class PostgresLeaderElectionMintsInClaimStatementShould
{
	private const string ConnectionString = "Host=localhost;Database=excalibur_lock_test;Username=u;Password=p";

	[Fact]
	public async Task DrawTheTokenInTheClaimStatement_ForTheRegisteredElectionAndFactory()
	{
		await using var provider = Build(optOut: false);

		provider.GetRequiredService<PostgresLeaderElection>().MintsInClaimStatement.ShouldBeTrue(
			"the registered election must mint in the claim statement, not on a separate connection after it");
		var created = provider.GetRequiredService<PostgresLeaderElectionFactory>().CreateElection("factory-resource", null);
		await using var _ = (IAsyncDisposable)created;
		created.ShouldBeOfType<PostgresLeaderElection>().MintsInClaimStatement.ShouldBeTrue(
			"factory-created elections must mint in the claim statement too");
	}

	[Fact]
	public async Task NotMintAtAll_WhenTheConsumerOptsOutOfFencing()
	{
		// Liveness of the selector: opting out still yields an election, with no fencing authority at all.
		await using var provider = Build(optOut: true);

		var election = provider.GetRequiredService<PostgresLeaderElection>();
		election.MintsInClaimStatement.ShouldBeFalse();
		election.CurrentLeadership.ShouldBeNull();
	}

	private static ServiceProvider Build(bool optOut)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddPostgresLeaderElection(o =>
		{
			o.ConnectionString = ConnectionString;
			o.LockKey = 4243;
		});
		if (optOut) { _ = services.WithoutFencingTokens(); }
		return services.BuildServiceProvider(validateScopes: false);
	}
}
