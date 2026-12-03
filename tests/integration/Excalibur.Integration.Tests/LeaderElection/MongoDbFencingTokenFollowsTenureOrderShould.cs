// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.MongoDB;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Driver;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Token order equals tenure order on the MongoDB provider: a candidate whose claim was superseded cannot
/// end up holding a token greater than the current holder's.
/// </summary>
/// <remarks>
/// <para>
/// The interleaving: candidate A claims the lock and then stalls; A's lease expires on the server clock;
/// candidate B takes over and leads; A resumes. If the token is minted in a separate step after the claim,
/// A's late mint lands after B's and advances the high-water mark past B's token, so the fence refuses the
/// real holder's writes and admits the stale candidate's. When the token is assigned by the same document
/// operation that grants the claim, A's token was fixed before B's claim existed and is strictly smaller.
/// </para>
/// <para>
/// The stall is injected through an internal seam that runs immediately after the claim step returns, so
/// the same arrangement exercises both shapes. Runs against a real MongoDB; never skipped.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "MongoDb")]
public sealed class MongoDbFencingTokenFollowsTenureOrderShould : IClassFixture<MongoDbContainerFixture>
{
	private const string CollectionName = "leader_elections";
	private readonly MongoDbContainerFixture _fixture;

	public MongoDbFencingTokenFollowsTenureOrderShould(MongoDbContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task KeepTheCurrentHoldersTokenValidWhenASupersededClaimResumesLate()
	{
		_fixture.DockerAvailable.ShouldBeTrue("token ordering is a split-brain safety control and must never be skipped");
		var db = "fenceorder_" + Guid.NewGuid().ToString("N");
		var resource = "res-" + Guid.NewGuid().ToString("N");

		var stale = CreateCandidate(db, resource, "stale");
		var holder = CreateCandidate(db, resource, "holder");
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var stalls = 0;
		stale.AfterClaimForTesting = async _ =>
		{
			if (Interlocked.Increment(ref stalls) != 1) { return; }
			entered.TrySetResult();
			await resume.Task.ConfigureAwait(false);
		};

		var reader = CreateReader(db, out var services);
		await using (services)
		await using (stale)
		await using (holder)
		{
			var staleStart = stale.StartAsync(CancellationToken.None);
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

			// The stale candidate's lease (2s, no takeover grace) lapses while it is stalled.
			await holder.StartAsync(CancellationToken.None);
			(await WaitUntilAsync(() => holder.IsLeader, TimeSpan.FromSeconds(20)))
				.ShouldBeTrue("the second candidate must take over once the stalled claim's lease has expired");
			var holderToken = holder.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull();

			resume.TrySetResult();
			await staleStart.WaitAsync(TimeSpan.FromSeconds(30));
			await Task.Delay(TimeSpan.FromMilliseconds(500));

			(await reader.GetTokenAsync(resource, CancellationToken.None)).ShouldBe(holderToken,
				"the high-water mark must still be the current holder's token; a superseded claim must not advance it");
			(await reader.ValidateTokenAsync(resource, holderToken, CancellationToken.None)).ShouldBeTrue(
				"the current holder's writes must still be admitted after the superseded claim resumes");
			stale.CurrentLeadership?.FencingToken.ShouldNotBeNull().ShouldBeLessThan(holderToken,
				"a superseded claim cannot hold a token greater than the current holder's");
			holder.IsLeader.ShouldBeTrue("the current holder keeps leading");
		}
	}

	[Fact]
	public async Task LeadWithAPositiveValidatingTokenWhenUncontested()
	{
		_fixture.DockerAvailable.ShouldBeTrue("token ordering is a split-brain safety control and must never be skipped");
		var db = "fenceorder_" + Guid.NewGuid().ToString("N");
		var resource = "res-" + Guid.NewGuid().ToString("N");
		var reader = CreateReader(db, out var services);
		var sole = CreateCandidate(db, resource, "sole");
		await using (services)
		await using (sole)
		{
			await sole.StartAsync(CancellationToken.None);
			(await WaitUntilAsync(() => sole.IsLeader, TimeSpan.FromSeconds(20))).ShouldBeTrue();
			var token = sole.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull();
			token.ShouldBeGreaterThan(0L);
			(await reader.ValidateTokenAsync(resource, token, CancellationToken.None)).ShouldBeTrue();
			(await reader.GetTokenAsync(resource, CancellationToken.None)).ShouldBe(token);
		}
	}

	private MongoDbLeaderElection CreateCandidate(string databaseName, string resourceName, string candidateId)
	{
		var mongoOptions = Options.Create(new MongoDbLeaderElectionOptions
		{
			ConnectionString = _fixture.ConnectionString,
			DatabaseName = databaseName,
			CollectionName = CollectionName,
			LeaseDurationSeconds = 2,
			RenewIntervalSeconds = 1,
			TimeoutInSeconds = 5,
			TakeoverGraceSeconds = 0,
		});
		var electionOptions = Options.Create(new LeaderElectionOptions
		{
			InstanceId = candidateId,
			LeaseDuration = TimeSpan.FromSeconds(2),
			RenewInterval = TimeSpan.FromSeconds(1),
			RetryInterval = TimeSpan.FromMilliseconds(250),
			GracePeriod = TimeSpan.FromMilliseconds(500),
			EnableHealthChecks = false,
		});
		return new MongoDbLeaderElection(new MongoClient(_fixture.ConnectionString), resourceName, mongoOptions,
			electionOptions, NullLogger<MongoDbLeaderElection>.Instance);
	}

	private IFencingTokenProvider CreateReader(string databaseName, out ServiceProvider services)
	{
		var collection = new ServiceCollection();
		_ = collection.AddSingleton<IMongoClient>(new MongoClient(_fixture.ConnectionString));
		_ = collection.Configure<MongoDbLeaderElectionOptions>(o =>
		{
			o.ConnectionString = _fixture.ConnectionString;
			o.DatabaseName = databaseName;
			o.CollectionName = CollectionName;
		});
		_ = collection.AddMongoDbFencingTokenProvider();
		services = collection.BuildServiceProvider();
		return services.GetRequiredService<IFencingTokenProvider>();
	}

	private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			if (condition()) { return true; }
			await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
		}
		return condition();
	}
}
