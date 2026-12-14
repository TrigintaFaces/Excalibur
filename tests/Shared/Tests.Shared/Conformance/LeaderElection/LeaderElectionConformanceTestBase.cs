// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.LeaderElection;
using Tests.Shared.Infrastructure;

namespace Tests.Shared.Conformance.LeaderElection;

/// <summary>
/// Base class for ILeaderElection conformance tests.
/// Implementations must provide concrete ILeaderElection instances for testing.
/// </summary>
/// <remarks>
/// <para>
/// This conformance test kit verifies that leader election implementations
/// correctly implement the ILeaderElection interface contract, including:
/// </para>
/// <list type="bullet">
///   <item>Lease acquisition and leadership assignment</item>
///   <item>Lease renewal while holding leadership</item>
///   <item>Lease release and leadership relinquishment</item>
///   <item>Leader change event notification</item>
///   <item>Concurrent contention between multiple candidates</item>
/// </list>
/// <para>
/// To create conformance tests for your own ILeaderElection implementation:
/// <list type="number">
///   <item>Inherit from LeaderElectionConformanceTestBase</item>
///   <item>Override CreateElectionAsync() to create an instance of your ILeaderElection implementation</item>
///   <item>Override CreateCompetingElectionAsync() to create a second competing instance</item>
///   <item>Override CleanupAsync() to properly clean up resources between tests</item>
/// </list>
/// </para>
/// </remarks>
[Trait("Category", "Conformance")]
[Trait("Component", "LeaderElection")]
public abstract class LeaderElectionConformanceTestBase : IAsyncLifetime
{
	/// <summary>
	/// The primary leader election instance under test.
	/// </summary>
	protected ILeaderElection Election { get; private set; } = null!;

	/// <inheritdoc/>
	public async ValueTask InitializeAsync()
	{
		Election = await CreateElectionAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		Exception? disposalFailure = null;
		try
		{
			// Election work borrows the clients and stores released by CleanupAsync.
			// Join it before disposing those resources, including after a failed test.
			if (Election is not null) { await Election.DisposeAsync().ConfigureAwait(false); }
		}
		catch (Exception error) { disposalFailure = error; }
		try { await CleanupAsync().ConfigureAwait(false); }
		catch (Exception cleanupFailure) when (disposalFailure is not null)
		{
			throw new AggregateException("Election disposal and fixture cleanup failed.", disposalFailure, cleanupFailure);
		}
		if (disposalFailure is not null)
		{
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(disposalFailure).Throw();
		}
	}

	/// <summary>
	/// Creates a new instance of the ILeaderElection implementation under test.
	/// </summary>
	/// <returns>A configured ILeaderElection instance.</returns>
	protected abstract Task<ILeaderElection> CreateElectionAsync();

	/// <summary>
	/// Creates a competing ILeaderElection instance for contention tests.
	/// Must target the same resource as the primary election.
	/// </summary>
	/// <returns>A configured competing ILeaderElection instance.</returns>
	protected abstract Task<ILeaderElection> CreateCompetingElectionAsync();

	/// <summary>
	/// Cleans up resources after each test.
	/// </summary>
	protected abstract Task CleanupAsync();

	/// <summary>
	/// Gets the maximum time to wait for leader election events.
	/// Override to increase for slower providers.
	/// </summary>
	protected virtual TimeSpan EventTimeout => TimeSpan.FromSeconds(10);

	#region Interface Implementation Tests

	[Fact]
	public void Election_ShouldImplementILeaderElection()
	{
		// Assert
		_ = Election.ShouldBeAssignableTo<ILeaderElection>();
	}

	[Fact]
	public void CandidateId_ShouldReturnNonEmptyString()
	{
		// Assert
		Election.CandidateId.ShouldNotBeNullOrWhiteSpace();
	}

	#endregion Interface Implementation Tests

	#region AcquireLease Tests

	[Fact]
	public async Task StartAsync_AcquiresLeadership_WhenNoCompetition()
	{
		// Act
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert - Wait for leadership to be acquired
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);
		Election.IsLeader.ShouldBeTrue("Should become leader when there is no competition");
		Election.CurrentLeaderId.ShouldBe(Election.CandidateId);
	}

	[Fact]
	public async Task StartAsync_RaisesBecameLeaderEvent()
	{
		// Arrange
		var becameLeaderRaised = new TaskCompletionSource<LeaderElectionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
		Election.BecameLeader += (_, args) => becameLeaderRaised.TrySetResult(args);

		// Act
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert
		var args = await WaitHelpers.AwaitSignalAsync(
			becameLeaderRaised.Task,
			EventTimeout,
			pollInterval: TimeSpan.FromMilliseconds(25),
			cancellationToken: CancellationToken.None).ConfigureAwait(false);
		args.ShouldNotBeNull("BecameLeader event should have been raised");
		args.CandidateId.ShouldBe(Election.CandidateId);
	}

	[Fact]
	public async Task StartAsync_RaisesLeaderChangedEvent()
	{
		// Arrange
		var leaderChangedRaised = new TaskCompletionSource<LeaderChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
		Election.LeaderChanged += (_, args) => leaderChangedRaised.TrySetResult(args);

		// Act
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert
		var args = await WaitHelpers.AwaitSignalAsync(
			leaderChangedRaised.Task,
			EventTimeout,
			pollInterval: TimeSpan.FromMilliseconds(25),
			cancellationToken: CancellationToken.None).ConfigureAwait(false);
		args.ShouldNotBeNull("LeaderChanged event should have been raised");
		args.NewLeaderId.ShouldBe(Election.CandidateId);
	}

	[Fact]
	public async Task StartAsync_IsIdempotent()
	{
		// Act - Start twice
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		// Second start should not throw
		await Should.NotThrowAsync(
			() => Election.StartAsync(CancellationToken.None)).ConfigureAwait(false);

		Election.IsLeader.ShouldBeTrue();
	}

	#endregion AcquireLease Tests

	#region RenewLease Tests

	[Fact]
	public async Task Leader_MaintainsLeadership_OverTime()
	{
		// Arrange
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		// Act - hold leadership for a bounded stability window.
		await WaitHelpers.AwaitSignalAsync(
			Task.Delay(TimeSpan.FromSeconds(3)),
			EventTimeout,
			pollInterval: TimeSpan.FromMilliseconds(25),
			cancellationToken: CancellationToken.None).ConfigureAwait(false);

		// Assert - Should still be leader after renewals
		Election.IsLeader.ShouldBeTrue("Should maintain leadership through lease renewals");
		Election.CurrentLeaderId.ShouldBe(Election.CandidateId);
	}

	[Fact]
	public async Task Leader_DoesNotRaiseLostLeadership_WhileRenewing()
	{
		// Arrange
		var lostLeadership = false;
		Election.LostLeadership += (_, _) => lostLeadership = true;

		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		// Act - hold leadership through a bounded stability window.
		await WaitHelpers.AwaitSignalAsync(
			Task.Delay(TimeSpan.FromSeconds(3)),
			EventTimeout,
			pollInterval: TimeSpan.FromMilliseconds(25),
			cancellationToken: CancellationToken.None).ConfigureAwait(false);

		// Assert
		lostLeadership.ShouldBeFalse("Should not lose leadership while actively renewing");
	}

	#endregion RenewLease Tests

	#region ReleaseLease Tests

	[Fact]
	public async Task StopAsync_RelinquishesLeadership()
	{
		// Arrange
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		// Act
		await Election.StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert
		Election.IsLeader.ShouldBeFalse("Should no longer be leader after stopping");
	}

	[Fact]
	public async Task StopAsync_RaisesLostLeadershipEvent()
	{
		// Arrange
		var lostLeadershipRaised = new TaskCompletionSource<LeaderElectionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
		Election.LostLeadership += (_, args) => lostLeadershipRaised.TrySetResult(args);

		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		// Act
		await Election.StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert
		var args = await WaitHelpers.AwaitSignalAsync(
			lostLeadershipRaised.Task,
			EventTimeout,
			pollInterval: TimeSpan.FromMilliseconds(25),
			cancellationToken: CancellationToken.None).ConfigureAwait(false);
		args.ShouldNotBeNull("LostLeadership event should have been raised");
		args.CandidateId.ShouldBe(Election.CandidateId);
	}

	[Fact]
	public async Task StopAsync_IsIdempotent()
	{
		// Arrange
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		// Act - Stop twice
		await Election.StopAsync(CancellationToken.None).ConfigureAwait(false);
		await Should.NotThrowAsync(
			() => Election.StopAsync(CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task StopAsync_BeforeStart_DoesNotThrow()
	{
		// Act & Assert - Stop without starting should not throw
		await Should.NotThrowAsync(
			() => Election.StopAsync(CancellationToken.None)).ConfigureAwait(false);
	}

	#endregion ReleaseLease Tests

	#region LeaderChange Tests

	[Fact]
	public async Task LeaderChange_NewCandidateBecomesLeader_WhenCurrentLeaderStops()
	{
		// Arrange
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		await using var competitor = await CreateCompetingElectionAsync().ConfigureAwait(false);
		await competitor.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// Act - Primary leader stops
		await Election.StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert - Competitor should eventually become leader
		await AwaitConditionAsync(() => competitor.IsLeader, EventTimeout).ConfigureAwait(false);
		competitor.IsLeader.ShouldBeTrue("Competitor should become leader after primary stops");
		competitor.CurrentLeaderId.ShouldBe(competitor.CandidateId);
	}

	[Fact]
	public async Task LeaderChange_CompetitorReceivesLeaderChangedEvent()
	{
		// Arrange
		await using var competitor = await CreateCompetingElectionAsync().ConfigureAwait(false);
		// ConcurrentQueue, not List: the handler runs on the election's notification worker while this
		// test thread reads the collection, so a List here is mutated and enumerated from two threads.
		var leaderChangedEvents = new ConcurrentQueue<LeaderChangedEventArgs>();
		competitor.LeaderChanged += (_, args) => leaderChangedEvents.Enqueue(args);

		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		await AwaitConditionAsync(() => Election.IsLeader, EventTimeout).ConfigureAwait(false);

		await competitor.StartAsync(CancellationToken.None).ConfigureAwait(false);

		// Act - Primary leader stops
		await Election.StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert
		// Leadership STATE and event DELIVERY advance independently: the notification is dispatched on
		// the election's own notification worker, so the competitor can already report itself leader
		// while its LeaderChanged callback has not yet run. This arm waited on the state and then
		// asserted the event collection immediately, which bounds the wait on the wrong thing -- it
		// passed on an idle machine and failed whenever the suite ran under load. Wait for the
		// property being asserted, and keep the original message so a real absence still reads clearly.
		await AwaitConditionAsync(() => competitor.IsLeader, EventTimeout).ConfigureAwait(false);
		(await WaitHelpers.WaitUntilAsync(
			() => !leaderChangedEvents.IsEmpty,
			EventTimeout,
			TimeSpan.FromMilliseconds(25),
			CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue(
			"LeaderChanged should have been raised on competitor");
	}

	#endregion LeaderChange Tests

	#region ConcurrentContention Tests

	[Fact]
	public async Task ConcurrentContention_OnlyOneLeader()
	{
		// Arrange
		const int competitorCount = 3;
		var competitors = new List<ILeaderElection> { Election };

		for (int i = 0; i < competitorCount; i++)
		{
			competitors.Add(await CreateCompetingElectionAsync().ConfigureAwait(false));
		}

		try
		{
			// Act - Start all concurrently
			var startTasks = competitors.Select(c =>
				c.StartAsync(CancellationToken.None));
			await Task.WhenAll(startTasks).ConfigureAwait(false);

			// Wait for leadership to stabilize
			await AwaitConditionAsync(
				() => competitors.Any(c => c.IsLeader),
				EventTimeout).ConfigureAwait(false);

			// Assert - Exactly one leader
			var leaderCount = competitors.Count(c => c.IsLeader);
			leaderCount.ShouldBe(1, "Exactly one candidate should be leader");
		}
		finally
		{
			// Cleanup all competitors (except Election which is handled by DisposeAsync)
			foreach (var competitor in competitors.Skip(1))
			{
				await competitor.StopAsync(CancellationToken.None).ConfigureAwait(false);
				await competitor.DisposeAsync().ConfigureAwait(false);
			}
		}
	}

	[Fact]
	/// <remarks>
	/// VIRTUAL because <c>CurrentLeaderId</c> is a best-effort property, not a guarantee. It is guaranteed
	/// non-null only while the instance being asked is itself the leader; whether any OTHER instance can
	/// name the leader depends on how the provider arbitrates. A provider that elects by advisory lock
	/// learns only true or false when it fails to acquire -- the lock carries no owner identity -- so a
	/// follower has nothing to report and this arm asserts a property the contract does not promise.
	///
	/// Such a provider overrides this arm to assert the guaranteed half instead. It does NOT skip it: a
	/// skipped arm proves nothing and reads as covered, which is the failure this kit exists to prevent.
	/// </remarks>
	public virtual async Task ConcurrentContention_AllCandidatesAgreeOnLeader()
	{
		// Arrange
		var competitors = new List<ILeaderElection> { Election };

		for (int i = 0; i < 2; i++)
		{
			competitors.Add(await CreateCompetingElectionAsync().ConfigureAwait(false));
		}

		try
		{
			// Act
			var startTasks = competitors.Select(c =>
				c.StartAsync(CancellationToken.None));
			await Task.WhenAll(startTasks).ConfigureAwait(false);

			await AwaitConditionAsync(
				() => competitors.Any(c => c.IsLeader),
				EventTimeout).ConfigureAwait(false);

			// Wait until all candidates observe the same leader.
			await AwaitConditionAsync(
				() =>
				{
					var leaderIds = competitors
						.Where(c => c.CurrentLeaderId is not null)
						.Select(c => c.CurrentLeaderId)
						.Distinct()
						.ToList();
					return leaderIds.Count == 1 && competitors.All(c => c.CurrentLeaderId is not null);
				},
				EventTimeout).ConfigureAwait(false);

			// Assert - All agree on who the leader is
			var leaderIds = competitors
				.Where(c => c.CurrentLeaderId is not null)
				.Select(c => c.CurrentLeaderId)
				.Distinct()
				.ToList();

			leaderIds.Count.ShouldBe(1, "All candidates should agree on the same leader");
		}
		finally
		{
			foreach (var competitor in competitors.Skip(1))
			{
				await competitor.StopAsync(CancellationToken.None).ConfigureAwait(false);
				await competitor.DisposeAsync().ConfigureAwait(false);
			}
		}
	}

	#endregion ConcurrentContention Tests

	#region Health Reporting Tests

	// These arms exist because this base contained NO occurrence of "health" while
	// IHealthBasedLeaderElection had five implementations, three of which had diverged
	// behaviourally without anything noticing. The substitution property had no mechanism here.
	//
	// WHAT THESE ARMS CAN AND CANNOT ASSERT. The providers legitimately differ on what a health
	// report DOES: a candidate that never started gets a durable row on the relational providers
	// (health is keyed by candidate, not by leadership) and has nowhere to put one in memory. So the
	// base cannot assert a single outcome per state without forcing one provider to lie. What it
	// asserts instead are the properties that hold for EVERY implementation, which is exactly what a
	// conformance base is for.
	//
	// The gate on each arm is a TYPE TEST against the real object, never a declared bool. A provider
	// that genuinely implements IHealthBasedLeaderElection therefore cannot opt out, and a provider
	// that does not implement it cannot be mis-declared as supporting health. That removes the
	// mis-declaration failure a `SupportsHealth => true/false` override would reintroduce.

	/// <summary>
	/// A health report never reports <see cref="HealthUpdateOutcome.Unknown"/>, in any lifecycle state.
	/// </summary>
	/// <remarks>
	/// Unknown is the zero value and exists so that a default-constructed or lazily-mocked result cannot
	/// read as success. No real provider may ever produce it: doing so means a code path returned without
	/// deciding what it did. This is the arm that catches a refusal path added later with no outcome
	/// assigned, which is the defect the enum was introduced to make impossible to ship silently.
	/// </remarks>
	[Fact]
	public async Task UpdateHealth_NeverReportsUnknown_InAnyLifecycleState()
	{
		if (Election is not IHealthBasedLeaderElection health) { return; }

		// Never started.
		var beforeStart = await health.UpdateHealthAsync(true, null, CancellationToken.None).ConfigureAwait(false);
		beforeStart.ShouldNotBe(HealthUpdateOutcome.Unknown,
			"a never-started candidate must still report what the call did, not the default");

		// Started.
		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		var afterStart = await health.UpdateHealthAsync(true, null, CancellationToken.None).ConfigureAwait(false);
		afterStart.ShouldNotBe(HealthUpdateOutcome.Unknown, "a running candidate must report what the call did");

		// Stopped.
		await Election.StopAsync(CancellationToken.None).ConfigureAwait(false);
		var afterStop = await health.UpdateHealthAsync(true, null, CancellationToken.None).ConfigureAwait(false);
		afterStop.ShouldNotBe(HealthUpdateOutcome.Unknown, "a stopped candidate must report what the call did");
	}

	/// <summary>
	/// When a provider reports <see cref="HealthUpdateOutcome.Applied"/>, the report is observable.
	/// </summary>
	/// <remarks>
	/// The LIVENESS half of the outcome contract, and the arm that fails when a provider returns Applied
	/// without publishing anything. Asserting only that refusals are reported would be satisfied by a
	/// provider that refuses everything; this is what makes Applied mean something. Scoped to the
	/// candidates a provider can observe, which is what GetCandidateHealthAsync promises — so a provider
	/// that answers NotLeader is not held to it, because on that provider the report genuinely was not
	/// published.
	/// </para>
	/// <para>
	/// IT ASSERTS THE REPORT'S OWN METADATA, not that the candidate is present, and the first version of
	/// this arm got that wrong. Asserting presence is a PROXY: a candidate is already in the health map
	/// after StartAsync on at least one provider, so "this candidate is observable" is true whether or not
	/// the report published anything. Measured — a mutant returning Applied while skipping the write
	/// PASSED that version. A value only this call could have produced is the requirement; presence is
	/// merely correlated with it.
	/// </para>
	/// <para>
	/// The mutant that reddens this arm: return Applied from the publishing path without performing the
	/// write. Re-run it before trusting this comment.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task UpdateHealth_AppliedMeansTheReportIsObservable()
	{
		if (Election is not IHealthBasedLeaderElection health) { return; }

		// A value only THIS call could have produced, so presence-from-StartAsync cannot satisfy the arm.
		var probe = $"probe-{Guid.NewGuid():N}";
		var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["conformance_probe"] = probe };

		await Election.StartAsync(CancellationToken.None).ConfigureAwait(false);
		var outcome = await health.UpdateHealthAsync(true, metadata, CancellationToken.None).ConfigureAwait(false);

		if (outcome != HealthUpdateOutcome.Applied) { return; }

		var candidates = await health.GetCandidateHealthAsync(CancellationToken.None).ConfigureAwait(false);
		var mine = candidates.SingleOrDefault(
			candidate => string.Equals(candidate.CandidateId, Election.CandidateId, StringComparison.Ordinal));
		mine.ShouldNotBeNull("Applied means the report was published, so this candidate must be observable");
		mine.Metadata.ShouldNotBeNull("a published report carries the metadata it was given");
		mine.Metadata!.ShouldContainKeyAndValue("conformance_probe", probe,
			"Applied must mean THIS report was published, not merely that the candidate is known");
	}

	/// <summary>
	/// A disposed election throws <see cref="ObjectDisposedException"/> from a health report.
	/// </summary>
	/// <remarks>
	/// Every implementation must agree here, and one did not: the in-memory provider returned success
	/// after disposal because its disposed check sat below a producer gate that disposal itself seals, so
	/// the call never reached a disposed check at all. That provider is the one a consumer reaches for to
	/// test their own probe loop, so a loop written as <c>catch (ObjectDisposedException) { break; }</c>
	/// had an unreachable exit arm and spun after disposal while their own test passed. The arm runs
	/// against a second instance so the fixture's own disposal is unaffected.
	/// </remarks>
	[Fact]
	public async Task UpdateHealth_ThrowsObjectDisposed_AfterDisposal()
	{
		if (Election is not IHealthBasedLeaderElection) { return; }

		var competitor = await CreateCompetingElectionAsync().ConfigureAwait(false);
		if (competitor is not IHealthBasedLeaderElection competingHealth)
		{
			await competitor.DisposeAsync().ConfigureAwait(false);
			return;
		}

		await competitor.DisposeAsync().ConfigureAwait(false);

		_ = await Should.ThrowAsync<ObjectDisposedException>(
			async () => await competingHealth.UpdateHealthAsync(true, null, CancellationToken.None).ConfigureAwait(false))
			.ConfigureAwait(false);
	}

	#endregion Health Reporting Tests

	#region Helper Methods

	/// <summary>
	/// Polls until a condition is true or timeout is reached.
	/// </summary>
	protected static async Task AwaitConditionAsync(Func<bool> condition, TimeSpan timeout)
	{
		var observed = await WaitHelpers.WaitUntilAsync(
			condition,
			timeout,
			TimeSpan.FromMilliseconds(25),
			CancellationToken.None).ConfigureAwait(false);
		observed.ShouldBeTrue($"Condition should have been observed within {timeout}.");
	}

	#endregion Helper Methods
}
