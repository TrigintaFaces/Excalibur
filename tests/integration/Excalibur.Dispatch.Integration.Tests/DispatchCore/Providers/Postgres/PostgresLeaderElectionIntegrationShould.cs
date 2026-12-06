// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Reflection;

using Dapper;

using Excalibur.LeaderElection.Postgres;
using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;

using Npgsql;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Postgres;

[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.Data)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Component", "Platform")]
public sealed class PostgresLeaderElectionIntegrationShould : IntegrationTestBase
{
	private readonly PostgresFixture _fixture;

	public PostgresLeaderElectionIntegrationShould(PostgresFixture fixture)
	{
		_fixture = fixture;
	}

	[Fact]
	public async Task Leader_election_start_and_stop_acquires_and_releases_lock()
	{
		await using var election = CreateLeaderElection();

		// Observe both events through a signal rather than a bool read immediately after the await.
		// StopAsync does not join the notification drain: the guarantee contract states the events are
		// "delivered on a drain that DISPOSAL joins", and NotificationsCompleted settles only on
		// permanent disposal ("Stop and restart do not complete it"). So a flag read the instant
		// StopAsync returns is racing the drain -- it failed in CI at 21 ms while passing 65 of 65 arms
		// locally, including 8 runs under deliberate contention, which is the signature of a race that
		// is merely usually won. The bounded signal still asserts the property and fails if the event
		// never arrives; this is the idiom the shared conformance base uses for exactly this property
		// (StopAsync_RaisesLostLeadershipEvent) and the one three other arms in THIS file already use.
		var becameLeader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var lostLeadership = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		election.BecameLeader += (_, _) => becameLeader.TrySetResult();
		election.LostLeadership += (_, _) => lostLeadership.TrySetResult();

		await election.StartAsync(TestCancellationToken);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
				becameLeader.Task,
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(5)),
				cancellationToken: TestCancellationToken)
			;

		await election.StopAsync(TestCancellationToken);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
				lostLeadership.Task,
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(10)),
				cancellationToken: TestCancellationToken)
			;

		election.IsLeader.ShouldBeFalse();
		election.CurrentLeaderId.ShouldBeNull();
	}

	[Fact]
	public async Task Leader_election_dispose_while_started_is_safe()
	{
		var election = CreateLeaderElection();

		await election.StartAsync(TestCancellationToken);

		await Should.NotThrowAsync(() => election.DisposeAsync().AsTask());
	}

	[Fact]
	public async Task Leader_election_second_candidate_remains_follower_while_lock_is_held()
	{
		var sharedLockKey = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		await using var leader = CreateLeaderElection(lockKey: sharedLockKey);
		await using var follower = CreateLeaderElection(lockKey: sharedLockKey);
		var leaderAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		leader.BecameLeader += (_, _) => leaderAcquired.TrySetResult();

		await leader.StartAsync(TestCancellationToken);
		await follower.StartAsync(TestCancellationToken);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
				leaderAcquired.Task,
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(5)),
				cancellationToken: TestCancellationToken)
			;

		leader.IsLeader.ShouldBeTrue();
		follower.IsLeader.ShouldBeFalse();

		await follower.StopAsync(TestCancellationToken);
		await leader.StopAsync(TestCancellationToken);
	}

	[Fact]
	public async Task Leader_election_second_candidate_takes_leadership_after_primary_stops()
	{
		var sharedLockKey = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		await using var leader = CreateLeaderElection(lockKey: sharedLockKey);
		await using var follower = CreateLeaderElection(lockKey: sharedLockKey);
		var leaderAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var followerAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		leader.BecameLeader += (_, _) => leaderAcquired.TrySetResult();
		follower.BecameLeader += (_, _) => followerAcquired.TrySetResult();

		await leader.StartAsync(TestCancellationToken);
		await follower.StartAsync(TestCancellationToken);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
				leaderAcquired.Task,
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(5)),
				cancellationToken: TestCancellationToken)
			;

		leader.IsLeader.ShouldBeTrue();
		follower.IsLeader.ShouldBeFalse();

		await leader.StopAsync(TestCancellationToken);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
				followerAcquired.Task,
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(10)),
				cancellationToken: TestCancellationToken)
			;

		follower.IsLeader.ShouldBeTrue();
		await follower.StopAsync(TestCancellationToken);
	}

	[Fact]
	public async Task Leader_election_loses_leadership_when_connection_breaks_past_grace_period()
	{
		var sharedLockKey = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		var clock = new BrokenSessionClock();
		await using var leader = CreateLeaderElection(
			lockKey: sharedLockKey,
			renewInterval: TimeSpan.FromMilliseconds(100),
			gracePeriod: TimeSpan.FromMilliseconds(100), timeProvider: clock);
		var leaderAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var stoppedFromLoss = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
		leader.BecameLeader += (_, _) => leaderAcquired.TrySetResult();
		leader.LostLeadership += (_, _) => stoppedFromLoss.TrySetResult(leader.StopAsync(CancellationToken.None));
		await leader.StartAsync(TestCancellationToken);
		await leaderAcquired.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
		leader.IsLeader.ShouldBeTrue();
		leader.CurrentLeadership.ShouldNotBeNull();
		await clock.RenewalArmed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken);

		// Read the owned backend solely to inject the physical fault. Do not null an election
		// field: that would neither close the actual session nor exercise today's public protocol.
		var field = typeof(PostgresLeaderElection).GetField("_slot", BindingFlags.NonPublic | BindingFlags.Instance);
		field.ShouldNotBeNull();
		var slot = field.GetValue(leader).ShouldNotBeNull();
		var run = ReadOwnedProperty(slot, "Run");
		var kernel = ReadOwnedProperty(run, "Kernel");
		var tenure = ReadOwnedProperty(kernel, "Current");
		var attempt = ReadOwnedProperty(tenure, "OwnershipProof");
		var connection = ReadOwnedProperty(attempt, "Connection").ShouldBeOfType<NpgsqlConnection>();
		connection.State.ShouldBe(ConnectionState.Open);
		await connection.CloseAsync();
		connection.State.ShouldBe(ConnectionState.Closed, "the actual owned backend must be broken/closed, not merely forgotten by a field");

		// Definitive backend loss may demote before grace expires. Admit the real next probe
		// at100ms, strictly BEFORE the200ms local deadline: expiry alone cannot pass this arm.
		clock.Advance(TimeSpan.FromMilliseconds(100));
		await (await stoppedFromLoss.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken))
			.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
		leader.IsLeader.ShouldBeFalse();
		leader.CurrentLeadership.ShouldBeNull();
		await leader.StopAsync(TestCancellationToken);
	}

	private static object ReadOwnedProperty(object value, string name)
	{
		var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
		property.ShouldNotBeNull();
		return property.GetValue(value).ShouldNotBeNull();
	}

	private sealed class BrokenSessionClock : FakeTimeProvider
	{
		internal TaskCompletionSource RenewalArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			var timer = base.CreateTimer(callback, state, dueTime, period);
			if (dueTime == TimeSpan.FromMilliseconds(100)) { RenewalArmed.TrySetResult(); }
			return timer;
		}
	}

	private PostgresLeaderElection CreateLeaderElection(
		long? lockKey = null,
		TimeSpan? leaseDuration = null,
		TimeSpan? renewInterval = null,
		TimeSpan? gracePeriod = null, TimeProvider? timeProvider = null)
	{
		var pgOptions = new PostgresLeaderElectionOptions
		{
			ConnectionString = _fixture.ConnectionString,
			LockKey = lockKey ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			CommandTimeoutSeconds = 5
		};

		var electionOptions = new LeaderElectionOptions
		{
			LeaseDuration = leaseDuration ?? TimeSpan.FromSeconds(5),
			RenewInterval = renewInterval ?? TimeSpan.FromMilliseconds(200),
			GracePeriod = gracePeriod ?? TimeSpan.FromSeconds(2)
		};

		return new PostgresLeaderElection(
			Microsoft.Extensions.Options.Options.Create(pgOptions),
			Microsoft.Extensions.Options.Options.Create(electionOptions),
			EnabledTestLogger.Create<PostgresLeaderElection>(), timeProvider: timeProvider);
	}

}
