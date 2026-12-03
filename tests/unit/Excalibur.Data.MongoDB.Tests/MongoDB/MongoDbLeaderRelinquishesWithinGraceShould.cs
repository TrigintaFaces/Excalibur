// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.LeaderElection.MongoDB;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using MongoDB.Driver;

namespace Excalibur.Data.MongoDB.Tests.MongoDB;

/// <summary>
/// A MongoDB leader cut off from the store stops reporting leadership within
/// <c>RenewInterval + GracePeriod</c> of the start of its last successful ownership request.
/// </summary>
/// <remarks>
/// The guarantee is the contract's grace bound: the grace period is a hard upper bound on how long a
/// candidate that cannot confirm its own leadership may still believe it leads. A leader partitioned from
/// the primary sees every renewal throw; meanwhile another candidate takes the lease over once it expires,
/// so local belief that outlives the bound is a second leader. The liveness arm proves the deadline does not
/// simply expire every tenure: a leader whose renewals succeed keeps leading well past the same point.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class MongoDbLeaderRelinquishesWithinGraceShould
{
	private const string Us = "candidate-us";
	private const string Resource = "orders";
	private static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(5);

	private readonly IMongoClient _client = A.Fake<IMongoClient>();
	private readonly IMongoDatabase _database = A.Fake<IMongoDatabase>();
	private readonly IMongoCollection<MongoDbLeaderElectionDocument> _collection =
		A.Fake<IMongoCollection<MongoDbLeaderElectionDocument>>();
	private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
	private volatile bool _unreachable;

	public MongoDbLeaderRelinquishesWithinGraceShould()
	{
		A.CallTo(() => _client.GetDatabase(A<string>._, A<MongoDatabaseSettings>._)).Returns(_database);
		A.CallTo(() => _database.GetCollection<MongoDbLeaderElectionDocument>(A<string>._, A<MongoCollectionSettings>._))
			.Returns(_collection);
		A.CallTo(() => _collection.WithWriteConcern(A<WriteConcern>._)).Returns(_collection);
		A.CallTo(() => _collection.FindOneAndUpdateAsync(
				A<FilterDefinition<MongoDbLeaderElectionDocument>>._,
				A<UpdateDefinition<MongoDbLeaderElectionDocument>>._,
				A<FindOneAndUpdateOptions<MongoDbLeaderElectionDocument, MongoDbLeaderElectionDocument>>._,
				A<CancellationToken>._))
			.ReturnsLazily(() => _unreachable
				? Task.FromException<MongoDbLeaderElectionDocument>(new MongoException("the primary is unreachable"))
				: Task.FromResult(new MongoDbLeaderElectionDocument
			{
				ResourceName = Resource,
				CandidateId = Us,
				AcquiredAt = _clock.GetUtcNow().UtcDateTime,
				ExpiresAt = _clock.GetUtcNow().AddSeconds(15).UtcDateTime,
				LastRenewedAt = _clock.GetUtcNow().UtcDateTime,
				FencingToken = 1,
			}));
		// A partitioned candidate can neither acquire nor renew. Every store write other than the
		// acquisition (renewal, release) goes through UpdateOneAsync.
		A.CallTo(_collection).Where(call => call.Method.Name == "UpdateOneAsync")
			.WithReturnType<Task<UpdateResult>>()
			.ReturnsLazily(_ => _unreachable
				? Task.FromException<UpdateResult>(new MongoException("the primary is unreachable"))
				: Task.FromResult<UpdateResult>(new UpdateResult.Acknowledged(1, 1, null)));
	}

	[Fact]
	public async Task StopReportingLeadershipWithinTheGraceBoundWhenEveryRenewalFails()
	{
		await using var sut = await LeaderAsync();
		var lost = 0;
		sut.LostLeadership += (_, _) => Interlocked.Increment(ref lost);
		_unreachable = true;

		// The tenure was proven by the acquisition request started at t0, so the bound is t0 + R + G.
		await AdvanceAsync(RenewInterval + GracePeriod + TimeSpan.FromSeconds(1), () => !sut.IsLeader);

		sut.IsLeader.ShouldBeFalse(
			"a leader whose every renewal fails must stop believing it leads within RenewInterval + GracePeriod");
		sut.CurrentLeadership.ShouldBeNull();
		await PollAsync(() => Volatile.Read(ref lost) == 1);
		lost.ShouldBe(1, "the lost tenure is announced once");

		// Heal the partition so disposal can release cleanly; the assertions above are the property.
		_unreachable = false;
	}

	[Fact]
	public async Task KeepLeadingPastTheGraceBoundWhileRenewalsSucceed()
	{
		await using var sut = await LeaderAsync();
		var lost = 0;
		sut.LostLeadership += (_, _) => Interlocked.Increment(ref lost);

		await AdvanceAsync((RenewInterval + GracePeriod) * 3, () => false);

		sut.IsLeader.ShouldBeTrue("successful renewals must keep extending the local deadline");
		sut.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull();
		lost.ShouldBe(0);
	}

	private async Task<MongoDbLeaderElection> LeaderAsync()
	{
		var mongoOptions = Options.Create(new MongoDbLeaderElectionOptions
		{
			ConnectionString = "mongodb://localhost:27017",
			DatabaseName = "excalibur",
			CollectionName = "leader_elections",
			LeaseDurationSeconds = 15,
			RenewIntervalSeconds = (int)RenewInterval.TotalSeconds,
		});
		var electionOptions = Options.Create(new LeaderElectionOptions
		{
			InstanceId = Us,
			RenewInterval = RenewInterval,
			GracePeriod = GracePeriod,
			RetryInterval = TimeSpan.FromSeconds(1),
		});
		var sut = new MongoDbLeaderElection(_client, Resource, mongoOptions, electionOptions,
			NullLogger<MongoDbLeaderElection>.Instance, timeProvider: _clock);
		string? failure = null;
		sut.AcquisitionFailed += (_, e) => failure = $"{e.Reason}: {e.Exception}";
		await sut.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
		sut.IsLeader.ShouldBeTrue($"arrangement failed: the candidate never led. Acquisition reported: {failure ?? "nothing"}");
		return sut;
	}

	/// <summary>Advances the fake clock in small steps, letting timer continuations run between steps.</summary>
	private async Task AdvanceAsync(TimeSpan total, Func<bool> done)
	{
		var step = TimeSpan.FromMilliseconds(250);
		for (var elapsed = TimeSpan.Zero; elapsed < total && !done(); elapsed += step)
		{
			_clock.Advance(step);
			await Task.Delay(10);
		}
		await Task.Delay(50);
	}

	private static async Task PollAsync(Func<bool> condition)
	{
		var deadline = DateTime.UtcNow.AddSeconds(5);
		while (!condition() && DateTime.UtcNow < deadline) { await Task.Delay(10); }
	}
}
