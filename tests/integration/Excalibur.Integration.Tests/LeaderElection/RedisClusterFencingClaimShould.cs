// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Net.Sockets;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.Redis;

using Microsoft.Extensions.Logging.Abstractions;

using StackExchange.Redis;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Against a real Redis Cluster node (one node owning every slot, so it enforces CROSSSLOT exactly as a
/// multi-node cluster does): the election claims and mints in one script for an untagged lock key.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Redis")]
public sealed class RedisClusterFencingClaimShould(RedisClusterNodeFixture node)
	: IntegrationTestBase, IClassFixture<RedisClusterNodeFixture>
{
	[Fact]
	public async Task RefuseAScriptOverKeysInDifferentSlots()
	{
		// Control: the connection really is in cluster mode, so a script over keys in two slots is refused (the
		// client refuses it before sending) and the arm below is not passing against a standalone server.
		await using var connection = await ConnectionMultiplexer.ConnectAsync(node.Endpoint);
		connection.GetServers().ShouldAllBe(server => server.ServerType == ServerType.Cluster);
		var error = await Should.ThrowAsync<RedisCommandException>(() => connection.GetDatabase()
			.ScriptEvaluateAsync("return redis.call('get', KEYS[2])", ["excalibur:leader", "fencing:excalibur:leader"]));
		error.Message.ShouldContain("slot", Case.Insensitive);
	}

	[Fact]
	public async Task ClaimAndMintInOneScriptForAnUntaggedLockKey()
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(node.Endpoint);
		connection.GetServers().ShouldAllBe(server => server.ServerType == ServerType.Cluster);
		var lockKey = $"excalibur:leader:{Guid.NewGuid():N}";
		var services = new ServiceCollection();
		services.AddSingleton<IConnectionMultiplexer>(connection);
		services.AddRedisFencingTokenProvider();
		await using var provider = services.BuildServiceProvider();
		var reader = provider.GetRequiredService<IFencingTokenProvider>();

		await using var election = new RedisLeaderElection(connection, lockKey, Microsoft.Extensions.Options.Options.Create(
			new LeaderElectionOptions
			{
				InstanceId = "candidate-A",
				LeaseDuration = TimeSpan.FromMinutes(10),
				RenewInterval = TimeSpan.FromMinutes(5),
				GracePeriod = TimeSpan.FromSeconds(5),
			}), NullLogger<RedisLeaderElection>.Instance,
			new RedisLeaderElectionContext { FencingTokenProvider = (IFencingTokenIssuer)reader });
		election.MintsInTheClaim.ShouldBeTrue();

		var mintedInsideTheClaim = false;
		election.AfterClaimForTesting = async _ =>
		{
			// The claim has completed and the separate mint (if any) has not run yet: the counter already
			// exists only if the claim script minted it.
			mintedInsideTheClaim = await connection.GetDatabase().KeyExistsAsync(RedisFencingTokenProvider.CounterKey(lockKey));
		};
		await election.StartAsync(TestCancellationToken);

		election.IsLeader.ShouldBeTrue();
		mintedInsideTheClaim.ShouldBeTrue("the token must be minted inside the claim script, not after it");
		var token = election.CurrentLeadership!.Value.FencingToken!.Value;
		(await reader.GetTokenAsync(lockKey, TestCancellationToken)).ShouldBe(token);
		(await reader.ValidateTokenAsync(lockKey, token, TestCancellationToken)).ShouldBeTrue();
		await election.StopAsync(TestCancellationToken);
	}
}

/// <summary>One Redis node in cluster mode that owns all 16384 slots.</summary>
public sealed class RedisClusterNodeFixture : IAsyncLifetime
{
	private IContainer? _container;
	private int _port;

	/// <summary>Gets the node endpoint the cluster announces to clients.</summary>
	public string Endpoint => $"127.0.0.1:{_port}";

	public async ValueTask InitializeAsync()
	{
		// The node announces its own address, so the host port must equal the port it listens on. The cluster bus
		// port is pinned: by default it is that port + 10000, which overflows for most ephemeral ports.
		using (var probe = new TcpListener(IPAddress.Loopback, 0))
		{
			probe.Start();
			_port = ((IPEndPoint)probe.LocalEndpoint).Port;
		}

		_container = new ContainerBuilder()
			.WithImage("redis:7-alpine")
			.WithName($"redis-cluster-test-{Guid.NewGuid():N}")
			.WithPortBinding(_port, _port)
			.WithCommand("redis-server", "--port", $"{_port}", "--cluster-enabled", "yes",
				"--cluster-port", "16379", "--cluster-announce-ip", "127.0.0.1", "--appendonly", "no")
			.WithCleanUp(true)
			.Build();
		await _container.StartAsync();
		var assigned = false;
		for (var i = 0; i < 300; i++)
		{
			if (!assigned)
			{
				var assign = await _container.ExecAsync(["redis-cli", "-p", $"{_port}", "cluster", "addslotsrange", "0", "16383"]);
				assigned = assign.ExitCode == 0 && assign.Stdout.Contains("OK", StringComparison.Ordinal);
			}
			else
			{
				var info = await _container.ExecAsync(["redis-cli", "-p", $"{_port}", "cluster", "info"]);
				if (info.Stdout.Contains("cluster_state:ok", StringComparison.Ordinal))
				{
					return;
				}
			}

			await Task.Delay(100);
		}

		throw new InvalidOperationException("The Redis Cluster node never reported cluster_state:ok.");
	}

	public async ValueTask DisposeAsync()
	{
		if (_container is not null)
		{
			await _container.DisposeAsync();
		}
	}
}
