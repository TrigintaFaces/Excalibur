// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.Integration.Tests.Data;
using Excalibur.LeaderElection.Consul;

using Microsoft.Extensions.DependencyInjection;

using StackExchange.Redis;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// A leader the outbox fence refused relinquishes with the fence's recorded high-water, and the next tenure
/// mints above it in ONE relinquish, on each provider whose counter the election owns. Before this, the next
/// token came from the election's own counter, so a counter far behind the fence needed one tenure per poll.
/// Each arm resolves the election and the outbox leader gate through the provider's real registration and runs
/// against the real store.
/// </summary>
internal static class RelinquishAboveTheFenceHighWater
{
	internal const long Gap = 1000;

	internal static async Task AssertOneRelinquishMintsAboveAsync(IServiceProvider provider)
	{
		var election = provider.GetRequiredService<ILeaderElection>();
		var gate = provider.GetRequiredService<ILeaderProcessingGate>();
		await election.StartAsync(CancellationToken.None);
		try
		{
			var first = await WaitForTokenAsync(gate, above: 0);
			var highWater = first + Gap;

			await gate.RelinquishAsync(highWater, CancellationToken.None);
			var second = await WaitForTokenAsync(gate, above: first);

			second.ShouldBeGreaterThan(highWater,
				"one relinquish must mint max(counter, observed)+1, not the counter's next value");
		}
		finally
		{
			await election.StopAsync(CancellationToken.None);
		}
	}

	internal static async Task AssertNeverLowersAsync(IFencingTokenIssuer issuer, string resource)
	{
		var first = await issuer.IssueTokenAsync(resource, CancellationToken.None);
		(await issuer.AdvanceTokenAsync(resource, first + Gap, CancellationToken.None)).ShouldBeTrue();
		var raised = await issuer.IssueTokenAsync(resource, CancellationToken.None);
		raised.ShouldBe(first + Gap + 1, "the raise lands the counter exactly on the floor");

		(await issuer.AdvanceTokenAsync(resource, 1, CancellationToken.None)).ShouldBeTrue();
		var after = await issuer.IssueTokenAsync(resource, CancellationToken.None);
		after.ShouldBe(raised + 1, "a floor below the counter must never lower it");
	}

	private static async Task<long> WaitForTokenAsync(ILeaderProcessingGate gate, long above)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
		while (DateTime.UtcNow < deadline)
		{
			if (gate.FencingToken is { } token && token > above)
			{
				return token;
			}

			await Task.Delay(50);
		}

		throw new TimeoutException($"No leadership above token {above} within the deadline.");
	}
}

[Collection(SqlServerTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerRelinquishAboveTheFenceHighWaterShould(SqlServerContainerFixture fixture)
{
	[Fact]
	public async Task MintAboveTheObservedHighWaterInOneRelinquish()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real SQL Server must never be skipped");
		var services = new ServiceCollection();
		_ = services.AddLogging();
		var resource = $"relinquish-{Guid.NewGuid():N}";
		_ = services.AddExcalibur(x => x.AddLeaderElection(le =>
			le.UseSqlServer(sql => sql.ConnectionString(fixture.ConnectionString).LockResource(resource))));
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertOneRelinquishMintsAboveAsync(provider);
	}

	[Fact]
	public async Task RaiseTheSequenceToTheFloorAndNeverLowerIt()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real SQL Server must never be skipped");
		var services = new ServiceCollection();
		_ = services.AddSqlServerFencingTokenProvider(fixture.ConnectionString);
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertNeverLowersAsync(
			provider.GetRequiredService<IFencingTokenIssuer>(), $"floor-{Guid.NewGuid():N}");
	}
}

[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Postgres")]
public sealed class PostgresRelinquishAboveTheFenceHighWaterShould(PostgresContainerFixture fixture)
	: IClassFixture<PostgresContainerFixture>
{
	[Fact]
	public async Task MintAboveTheObservedHighWaterInOneRelinquish()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real PostgreSQL must never be skipped");
		var services = new ServiceCollection();
		_ = services.AddLogging();
		var lockKey = Random.Shared.NextInt64(1, long.MaxValue);
		_ = services.AddExcalibur(x => x.AddLeaderElection(le =>
			le.UsePostgres(pg => pg.ConnectionString(fixture.ConnectionString).LockKey(lockKey))));
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertOneRelinquishMintsAboveAsync(provider);
	}

	[Fact]
	public async Task RaiseTheSequenceToTheFloorAndNeverLowerIt()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real PostgreSQL must never be skipped");
		var services = new ServiceCollection();
		_ = services.AddPostgresFencingTokenProvider(fixture.ConnectionString);
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertNeverLowersAsync(
			provider.GetRequiredService<IFencingTokenIssuer>(), $"floor-{Guid.NewGuid():N}");
	}
}

[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Redis")]
public sealed class RedisRelinquishAboveTheFenceHighWaterShould(RedisContainerFixture fixture)
	: IClassFixture<RedisContainerFixture>
{
	[Fact]
	public async Task MintAboveTheObservedHighWaterInOneRelinquish()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real Redis must never be skipped");
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(x => x.AddLeaderElection(le =>
			le.UseRedis(redis => redis.ConnectionMultiplexer(connection).LockKey($"leader-{Guid.NewGuid():N}"))));
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertOneRelinquishMintsAboveAsync(provider);
	}

	[Fact]
	public async Task RaiseTheCounterToTheFloorAndNeverLowerIt()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real Redis must never be skipped");
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		var services = new ServiceCollection();
		_ = services.AddSingleton<IConnectionMultiplexer>(connection);
		_ = services.AddRedisFencingTokenProvider();
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertNeverLowersAsync(
			provider.GetRequiredService<IFencingTokenIssuer>(), $"floor-{Guid.NewGuid():N}");
	}
}

[Collection(ConsulLeaderElectionTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Consul")]
public sealed class ConsulRelinquishAboveTheFenceHighWaterShould(ConsulContainerFixture fixture)
{
	[Fact]
	public async Task MintAboveTheObservedHighWaterInOneRelinquish()
	{
		fixture.DockerAvailable.ShouldBeTrue("a fencing recovery lock against real Consul must never be skipped. "
			+ (fixture.InitializationError ?? string.Empty));
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddConsulLeaderElection(consul =>
		{
			consul.Address(fixture.ConsulAddress);
			consul.SessionTtl(TimeSpan.FromSeconds(10));
			consul.LockKey($"relinquish-{Guid.NewGuid():N}");
		});
		_ = services.Configure<ConsulLeaderElectionOptions>(o =>
		{
			o.LockDelay = TimeSpan.Zero;
			o.RenewInterval = TimeSpan.FromSeconds(1);
			o.GracePeriod = TimeSpan.FromSeconds(2);
		});
		_ = services.AddConsulLeaderElectionForResource($"resource-{Guid.NewGuid():N}", $"candidate-{Guid.NewGuid():N}"[..24]);
		await using var provider = services.BuildServiceProvider();

		await RelinquishAboveTheFenceHighWater.AssertOneRelinquishMintsAboveAsync(provider);
	}
}
