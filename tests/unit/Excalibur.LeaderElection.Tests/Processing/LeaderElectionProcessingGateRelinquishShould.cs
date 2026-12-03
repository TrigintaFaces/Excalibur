// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.LeaderElection.Tests.Processing;

/// <summary>
/// Relinquishing through the outbox leader gate, resolved from the real registration, gives up the tenure
/// and re-acquires it under a HIGHER fencing token. Renewal keeps the token, so this is the only way a
/// leader whose token a resource has refused can become admissible again.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
[Trait("Pattern", "Outbox")]
public sealed class LeaderElectionProcessingGateRelinquishShould
{
	[Fact]
	public async Task ReacquireUnderAHigherToken()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryLeaderElection();
		await using var provider = services.BuildServiceProvider();

		var election = provider.GetRequiredService<ILeaderElection>();
		var gate = provider.GetRequiredService<ILeaderProcessingGate>();
		await election.StartAsync(CancellationToken.None);
		var first = await WaitForTokenAsync(gate, above: 0);

		await gate.RelinquishAsync(null, CancellationToken.None);
		var second = await WaitForTokenAsync(gate, above: first);

		second.ShouldBeGreaterThan(first, "a new tenure mints a fresh, higher token");
		gate.ShouldProcess.ShouldBeTrue("the single candidate becomes leader again");
		await election.StopAsync(CancellationToken.None);
	}

	[Fact]
	public async Task ReacquireAboveTheObservedHighWater_InOneRelinquish()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryLeaderElection();
		await using var provider = services.BuildServiceProvider();

		var election = provider.GetRequiredService<ILeaderElection>();
		var gate = provider.GetRequiredService<ILeaderProcessingGate>();
		await election.StartAsync(CancellationToken.None);
		var first = await WaitForTokenAsync(gate, above: 0);
		var highWater = first + 1000;

		await gate.RelinquishAsync(highWater, CancellationToken.None);
		var second = await WaitForTokenAsync(gate, above: first);

		second.ShouldBeGreaterThan(highWater, "the counter was behind the fence, so the next tenure mints max(counter, observed)+1");
		await election.StopAsync(CancellationToken.None);
	}

	[Fact]
	public async Task NeverLowerTheCounter_WhenTheObservedHighWaterIsBehindIt()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryLeaderElection();
		await using var provider = services.BuildServiceProvider();

		var election = provider.GetRequiredService<ILeaderElection>();
		var gate = provider.GetRequiredService<ILeaderProcessingGate>();
		await election.StartAsync(CancellationToken.None);
		var first = await WaitForTokenAsync(gate, above: 0);

		await gate.RelinquishAsync(0, CancellationToken.None);
		var second = await WaitForTokenAsync(gate, above: first);

		second.ShouldBeGreaterThan(first, "an observed mark below the counter never lowers it");
		await election.StopAsync(CancellationToken.None);
	}

	private static async Task<long> WaitForTokenAsync(ILeaderProcessingGate gate, long above)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (DateTime.UtcNow < deadline)
		{
			if (gate.FencingToken is { } token && token > above)
			{
				return token;
			}

			await Task.Delay(20);
		}

		throw new TimeoutException($"No leadership above token {above} within the deadline.");
	}
}
