// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch.LeaderElection;
using Excalibur.Integration.Tests.Data;
using Excalibur.LeaderElection.Postgres;
using Excalibur.LeaderElection.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.LeaderElection;

// A leader that reports unhealthy steps down and, once it reports healthy, leads again, against the real lock.
// The unit arms drive a faked inner elector; these prove the real one accepts a start after that stop.
internal static class HealthRecovery
{
    internal static async Task StepDownThenLeadAgainAsync(IHealthBasedLeaderElection wrapper)
    {
        var token = TestContext.Current.CancellationToken;
        await wrapper.StartAsync(token);
        await UntilAsync(() => wrapper.IsLeader, "the only candidate never acquired leadership");

        await wrapper.UpdateHealthAsync(false, null, token);
        wrapper.IsLeader.ShouldBeFalse();

        // A redundant host start does not end the suspension; only a healthy report does.
        await wrapper.StartAsync(token);
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        wrapper.IsLeader.ShouldBeFalse();

        await wrapper.UpdateHealthAsync(true, null, token);
        await UntilAsync(() => wrapper.IsLeader, "the candidate did not lead again after reporting healthy");

        await wrapper.StopAsync(token);
        await wrapper.UpdateHealthAsync(true, null, token);
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        wrapper.IsLeader.ShouldBeFalse("a healthy report restarted a candidate the host had stopped");
    }

    private static async Task UntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue(because);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}

[Collection(SqlServerTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
public sealed class SqlHealthWrapperRecoveryShould(SqlServerContainerFixture fixture)
{
    [Fact]
    public async Task LeadAgainAfterReportingHealthy()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var options = new SqlServerHealthBasedLeaderElectionOptions
        { ConnectionString = fixture.ConnectionString, LockResource = "recovery-" + suffix, TableName = "health_" + suffix };
        await using var wrapper = new SqlServerHealthBasedLeaderElection(Options.Create(new LeaderElectionOptions()), Options.Create(options),
            NullLogger<SqlServerHealthBasedLeaderElection>.Instance, NullLogger<SqlServerLeaderElection>.Instance);

        await HealthRecovery.StepDownThenLeadAgainAsync(wrapper);
    }
}

[Collection(PostgresLeaderElectionTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
public sealed class PostgresHealthWrapperRecoveryShould(PostgresContainerFixture fixture)
{
    [Fact]
    public async Task LeadAgainAfterReportingHealthy()
    {
        var healthOptions = new PostgresHealthBasedLeaderElectionOptions { TableName = "health_" + Guid.NewGuid().ToString("N") };
        var pgOptions = new PostgresLeaderElectionOptions { ConnectionString = fixture.ConnectionString, LockKey = Random.Shared.NextInt64(2, long.MaxValue) };
        await using var wrapper = new PostgresHealthBasedLeaderElection(Options.Create(pgOptions), Options.Create(new LeaderElectionOptions()),
            Options.Create(healthOptions), NullLogger<PostgresHealthBasedLeaderElection>.Instance, NullLogger<PostgresLeaderElection>.Instance);

        await HealthRecovery.StepDownThenLeadAgainAsync(wrapper);
    }
}
