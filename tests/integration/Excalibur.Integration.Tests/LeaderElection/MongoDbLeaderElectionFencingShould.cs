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
/// The MongoDB election assigns a strictly increasing fencing token to every tenure, in the same document
/// write that grants the claim, and the registered reader fences a superseded tenure off.
/// </summary>
/// <remarks>
/// <para>
/// Every arm drives real <see cref="MongoDbLeaderElection"/> candidates against a real MongoDB, because the
/// token is computed by the server inside an aggregation-pipeline <c>findOneAndUpdate</c> that a mocked
/// collection does not execute. Never skipped.
/// </para>
/// <para>
/// RED-on-mutant: drop the increment from the takeover branch and the monotonic arm fails; delete the lock
/// document on release instead of expiring it in place and the counter-survives-release arm fails; let two
/// candidates take over one expired lease (a non-atomic read-then-write) and the contention arm sees a
/// repeated token.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "MongoDb")]
public sealed class MongoDbLeaderElectionFencingShould : IClassFixture<MongoDbContainerFixture>
{
	private const string CollectionName = "leader_elections";
	private readonly MongoDbContainerFixture _fixture;

	public MongoDbLeaderElectionFencingShould(MongoDbContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task FirstToken_IsOne_ThenStrictlyMonotonicAcrossHandovers()
	{
		_fixture.DockerAvailable.ShouldBeTrue("monotonic fencing is a split-brain safety control and must never be skipped");
		var (db, resource) = Unique();
		var reader = CreateReader(db, out var services);
		await using var _ = services;

		var tokens = new List<long>();
		foreach (var candidate in new[] { "a", "b", "a" })
		{
			await using var election = CreateCandidate(db, resource, candidate);
			await election.StartAsync(CancellationToken.None);
			election.IsLeader.ShouldBeTrue($"candidate {candidate} must lead an uncontested resource");
			tokens.Add(election.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull());
			await election.StopAsync(CancellationToken.None);
		}

		tokens.ShouldBe([1L, 2L, 3L], "the first tenure is 1 and every later tenure, including a returning holder's, is strictly greater");
		(await reader.GetTokenAsync(resource, CancellationToken.None)).ShouldBe(3L);
	}

	[Fact]
	public async Task KeepTheCounterAcrossAGracefulRelease()
	{
		_fixture.DockerAvailable.ShouldBeTrue("monotonic fencing is a split-brain safety control and must never be skipped");
		var (db, resource) = Unique();
		var reader = CreateReader(db, out var services);
		await using var _ = services;

		await using (var first = CreateCandidate(db, resource, "first"))
		{
			await first.StartAsync(CancellationToken.None);
			first.IsLeader.ShouldBeTrue();
			await first.StopAsync(CancellationToken.None);
		}

		(await reader.GetTokenAsync(resource, CancellationToken.None)).ShouldBe(1L,
			"a release expires the lock in place; deleting it would reset the counter and let a stale token validate again");
		(await reader.ValidateTokenAsync(resource, 1L, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task StaleToken_IsRejected_AfterAHandover()
	{
		_fixture.DockerAvailable.ShouldBeTrue("fail-closed validation is a split-brain safety control and must never be skipped");
		var (db, resource) = Unique();
		var reader = CreateReader(db, out var services);
		await using var _ = services;

		long stale;
		await using (var previous = CreateCandidate(db, resource, "previous"))
		{
			await previous.StartAsync(CancellationToken.None);
			stale = previous.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull();
			await previous.StopAsync(CancellationToken.None);
		}

		await using var current = CreateCandidate(db, resource, "current");
		await current.StartAsync(CancellationToken.None);
		var token = current.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull();

		(await reader.ValidateTokenAsync(resource, stale, CancellationToken.None)).ShouldBeFalse(
			"a superseded tenure's token must be refused once a later tenure exists");
		(await reader.ValidateTokenAsync(resource, token, CancellationToken.None)).ShouldBeTrue(
			"the current tenure's token must still be admitted");
	}

	[Fact]
	public async Task GiveEveryTenureADistinctToken_UnderConcurrentContention()
	{
		_fixture.DockerAvailable.ShouldBeTrue("atomic claim-and-token is a split-brain safety control and must never be skipped");
		var (db, resource) = Unique();
		const int Racers = 6;
		var observed = new System.Collections.Concurrent.ConcurrentBag<(string Candidate, long Token)>();
		var elections = Enumerable.Range(0, Racers).Select(i => CreateCandidate(db, resource, "racer-" + i)).ToArray();
		foreach (var election in elections)
		{
			election.LeaderChanged += (_, e) =>
			{
				if (e.NewLeaderId == election.CandidateId && e.FencingToken is { } t) { observed.Add((election.CandidateId, t)); }
			};
		}

		try
		{
			await Task.WhenAll(elections.Select(e => Task.Run(() => e.StartAsync(CancellationToken.None))));
			elections.Count(e => e.IsLeader).ShouldBeLessThanOrEqualTo(1, "at most one racer leads at a time");

			// Hand leadership round the racers by stopping whoever leads, so several tenures begin under contention.
			for (var handover = 0; handover < Racers - 1; handover++)
			{
				var leader = await WaitForLeaderAsync(elections);
				await leader.StopAsync(CancellationToken.None);
			}

			_ = await WaitForLeaderAsync(elections);
		}
		finally
		{
			foreach (var election in elections) { await election.DisposeAsync(); }
		}

		var tokens = observed.Select(o => o.Token).ToList();
		tokens.Count.ShouldBeGreaterThanOrEqualTo(Racers, "every handover began a tenure");
		tokens.Distinct().Count().ShouldBe(tokens.Count, "two tenures holding one token are indistinguishable to a fenced resource");
	}

	private static async Task<MongoDbLeaderElection> WaitForLeaderAsync(MongoDbLeaderElection[] elections)
	{
		var deadline = DateTime.UtcNow.AddSeconds(30);
		while (DateTime.UtcNow < deadline)
		{
			var leader = elections.FirstOrDefault(e => e.IsLeader);
			if (leader is not null) { return leader; }
			await Task.Delay(50);
		}

		throw new TimeoutException("no racer acquired leadership");
	}

	private static (string Database, string Resource) Unique() =>
		("fence_" + Guid.NewGuid().ToString("N"), "res-" + Guid.NewGuid().ToString("N"));

	private MongoDbLeaderElection CreateCandidate(string databaseName, string resourceName, string candidateId) =>
		new(new MongoClient(_fixture.ConnectionString), resourceName,
			Options.Create(new MongoDbLeaderElectionOptions
			{
				ConnectionString = _fixture.ConnectionString,
				DatabaseName = databaseName,
				CollectionName = CollectionName,
				LeaseDurationSeconds = 10,
				RenewIntervalSeconds = 2,
				TakeoverGraceSeconds = 0,
			}),
			Options.Create(new LeaderElectionOptions
			{
				InstanceId = candidateId,
				RetryInterval = TimeSpan.FromMilliseconds(200),
				GracePeriod = TimeSpan.FromSeconds(2),
			}),
			NullLogger<MongoDbLeaderElection>.Instance);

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
}
