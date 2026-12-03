// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.Redis;

using Microsoft.Extensions.Logging.Abstractions;

using StackExchange.Redis;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Token order must equal tenure order: a candidate whose claim has been superseded must not obtain a
/// fencing token greater than the current holder's. Against real Redis.
/// </summary>
/// <remarks>
/// A claims the lock and stalls before its acquisition completes; A's key then disappears (a DEL, an
/// eviction or a failover that lost it); B claims and leads. When the mint is a separate step after the
/// claim, A's late INCR lands above B's token, so the high-water mark refuses the real holder's writes.
/// When the claim and the mint are one script, A's token was issued before B's claim and is lower.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Redis")]
public sealed class RedisFencingTenureOrderShould : IntegrationTestBase, IClassFixture<RedisContainerFixture>
{
	private readonly RedisContainerFixture _redisFixture;

	public RedisFencingTenureOrderShould(RedisContainerFixture redisFixture)
	{
		_redisFixture = redisFixture;
	}

	[Fact]
	public async Task NotLetASupersededClaimantAdvanceTheFenceAboveTheHolder()
	{
		_redisFixture.DockerAvailable.ShouldBeTrue("a fencing safety lock against real Redis must never be skipped");

		await using var connection = await ConnectionMultiplexer.ConnectAsync(_redisFixture.ConnectionString);
		var lockKey = $"leader-{Guid.NewGuid():N}";
		await using var services = BuildFencing(connection);
		var reader = services.GetRequiredService<IFencingTokenProvider>();

		var aClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		await using var a = Create(connection, lockKey, "candidate-A", reader);
		a.AfterClaimForTesting = async _ =>
		{
			aClaimed.TrySetResult();
			await releaseA.Task.ConfigureAwait(false);
		};
		var aStart = a.StartAsync(TestCancellationToken);
		await aClaimed.Task.WaitAsync(TimeSpan.FromSeconds(30), TestCancellationToken);

		// A's claim is lost while A is stalled.
		(await connection.GetDatabase().KeyDeleteAsync(lockKey)).ShouldBeTrue();

		await using var b = Create(connection, lockKey, "candidate-B", reader);
		await b.StartAsync(TestCancellationToken);
		b.IsLeader.ShouldBeTrue("B claims the free lock");
		var holderToken = b.CurrentLeadership!.Value.FencingToken!.Value;

		releaseA.TrySetResult();
		await aStart.WaitAsync(TimeSpan.FromSeconds(30), TestCancellationToken);

		(await reader.GetTokenAsync(lockKey, TestCancellationToken)).ShouldBe(holderToken,
			"the high-water mark must be the current holder's token, not one minted by a superseded claimant");
		(await reader.ValidateTokenAsync(lockKey, holderToken, TestCancellationToken)).ShouldBeTrue(
			"the real holder's writes must still be admitted");
		if (a.CurrentLeadership?.FencingToken is { } staleToken)
		{
			staleToken.ShouldBeLessThan(holderToken, "token order must equal tenure order");
			(await reader.ValidateTokenAsync(lockKey, staleToken, TestCancellationToken)).ShouldBeFalse();
		}

		await b.StopAsync(TestCancellationToken);
		await a.StopAsync(TestCancellationToken);
	}

	[Fact]
	public async Task LeadWithAValidatingTokenWhenUncontested()
	{
		_redisFixture.DockerAvailable.ShouldBeTrue("a fencing liveness lock against real Redis must never be skipped");

		await using var connection = await ConnectionMultiplexer.ConnectAsync(_redisFixture.ConnectionString);
		var lockKey = $"leader-{Guid.NewGuid():N}";
		await using var services = BuildFencing(connection);
		var reader = services.GetRequiredService<IFencingTokenProvider>();

		await using var election = Create(connection, lockKey, "candidate-A", reader);
		await election.StartAsync(TestCancellationToken);

		election.IsLeader.ShouldBeTrue();
		var token = election.CurrentLeadership!.Value.FencingToken!.Value;
		token.ShouldBeGreaterThan(0L);
		(await reader.GetTokenAsync(lockKey, TestCancellationToken)).ShouldBe(token);
		(await reader.ValidateTokenAsync(lockKey, token, TestCancellationToken)).ShouldBeTrue();

		await election.StopAsync(TestCancellationToken);
	}

	[Fact]
	public async Task GiveTheLockBackWhenTheClaimCannotMint()
	{
		_redisFixture.DockerAvailable.ShouldBeTrue("a fail-closed fencing lock against real Redis must never be skipped");

		await using var connection = await ConnectionMultiplexer.ConnectAsync(_redisFixture.ConnectionString);
		var lockKey = $"leader-{Guid.NewGuid():N}";
		await using var services = BuildFencing(connection);
		var reader = services.GetRequiredService<IFencingTokenProvider>();
		var db = connection.GetDatabase();
		(await db.StringSetAsync("fencing:" + lockKey, long.MaxValue)).ShouldBeTrue();

		await using var election = Create(connection, lockKey, "candidate-A", reader);
		election.MintsInTheClaim.ShouldBeTrue();
		await election.StartAsync(TestCancellationToken);

		election.IsLeader.ShouldBeFalse("a candidate that cannot mint must not lead");
		(await db.KeyExistsAsync(lockKey)).ShouldBeFalse("the claim must not keep the lock it could not fence");
		((long)await db.StringGetAsync("fencing:" + lockKey)).ShouldBe(long.MaxValue);

		await election.StopAsync(TestCancellationToken);
	}

	[Fact]
	public async Task ResolveAnElectionThatMintsInTheClaimThroughTheRegistration()
	{
		_redisFixture.DockerAvailable.ShouldBeTrue("the wiring lock resolves a real multiplexer and must never be skipped");

		await using var connection = await ConnectionMultiplexer.ConnectAsync(_redisFixture.ConnectionString);
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddExcalibur(x => x.AddLeaderElection(le =>
			le.UseRedis(redis => redis.ConnectionMultiplexer(connection).LockKey($"leader-{Guid.NewGuid():N}"))));
		await using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<RedisLeaderElection>().MintsInTheClaim.ShouldBeTrue(
			"the default registration must hand the election the built-in provider so the claim and the mint are one step");
	}

	private static ServiceProvider BuildFencing(IConnectionMultiplexer connection)
	{
		var services = new ServiceCollection();
		services.AddSingleton(connection);
		services.AddRedisFencingTokenProvider();
		return services.BuildServiceProvider();
	}

	private static RedisLeaderElection Create(IConnectionMultiplexer connection, string lockKey, string candidate,
		IFencingTokenProvider reader) =>
		new(connection, lockKey, Microsoft.Extensions.Options.Options.Create(new LeaderElectionOptions
		{
			InstanceId = candidate,
			LeaseDuration = TimeSpan.FromMinutes(10),
			RenewInterval = TimeSpan.FromMinutes(5),
			GracePeriod = TimeSpan.FromSeconds(5),
		}), NullLogger<RedisLeaderElection>.Instance,
			new RedisLeaderElectionContext { FencingTokenProvider = (IFencingTokenIssuer)reader });
}
