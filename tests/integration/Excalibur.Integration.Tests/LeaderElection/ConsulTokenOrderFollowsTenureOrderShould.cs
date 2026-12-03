// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Consul;

using Excalibur.LeaderElection.Consul;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Token order must equal tenure order: a candidate whose claim has been superseded must not obtain a
/// fencing token greater than the current holder's, or the real holder's fenced writes are refused.
/// </summary>
/// <remarks>
/// Candidate A claims the lock and is stalled immediately after the claim. A's session is then destroyed,
/// which releases the lock, and B acquires and leads. When A resumes, a mint performed as a separate step
/// after the claim advances the counter past B's token, so B's token stops validating. A mint performed in
/// the same Consul transaction as the claim happened before A was superseded, so A's token is lower and
/// B's still validates. Runs against a real Consul server; the transaction semantics cannot be faked.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Consul")]
[Collection(ConsulLeaderElectionTestCollection.CollectionName)]
public sealed class ConsulTokenOrderFollowsTenureOrderShould(ConsulContainerFixture fixture)
{
	[Fact]
	public async Task NotLetASupersededClaimantAdvanceTheFencePastTheCurrentHolder()
	{
		fixture.DockerAvailable.ShouldBeTrue("token-order safety must run against a real Consul server");
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
		using var client = new ConsulClient(c => c.Address = new Uri(fixture.ConsulAddress));
		var prefix = "excalibur/tests/order/" + Guid.NewGuid().ToString("N");
		const string resource = "ordered-resource";
		var provider = new ConsulFencingTokenProvider(client, Options.Create(new ConsulLeaderElectionOptions { KeyPrefix = prefix }));

		var a = Create(client, prefix, resource, "candidate-a", provider);
		var b = Create(client, prefix, resource, "candidate-b", provider);
		var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		a.AfterClaimForTesting = async _ => { claimed.TrySetResult(); await resume.Task.ConfigureAwait(false); };
		try
		{
			var aStart = a.StartAsync(deadline.Token);
			await claimed.Task.WaitAsync(deadline.Token);

			// Supersede A: destroying its session releases the lock it holds.
			var held = (await client.KV.Get(prefix + "/leader/" + resource, deadline.Token)).Response;
			held.ShouldNotBeNull();
			_ = await client.Session.Destroy(held.Session, deadline.Token);

			await b.StartAsync(deadline.Token);
			b.IsLeader.ShouldBeTrue("B acquires the lock A no longer holds");
			var holderToken = b.CurrentLeadership!.Value.FencingToken!.Value;

			resume.TrySetResult();
			await aStart.WaitAsync(deadline.Token);

			(await provider.GetTokenAsync(resource, deadline.Token)).ShouldBe(holderToken,
				"the high-water mark must be the current holder's token, not one minted by a superseded claimant");
			(await provider.ValidateTokenAsync(resource, holderToken, deadline.Token)).ShouldBeTrue(
				"the current holder's writes must still be admitted");
			if (a.CurrentLeadership?.FencingToken is { } staleToken)
			{
				staleToken.ShouldBeLessThan(holderToken, "a superseded claimant's token must be lower than the holder's");
			}
		}
		finally
		{
			resume.TrySetResult();
			await a.DisposeAsync();
			await b.DisposeAsync();
		}
	}

	[Fact]
	public async Task LeadWithAPositiveValidatingTokenWhenUncontested()
	{
		fixture.DockerAvailable.ShouldBeTrue("token-order liveness must run against a real Consul server");
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		using var client = new ConsulClient(c => c.Address = new Uri(fixture.ConsulAddress));
		var prefix = "excalibur/tests/order/" + Guid.NewGuid().ToString("N");
		const string resource = "uncontested-resource";
		var provider = new ConsulFencingTokenProvider(client, Options.Create(new ConsulLeaderElectionOptions { KeyPrefix = prefix }));
		await using var election = Create(client, prefix, resource, "solo", provider);

		await election.StartAsync(deadline.Token);

		election.IsLeader.ShouldBeTrue();
		var token = election.CurrentLeadership!.Value.FencingToken!.Value;
		token.ShouldBeGreaterThan(0L);
		(await provider.GetTokenAsync(resource, deadline.Token)).ShouldBe(token);
		(await provider.ValidateTokenAsync(resource, token, deadline.Token)).ShouldBeTrue();
	}

	private ConsulLeaderElection Create(IConsulClient client, string prefix, string resource, string instance,
		ConsulFencingTokenProvider provider) =>
		new(resource, Options.Create(new ConsulLeaderElectionOptions
		{
			ConsulAddress = fixture.ConsulAddress, KeyPrefix = prefix, InstanceId = instance,
			LockDelay = TimeSpan.Zero, MaxRetryAttempts = 0,
		}), client, NullLogger<ConsulLeaderElection>.Instance, provider);
}
