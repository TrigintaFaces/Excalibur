// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Abstract base class for ILeaderElection conformance testing.
/// </summary>
/// <remarks>
/// <para>
/// Inherit from this class and implement <see cref="CreateElection"/> to verify that
/// your leader election implementation conforms to the ILeaderElection contract.
/// </para>
/// <para>
/// The test kit verifies core leader election operations including lifecycle management,
/// leadership acquisition, multi-candidate contention, event firing, and property behavior.
/// </para>
/// <para>
/// <strong>Two rules govern every arm here, because the contract is narrower than it first reads.</strong>
/// </para>
/// <para>
/// <strong>Acquisition is eventual, so leadership is only ever read after awaiting it.</strong>
/// <see cref="ILeaderElection.StartAsync"/> promises that the instance <em>starts participating</em> — not
/// that it has won. A provider is free to acquire inside <c>StartAsync</c> or to return once a background
/// loop is running and acquire a round trip later; both conform. An arm that reads
/// <see cref="ILeaderElection.IsLeader"/> on the statement after <c>StartAsync</c> therefore tests which
/// side of a round trip the reader happened to land on, and it encodes one provider's timing as the
/// contract. Arms here poll to a deadline instead — see <see cref="WaitUntilAsync"/>.
/// </para>
/// <para>
/// <strong><see cref="ILeaderElection.CurrentLeaderId"/> is asserted only on the instance that holds
/// leadership.</strong> It is guaranteed non-null there and best-effort everywhere else: a provider that
/// arbitrates through a primitive carrying no owner identity — an advisory lock answering only true or
/// false to the instance attempting it — has nothing to report to a follower and returns
/// <see langword="null"/>. That is conforming, not a bug, so <see langword="null"/> on a follower means
/// <em>unknown</em> and never <em>no leader</em>. What a follower may not do is name an instance that is
/// not the leader, and that is what the contention arms check.
/// </para>
/// <para>
/// <strong>CRITICAL:</strong> Each test uses a unique resource name to avoid static state
/// contamination between tests. The <see cref="GenerateResourceName"/> method provides
/// unique resource names for test isolation.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public class RedisLeaderElectionConformanceTests : LeaderElectionConformanceTestKit
/// {
///     private readonly RedisFixture _fixture;
///
///     protected override ILeaderElection CreateElection(string resourceName, string? candidateId) =>
///         new RedisLeaderElection(
///             resourceName,
///             Options.Create(new LeaderElectionOptions { InstanceId = candidateId ?? GenerateCandidateId() }),
///             _fixture.ConnectionMultiplexer,
///             NullLogger&lt;RedisLeaderElection&gt;.Instance);
///
///     protected override async Task CleanupAsync() =>
///         await _fixture.CleanupAsync();
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
	Justification = "Test method naming convention")]
public abstract class LeaderElectionConformanceTestKit : ConformanceTestKit
{
	private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

	/// <summary>
	/// Gets the timeout for event verification.
	/// </summary>
	/// <value>The timeout duration for waiting on events.</value>
	protected virtual TimeSpan EventTimeout => TimeSpan.FromSeconds(5);

	/// <summary>
	/// Gets how long an incumbent leader is observed before a challenger is accepted as excluded.
	/// </summary>
	/// <value>The observation window for the contention arms.</value>
	/// <remarks>
	/// This bounds a negative wait — the arm is proving that a second candidate does <em>not</em> acquire —
	/// so it is spent in full on every run and is deliberately shorter than <see cref="EventTimeout"/>.
	/// Raise it for a provider whose acquisition retry is slower than this window, or the arm will conclude
	/// exclusion from a challenger that had simply not tried yet.
	/// </remarks>
	protected virtual TimeSpan ContentionSettleWindow => TimeSpan.FromSeconds(1);

	/// <summary>
	/// Gets how long a suspended candidate is observed before its suspension is accepted as holding.
	/// </summary>
	/// <value>The observation window for the health-suspension arm.</value>
	/// <remarks>
	/// Must exceed the provider's acquisition retry interval, or the arm concludes suspension from a
	/// candidate that had simply not retried yet — the shape that makes a negative arm vacuous. It also
	/// bounds the positive half (a candidate that reports healthy must compete again), so a provider whose
	/// retry is slower than this raises it rather than overriding one side.
	/// </remarks>
	protected virtual TimeSpan HealthSuspensionObservationWindow => TimeSpan.FromSeconds(5);

	/// <summary>
	/// Gets the number of candidates started simultaneously by the concurrent-contention arm.
	/// </summary>
	/// <value>The candidate count; must be at least two for the arm to contend at all.</value>
	protected virtual int ConcurrentCandidateCount => 4;

	/// <summary>
	/// Creates a fresh leader election instance for testing.
	/// </summary>
	/// <param name="resourceName">The name of the resource to elect a leader for.</param>
	/// <param name="candidateId">Optional candidate identifier. If not provided, a unique ID is generated.</param>
	/// <returns>An ILeaderElection implementation to test.</returns>
	protected abstract ILeaderElection CreateElection(string resourceName, string? candidateId);

	/// <summary>
	/// Optional cleanup after each test.
	/// </summary>
	/// <returns>A task representing the cleanup operation.</returns>
	protected virtual Task CleanupAsync() => Task.CompletedTask;

	/// <summary>
	/// Clears residual election state before an arm runs. Defaults to <see cref="CleanupAsync"/>.
	/// </summary>
	/// <returns>A task that completes when no lease from a previous arm remains.</returns>
	/// <remarks>
	/// <para>
	/// Invoked once at the START of each arm rather than around each election, because an arm that
	/// contends two candidates for one resource would otherwise reset between them and delete the lease
	/// the first candidate had just taken — turning a contention arm into a test of nothing.
	/// </para>
	/// <para>
	/// Resetting before an arm is what makes the arm independent; resetting only afterwards makes every
	/// arm's starting state a function of whether its predecessor finished cleanly. Arms here also use a
	/// freshly generated resource name, so this is defence in depth rather than the sole isolation.
	/// </para>
	/// </remarks>
	protected virtual Task ResetDataAsync() => CleanupAsync();

	/// <summary>
	/// Generates a unique resource name for test isolation.
	/// </summary>
	/// <remarks>
	/// <para>
	/// CRITICAL: InMemoryLeaderElection uses static dictionaries keyed by resource name.
	/// Each test MUST use a unique resource name to prevent cross-test contamination.
	/// </para>
	/// </remarks>
	/// <returns>A unique resource name.</returns>
	protected virtual string GenerateResourceName() =>
		$"test-resource-{Guid.NewGuid():N}";

	/// <summary>
	/// Generates a unique candidate ID for test isolation.
	/// </summary>
	/// <returns>A unique candidate identifier.</returns>
	protected virtual string GenerateCandidateId() =>
		$"candidate-{Guid.NewGuid():N}";

	#region Helpers

	/// <summary>
	/// Polls a condition to a deadline.
	/// </summary>
	/// <param name="condition">The condition to observe.</param>
	/// <param name="timeout">How long to keep observing before giving up.</param>
	/// <returns><see langword="true"/> if the condition was observed within the timeout; otherwise <see langword="false"/>.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="condition"/> is null.</exception>
	/// <remarks>
	/// Returns a result rather than throwing, because a timeout is the expected outcome of the arms that
	/// prove something does <em>not</em> happen. Arms asserting that leadership <em>is</em> acquired call
	/// <see cref="AwaitLeadershipAsync"/>, which turns the timeout into a failure with the reason attached.
	/// </remarks>
	protected static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
	{
		ArgumentNullException.ThrowIfNull(condition);

		var start = TimeProvider.System.GetTimestamp();

		while (!condition())
		{
			if (TimeProvider.System.GetElapsedTime(start) >= timeout)
			{
				return false;
			}

			await Task.Delay(PollInterval, CancellationToken.None).ConfigureAwait(false);
		}

		return true;
	}

	/// <summary>
	/// Waits until an instance holds leadership, failing the arm if it never does.
	/// </summary>
	/// <param name="election">The instance expected to acquire leadership.</param>
	/// <param name="because">What the arm was relying on leadership for, used in the failure message.</param>
	/// <returns>A task that completes once leadership is observed.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="election"/> is null.</exception>
	protected async Task AwaitLeadershipAsync(ILeaderElection election, string because)
	{
		ArgumentNullException.ThrowIfNull(election);

		if (!await WaitUntilAsync(() => election.IsLeader, EventTimeout).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				$"{because} Waited {EventTimeout} for '{election.CandidateId}' to acquire leadership and it never did.");
		}
	}

	/// <summary>
	/// Stops and disposes every election an arm created.
	/// </summary>
	/// <param name="elections">The elections to tear down, in order.</param>
	/// <returns>A task that completes once all have been released.</returns>
	/// <remarks>
	/// <see cref="ILeaderElection"/> derives from <see cref="IAsyncDisposable"/>, so disposal is awaited
	/// rather than attempted through an <see cref="IDisposable"/> cast — a provider that implements only
	/// the async form would otherwise be left holding its lease and its connection for the rest of the run.
	/// </remarks>
	protected static async Task StopAndDisposeAsync(params ILeaderElection[] elections)
	{
		ArgumentNullException.ThrowIfNull(elections);

		foreach (var election in elections)
		{
			await election.StopAsync(CancellationToken.None).ConfigureAwait(false);
			await election.DisposeAsync().ConfigureAwait(false);
		}
	}

	#endregion Helpers

	#region Lifecycle Tests

	/// <summary>
	/// Verifies that StartAsync initiates participation and leadership follows for an uncontended candidate.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The liveness half of the contract: an election that elects nobody violates nothing a safety
	/// assertion can see, so the arm that catches an inert provider is this one.
	/// </remarks>
	public virtual async Task StartAsync_ShouldInitiateParticipation()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"A single uncontended candidate must eventually become leader after StartAsync.")
				.ConfigureAwait(false);
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that StopAsync ends election participation and relinquishes leadership.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task StopAsync_ShouldRelinquishLeadership()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"The candidate must hold leadership before StopAsync can be shown to relinquish it.")
				.ConfigureAwait(false);

			await election.StopAsync(CancellationToken.None).ConfigureAwait(false);

			// StopAsync's postcondition is delivered by the awaited task, so this read is not a race.
			if (election.IsLeader)
			{
				throw new TestFixtureAssertionException(
					"Should not be leader after StopAsync");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that StartAsync can be called after StopAsync to restart participation.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task StartAsync_AfterStop_ShouldRestartElection()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);
			await AwaitLeadershipAsync(election, "Should acquire leadership after the first StartAsync.")
				.ConfigureAwait(false);

			await election.StopAsync(CancellationToken.None).ConfigureAwait(false);
			if (election.IsLeader)
			{
				throw new TestFixtureAssertionException(
					"Should not be leader after StopAsync");
			}

			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);
			await AwaitLeadershipAsync(
				election,
				"Should reacquire leadership after restarting; a stopped election that cannot restart is "
				+ "indistinguishable from one that never participates.")
				.ConfigureAwait(false);
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	#endregion Lifecycle Tests

	#region Single-Candidate Leadership Tests

	/// <summary>
	/// Verifies that a single candidate becomes leader after starting.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task StartAsync_SingleCandidate_ShouldBecomeLeader()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"Single candidate should become leader after StartAsync.")
				.ConfigureAwait(false);
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that IsLeader is false before starting and true once a single candidate has acquired.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task StartAsync_SingleCandidate_IsLeaderShouldBeTrue()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			// Read before StartAsync, where nothing is in flight and the value cannot be a race.
			if (election.IsLeader)
			{
				throw new TestFixtureAssertionException(
					"Should not be leader before StartAsync");
			}

			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"IsLeader should become true after a single candidate starts.")
				.ConfigureAwait(false);
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// A CONFIGURED identity is the identity the election competes under.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// Every other arm in this kit compares the election's own <c>CandidateId</c> against what the store
	/// reports, so a provider that invents its own identity and then uses it consistently passes all of
	/// them. This arm is the one that fails: it asserts that the identity a CONSUMER configured is the one
	/// actually used.
	/// </para>
	/// <para>
	/// It exists because one provider declared a second option of its own and read only that, so a
	/// consumer who configured the abstraction's property competed under an identity nobody chose. That
	/// matters beyond tidiness: the candidate identity is what a lease holder is written from and compared
	/// against, so the whole fencing argument is stated over it, and an instance that cannot predict its
	/// own identity cannot recognise its own prior tenure after a restart.
	/// </para>
	/// </remarks>
	public virtual async Task StartAsync_ShouldCompeteUnderTheConfiguredIdentity()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var configured = GenerateCandidateId();
		var election = CreateElection(GenerateResourceName(), configured);

		if (election.CandidateId != configured)
		{
			throw new TestFixtureAssertionException(
				$"An election configured with the identity '{configured}' competes as "
				+ $"'{election.CandidateId}' instead. The configured identity is not a hint: it is what "
				+ "the lease holder is written from, so a provider that substitutes its own leaves the "
				+ "consumer unable to predict or recognise its own tenure. A provider reading a "
				+ "different option than the abstraction's is the usual cause.");
		}

		await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

		try
		{
			// LIVENESS: the configured identity must be usable, not merely stored. A provider that
			// recorded it and then could not acquire under it would satisfy the check above.
			await AwaitLeadershipAsync(
				election,
				"A candidate competing under a configured identity must still be able to acquire.")
				.ConfigureAwait(false);

			if (election.CurrentLeaderId != configured)
			{
				throw new TestFixtureAssertionException(
					$"The store reports '{election.CurrentLeaderId}' as leader while the configured "
					+ $"identity is '{configured}'. The identity reached the election object but not the "
					+ "store, so a second instance comparing holders cannot match it.");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that a leader names itself through CurrentLeaderId.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// This is the half of <see cref="ILeaderElection.CurrentLeaderId"/> the contract guarantees: it is
	/// non-null while the instance being asked is itself the leader. It is read only after leadership has
	/// been observed, so an empty value here is a provider that leads without publishing its own identity —
	/// not a provider that had not acquired yet.
	/// </remarks>
	public virtual async Task StartAsync_SingleCandidate_CurrentLeaderIdShouldMatchCandidateId()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"CurrentLeaderId is guaranteed only while this instance leads, so the arm waits for that first.")
				.ConfigureAwait(false);

			if (election.CurrentLeaderId != election.CandidateId)
			{
				throw new TestFixtureAssertionException(
					$"A leader must name itself through CurrentLeaderId. Expected: {election.CandidateId}, Actual: {election.CurrentLeaderId}");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	#endregion Single-Candidate Leadership Tests

	#region Multi-Candidate Tests

	/// <summary>
	/// Verifies that only one candidate leads when two candidates contend for one resource.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The candidates start in sequence here, which cannot produce the interleaving that breaks mutual
	/// exclusion — see <see cref="ConcurrentContention_ExactlyOneLeader"/> for the arm that can. Both arms
	/// assert that <em>someone</em> leads before counting, so a provider that returns nothing to anybody
	/// fails rather than passing on an empty set.
	/// </remarks>
	public virtual async Task MultipleCandidate_OnlyOneBecomesLeader()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();

		var election1 = CreateElection(resourceName, "candidate-1");
		var election2 = CreateElection(resourceName, "candidate-2");
		var candidates = new[] { election1, election2 };

		try
		{
			await election1.StartAsync(CancellationToken.None).ConfigureAwait(false);
			await election2.StartAsync(CancellationToken.None).ConfigureAwait(false);

			if (!await WaitUntilAsync(() => Array.Exists(candidates, c => c.IsLeader), EventTimeout).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					$"No candidate acquired leadership within {EventTimeout}. An election that elects nobody "
					+ "satisfies mutual exclusion and is still broken.");
			}

			var leaders = Array.FindAll(candidates, c => c.IsLeader);

			if (leaders.Length != 1)
			{
				throw new TestFixtureAssertionException(
					$"Expected exactly 1 leader, found {leaders.Length}: {string.Join(", ", leaders.Select(l => l.CandidateId))}");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election1, election2).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that a reported CurrentLeaderId names the instance that actually holds leadership.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A follower is not required to name the leader at all. Leader discovery is an optional capability:
	/// a provider arbitrating through a primitive that carries no owner identity learns only whether it
	/// won, so it has nothing to report and returns <see langword="null"/>, which callers must read as
	/// <em>unknown</em>. Requiring every candidate to agree on a non-null value would fail those providers
	/// for conforming.
	/// </para>
	/// <para>
	/// What the contract does forbid is naming the wrong instance. So the arm requires the leader to name
	/// itself, and requires every follower's answer to be either <see langword="null"/> or that same
	/// identity — never a third value, and never an instance that is not leading.
	/// </para>
	/// </remarks>
	public virtual async Task MultipleCandidate_ReportedLeaderIdShouldNameTheLeader()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();

		var election1 = CreateElection(resourceName, "candidate-1");
		var election2 = CreateElection(resourceName, "candidate-2");
		var candidates = new[] { election1, election2 };

		try
		{
			await election1.StartAsync(CancellationToken.None).ConfigureAwait(false);
			await election2.StartAsync(CancellationToken.None).ConfigureAwait(false);

			if (!await WaitUntilAsync(() => Array.Exists(candidates, c => c.IsLeader), EventTimeout).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					$"No candidate acquired leadership within {EventTimeout}, so there was no leader for "
					+ "CurrentLeaderId to name.");
			}

			var leader = Array.Find(candidates, c => c.IsLeader)!;

			if (leader.CurrentLeaderId != leader.CandidateId)
			{
				throw new TestFixtureAssertionException(
					$"The leader must name itself through CurrentLeaderId. Expected: {leader.CandidateId}, Actual: {leader.CurrentLeaderId}");
			}

			foreach (var follower in candidates.Where(c => !ReferenceEquals(c, leader)))
			{
				var reported = follower.CurrentLeaderId;

				// null is "unknown", which is conforming for a provider whose primitive carries no owner
				// identity. A non-null value is a claim, and the claim must be the actual leader.
				if (reported is not null && reported != leader.CandidateId)
				{
					throw new TestFixtureAssertionException(
						$"Candidate '{follower.CandidateId}' reports '{reported}' as leader, but leadership is held "
						+ $"by '{leader.CandidateId}'. A follower may report null for unknown; it may not name a "
						+ "non-leader.");
				}
			}
		}
		finally
		{
			await StopAndDisposeAsync(election1, election2).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that an incumbent leader keeps leadership and excludes a candidate that starts against it.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This arm does not require the first candidate to <em>start</em> first — start order is not part of
	/// the contract, and no provider owes first-come-first-served arbitration. It waits for one candidate
	/// to actually hold leadership, and only then starts the second, which is what makes the first an
	/// incumbent rather than merely the earlier caller.
	/// </para>
	/// <para>
	/// Two properties are then checked over the settle window: the challenger never leads while the
	/// incumbent does (safety), and the incumbent is not displaced while it is running and renewing
	/// (liveness). Without the second, a provider whose leases silently lapse would pass — the challenger
	/// would be excluded because nobody was leading at all.
	/// </para>
	/// </remarks>
	public virtual async Task MultipleCandidate_IncumbentShouldExcludeLaterCandidate()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();

		var incumbent = CreateElection(resourceName, "candidate-1");
		var challenger = CreateElection(resourceName, "candidate-2");

		try
		{
			await incumbent.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				incumbent,
				"The first candidate must hold leadership before a challenger can be excluded by it.")
				.ConfigureAwait(false);

			await challenger.StartAsync(CancellationToken.None).ConfigureAwait(false);

			var bothLed = await WaitUntilAsync(
				() => incumbent.IsLeader && challenger.IsLeader,
				ContentionSettleWindow).ConfigureAwait(false);

			if (bothLed)
			{
				throw new TestFixtureAssertionException(
					"Both candidates held leadership at the same time. Mutual exclusion is the one guarantee "
					+ "every provider owes.");
			}

			if (!incumbent.IsLeader)
			{
				throw new TestFixtureAssertionException(
					$"The incumbent lost leadership within {ContentionSettleWindow} while still running and "
					+ "renewing. Its lease is lapsing, and any exclusion this arm observed was vacuous — there "
					+ "was no leader to exclude anyone.");
			}

			if (challenger.IsLeader)
			{
				throw new TestFixtureAssertionException(
					"The second candidate is leader while the first still holds leadership.");
			}
		}
		finally
		{
			await StopAndDisposeAsync(incumbent, challenger).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that exactly one candidate leads when several start simultaneously.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// Mutual exclusion is a claim about what happens when candidates race, and candidates started one
	/// after another do not race: the first has finished acquiring before the second begins, so no
	/// interleaving that could produce two leaders is ever attempted. An arm that starts sequentially is
	/// not evidence for exclusion however green it is. This one starts every candidate under a single
	/// <see cref="Task.WhenAll(System.Collections.Generic.IEnumerable{Task})"/> so their acquisitions
	/// overlap.
	/// </para>
	/// <para>
	/// Both halves are asserted: someone leads (liveness — a provider that elects nobody cannot pass by
	/// being trivially safe), and exactly one does (safety).
	/// </para>
	/// </remarks>
	public virtual async Task ConcurrentContention_ExactlyOneLeader()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var count = Math.Max(2, ConcurrentCandidateCount);

		var candidates = new ILeaderElection[count];

		for (var i = 0; i < count; i++)
		{
			candidates[i] = CreateElection(resourceName, $"candidate-{i + 1}");
		}

		try
		{
			await Task.WhenAll(candidates.Select(c => c.StartAsync(CancellationToken.None))).ConfigureAwait(false);

			if (!await WaitUntilAsync(() => Array.Exists(candidates, c => c.IsLeader), EventTimeout).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					$"None of {count} simultaneous candidates acquired leadership within {EventTimeout}. "
					+ "An election that elects nobody is inert, not safe.");
			}

			var leaders = Array.FindAll(candidates, c => c.IsLeader);

			if (leaders.Length != 1)
			{
				throw new TestFixtureAssertionException(
					$"Expected exactly 1 leader among {count} simultaneous candidates, found {leaders.Length}: "
					+ string.Join(", ", leaders.Select(l => l.CandidateId)));
			}
		}
		finally
		{
			await StopAndDisposeAsync(candidates).ConfigureAwait(false);
		}
	}

	#endregion Multi-Candidate Tests

	#region Event Tests

	/// <summary>
	/// Verifies that BecameLeader event fires when a candidate becomes leader.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task BecameLeader_ShouldFireWhenElected()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);
		var tcs = new TaskCompletionSource<LeaderElectionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

		election.BecameLeader += (s, e) => tcs.TrySetResult(e);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			var completedTask = await Task.WhenAny(
				tcs.Task,
				Task.Delay(EventTimeout, CancellationToken.None)
			).ConfigureAwait(false);

			if (completedTask != tcs.Task)
			{
				throw new TestFixtureAssertionException(
					"BecameLeader event was not fired within timeout");
			}

			var args = await tcs.Task.ConfigureAwait(false);

			if (args.CandidateId != election.CandidateId)
			{
				throw new TestFixtureAssertionException(
					$"BecameLeader CandidateId mismatch. Expected: {election.CandidateId}, Actual: {args.CandidateId}");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that LostLeadership event fires when a leader stops.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task LostLeadership_ShouldFireWhenStopped()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);
		var tcs = new TaskCompletionSource<LeaderElectionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

		election.LostLeadership += (s, e) => tcs.TrySetResult(e);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"Leadership must be held before stopping can be shown to lose it.")
				.ConfigureAwait(false);

			await election.StopAsync(CancellationToken.None).ConfigureAwait(false);

			var completedTask = await Task.WhenAny(
				tcs.Task,
				Task.Delay(EventTimeout, CancellationToken.None)
			).ConfigureAwait(false);

			if (completedTask != tcs.Task)
			{
				throw new TestFixtureAssertionException(
					"LostLeadership event was not fired within timeout");
			}

			var args = await tcs.Task.ConfigureAwait(false);

			if (args.CandidateId != election.CandidateId)
			{
				throw new TestFixtureAssertionException(
					$"LostLeadership CandidateId mismatch. Expected: {election.CandidateId}, Actual: {args.CandidateId}");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that LeaderChanged event fires when leadership changes.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task LeaderChanged_ShouldFireOnLeadershipChange()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);
		var tcs = new TaskCompletionSource<LeaderChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

		election.LeaderChanged += (s, e) => tcs.TrySetResult(e);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			var completedTask = await Task.WhenAny(
				tcs.Task,
				Task.Delay(EventTimeout, CancellationToken.None)
			).ConfigureAwait(false);

			if (completedTask != tcs.Task)
			{
				throw new TestFixtureAssertionException(
					"LeaderChanged event was not fired within timeout");
			}

			var args = await tcs.Task.ConfigureAwait(false);

			if (args.NewLeaderId != election.CandidateId)
			{
				throw new TestFixtureAssertionException(
					$"LeaderChanged NewLeaderId should be {election.CandidateId}, got {args.NewLeaderId}");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	#endregion Event Tests

	#region Property Tests

	/// <summary>
	/// Verifies that CandidateId is unique per instance.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	public virtual async Task CandidateId_ShouldBeUniquePerInstance()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName1 = GenerateResourceName();
		var resourceName2 = GenerateResourceName();

		var election1 = CreateElection(resourceName1, candidateId: null);
		var election2 = CreateElection(resourceName2, candidateId: null);

		try
		{
			if (election1.CandidateId == election2.CandidateId)
			{
				throw new TestFixtureAssertionException(
					"CandidateId should be unique per instance");
			}

			if (string.IsNullOrEmpty(election1.CandidateId))
			{
				throw new TestFixtureAssertionException(
					"CandidateId should not be null or empty");
			}

			if (string.IsNullOrEmpty(election2.CandidateId))
			{
				throw new TestFixtureAssertionException(
					"CandidateId should not be null or empty");
			}
		}
		finally
		{
			await election1.DisposeAsync().ConfigureAwait(false);
			await election2.DisposeAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies a DISPOSED instance stops reporting itself the leader, and that its leadership is
	/// genuinely available to a successor.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>A disposed instance that still answers IsLeader == true is unbounded, not merely late.</b> The
	/// grace bound in the guarantee is written about a candidate that cannot CONFIRM its leadership — the
	/// partition case — and bounds that by the grace period. Disposal is outside that window: every
	/// mechanism that could relinquish or correct the flag has been shut down, so there is no later event
	/// that makes the report true again. Any consumer gating on IsLeader rather than on a fencing token
	/// does the wrong thing for the rest of the process's life.
	/// </para>
	/// <para>
	/// It needs no partition and no clock skew. Dispose a perfectly healthy leader and the question is
	/// simply whether the flag outlives the object.
	/// </para>
	/// <para>
	/// <b>Both halves are required.</b> The refusal alone is satisfied by a provider whose IsLeader is
	/// always false, so the arm first requires that leadership was genuinely held. And the successor half
	/// is the liveness property: a provider could answer the report honestly while still holding the
	/// resource against everyone else — which is a mutual-exclusion problem rather than a dishonest
	/// surface, and only a second candidate can tell them apart.
	/// </para>
	/// </remarks>
	public virtual async Task IsLeader_AfterDispose_ShouldBeFalse()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var incumbent = CreateElection(resourceName, candidateId: null);
		var disposed = false;

		try
		{
			await incumbent.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				incumbent,
				"Leadership must be held before disposal can be shown to end the report of it.")
				.ConfigureAwait(false);

			await StopAndDisposeAsync(incumbent).ConfigureAwait(false);
			disposed = true;

			if (incumbent.IsLeader)
			{
				throw new TestFixtureAssertionException(
					"A disposed instance reported IsLeader == true. Nothing can correct that afterwards, "
					+ "because every path that could relinquish or clear the flag has been shut down, so "
					+ "the report is wrong for the rest of the process's life rather than for a grace "
					+ "period. A consumer gating on IsLeader acts as leader throughout.");
			}

			// LIVENESS: the leadership must actually be free, not merely reported as not-held.
			var successor = CreateElection(resourceName, candidateId: null);

			try
			{
				await successor.StartAsync(CancellationToken.None).ConfigureAwait(false);

				await AwaitLeadershipAsync(
					successor,
					"A disposed incumbent must leave its leadership available. If no successor can take "
					+ "it, the disposed instance is still holding the resource and the honest report is "
					+ "concealing a mutual-exclusion problem rather than fixing one.")
					.ConfigureAwait(false);
			}
			finally
			{
				await StopAndDisposeAsync(successor).ConfigureAwait(false);
			}
		}
		finally
		{
			if (!disposed)
			{
				await StopAndDisposeAsync(incumbent).ConfigureAwait(false);
			}
		}
	}

	/// <summary>
	/// Verifies that leadership is held while leading and gone after stopping.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This binds <see cref="ILeaderElection.CurrentLeadership"/>, which the contract calls the
	/// authoritative check: non-null if and only if this instance currently considers itself the leader,
	/// carrying the fencing token for the tenure.
	/// </para>
	/// <para>
	/// It is deliberately not an assertion about <see cref="ILeaderElection.CurrentLeaderId"/> after
	/// stopping. That property is best-effort, and on an instance that is not leading its value is a cache
	/// of a past observation — a provider that still returns a stale identity there has not broken any
	/// promise, so requiring it to be null would fail conforming providers for something the contract
	/// never asked of them.
	/// </para>
	/// </remarks>
	public virtual async Task CurrentLeadership_AfterStop_ShouldBeNull()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await AwaitLeadershipAsync(
				election,
				"Leadership must be held before stopping can be shown to release it.")
				.ConfigureAwait(false);

			if (election.CurrentLeadership is null)
			{
				throw new TestFixtureAssertionException(
					"CurrentLeadership must be non-null while this instance is the leader; it is the "
					+ "authoritative leadership check and carries the tenure's fencing token.");
			}

			await election.StopAsync(CancellationToken.None).ConfigureAwait(false);

			if (election.CurrentLeadership is not null)
			{
				throw new TestFixtureAssertionException(
					"CurrentLeadership must be null after StopAsync; a non-null value claims a tenure this "
					+ "instance has relinquished.");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	#endregion Property Tests

	#region Health Reporting Tests

	// Health reporting is an OPTIONAL capability of a leader election. An implementation that also
	// implements IHealthBasedLeaderElection publishes candidate health; one that does not is still fully
	// conforming, so each arm below is gated.
	//
	// THE GATE IS A TYPE TEST ON THE INSTANCE THE SUITE'S OWN FACTORY RETURNED, never a flag a suite
	// declares. An implementation that genuinely provides the capability therefore cannot opt out of these
	// arms, and one that does not cannot be mis-declared as providing it. A boolean override would
	// reintroduce exactly that: a suite would decline by writing nothing at all.
	//
	// WHAT THESE ARMS DELIBERATELY DO NOT ASSERT is a single outcome per lifecycle state. Implementations
	// legitimately differ on what a report DOES: where health is keyed by candidate it can be recorded for
	// a candidate that never started, and where health lives inside the leadership record only the holder
	// of leadership can publish at all. Requiring one outcome would fail a conforming implementation for
	// something the contract never asked of it. What is asserted instead are the properties every
	// implementation must satisfy.

	/// <summary>
	/// Verifies that a health report never answers <see cref="HealthUpdateOutcome.Unknown"/>, in any lifecycle state.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <see cref="HealthUpdateOutcome.Unknown"/> is the zero value and exists so that a default-constructed
	/// or lazily-faked result cannot read as success. No implementation may produce it: doing so means a
	/// code path returned without deciding what it did, and the caller cannot tell a published record from
	/// a declined one — which is the single observation this enum exists to split in two.
	/// </para>
	/// <para>
	/// This is the arm that catches a refusal path added later with no outcome assigned, so it is checked
	/// in all three lifecycle states rather than only while running.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateHealth_ShouldNeverReportUnknown_InAnyLifecycleState()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			if (election is not IHealthBasedLeaderElection health)
			{
				SkipArm(
					nameof(UpdateHealth_ShouldNeverReportUnknown_InAnyLifecycleState),
					typeof(IHealthBasedLeaderElection),
					"The election does not publish candidate health, so it has no health outcome to report.");
				return;
			}

			RecordArmExecuted(nameof(UpdateHealth_ShouldNeverReportUnknown_InAnyLifecycleState));

			await RequireDecidedOutcomeAsync(health, "a candidate that has never started").ConfigureAwait(false);

			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);
			await RequireDecidedOutcomeAsync(health, "a running candidate").ConfigureAwait(false);

			await election.StopAsync(CancellationToken.None).ConfigureAwait(false);
			await RequireDecidedOutcomeAsync(health, "a stopped candidate").ConfigureAwait(false);
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that <see cref="HealthUpdateOutcome.Applied"/> means the report itself is observable.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// The liveness half of the outcome contract, and the arm that fails when an implementation answers
	/// <see cref="HealthUpdateOutcome.Applied"/> without publishing anything. Asserting only that refusals
	/// are reported honestly would be satisfied by an implementation that refuses everything; this is what
	/// makes <see cref="HealthUpdateOutcome.Applied"/> mean something.
	/// </para>
	/// <para>
	/// <b>It asserts the report's own metadata, not merely that the candidate is present.</b> Presence is a
	/// proxy: a candidate can already be observable from starting the election, so "this candidate is
	/// known" is true whether or not the report published anything — an implementation returning
	/// <see cref="HealthUpdateOutcome.Applied"/> while skipping its write passes a presence check. A value
	/// only this call could have produced is the requirement.
	/// </para>
	/// <para>
	/// Scoped to what <see cref="IHealthBasedLeaderElection.GetCandidateHealthAsync"/> promises: an
	/// implementation that declines the report is not held to this, because there the report genuinely was
	/// not published.
	/// </para>
	/// <para>
	/// The mutant that reddens this arm: return <see cref="HealthUpdateOutcome.Applied"/> from the
	/// publishing path without performing the write. Re-run it before trusting this paragraph.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateHealth_AppliedShouldMeanTheReportIsObservable()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			if (election is not IHealthBasedLeaderElection health)
			{
				SkipArm(
					nameof(UpdateHealth_AppliedShouldMeanTheReportIsObservable),
					typeof(IHealthBasedLeaderElection),
					"The election does not publish candidate health, so there is no published report to observe.");
				return;
			}

			RecordArmExecuted(nameof(UpdateHealth_AppliedShouldMeanTheReportIsObservable));

			// A value only THIS call could have produced, so a candidate already observable from StartAsync
			// cannot satisfy the arm.
			var probe = $"probe-{Guid.NewGuid():N}";
			var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
			{
				["conformance_probe"] = probe,
			};

			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			var outcome = await health.UpdateHealthAsync(true, metadata, CancellationToken.None).ConfigureAwait(false);

			if (outcome != HealthUpdateOutcome.Applied)
			{
				SkipArm(
					nameof(UpdateHealth_AppliedShouldMeanTheReportIsObservable),
					typeof(IHealthBasedLeaderElection),
					$"The election declined the report with {outcome}, which is a conforming answer, so nothing "
					+ "was published for this arm to observe.");
				return;
			}

			// Poll: an implementation whose read is ordered through a separately maintained index can omit a
			// just-written record for a brief interval without having lost it.
			var candidates = await ReadUntilAsync(
				health.GetCandidateHealthAsync,
				observed => observed.Any(candidate => CarriesProbe(candidate, election.CandidateId, probe)),
				EventTimeout,
				CancellationToken.None).ConfigureAwait(false);

			var mine = candidates.FirstOrDefault(
				candidate => string.Equals(candidate.CandidateId, election.CandidateId, StringComparison.Ordinal))
				?? throw new TestFixtureAssertionException(
					$"The election answered {nameof(HealthUpdateOutcome.Applied)}, which means the report was "
					+ "published and is observable, but this candidate is absent from the observable health. A "
					+ "caller that reads the fleet to decide whether to drain cannot tell that from a report "
					+ "that was never written.");

			if (!CarriesProbe(mine, election.CandidateId, probe))
			{
				throw new TestFixtureAssertionException(
					$"The election answered {nameof(HealthUpdateOutcome.Applied)} and this candidate is "
					+ "observable, but the observable record does not carry the metadata this report supplied. "
					+ $"{nameof(HealthUpdateOutcome.Applied)} must mean THIS report was published, not merely "
					+ "that the candidate is known — otherwise an implementation that never writes passes by "
					+ "being known from StartAsync alone.");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Verifies that a disposed election throws <see cref="ObjectDisposedException"/> from a health report.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A disposed election has shut down every mechanism that could publish health, so a report made
	/// against it cannot be applied and cannot be honestly declined either —
	/// <see cref="HealthUpdateOutcome.NotParticipating"/> says a candidacy exists and has nothing to
	/// publish against, where disposal says the object is gone. Disposal is the one state the enum does not
	/// describe, which is why it is signalled by the exception the framework uses everywhere else for a
	/// call on a disposed object.
	/// </para>
	/// <para>
	/// <b>Why this matters to a consumer rather than only to an implementer.</b> A health probe loop is
	/// normally written to exit on disposal — <c>catch (ObjectDisposedException) { break; }</c>. An
	/// implementation that answers an outcome after disposal leaves that exit arm unreachable, so the loop
	/// spins for the rest of the process's life while reporting health for an election that no longer
	/// exists.
	/// </para>
	/// <para>
	/// The arm runs against an election it creates and disposes itself, so no shared fixture state is
	/// affected.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateHealth_AfterDispose_ShouldThrowObjectDisposed()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);
		var disposed = false;

		try
		{
			if (election is not IHealthBasedLeaderElection health)
			{
				SkipArm(
					nameof(UpdateHealth_AfterDispose_ShouldThrowObjectDisposed),
					typeof(IHealthBasedLeaderElection),
					"The election does not publish candidate health, so it has no health report to refuse.");
				return;
			}

			RecordArmExecuted(nameof(UpdateHealth_AfterDispose_ShouldThrowObjectDisposed));

			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);

			await StopAndDisposeAsync(election).ConfigureAwait(false);
			disposed = true;

			HealthUpdateOutcome? answered = null;

			try
			{
				answered = await health.UpdateHealthAsync(true, metadata: null, CancellationToken.None)
					.ConfigureAwait(false);
			}
			catch (ObjectDisposedException)
			{
				return;
			}

			throw new TestFixtureAssertionException(
				$"A disposed election answered {answered} from a health report instead of throwing "
				+ $"{nameof(ObjectDisposedException)}. A probe loop that exits on that exception never exits, "
				+ "and keeps reporting health for an election whose publishing path has been shut down.");
		}
		finally
		{
			if (!disposed)
			{
				await StopAndDisposeAsync(election).ConfigureAwait(false);
			}
		}
	}

	/// <summary>
	/// Verifies that an unhealthy candidate stays out of the election until it reports healthy again.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <see cref="IHealthBasedLeaderElection.UpdateHealthAsync"/> promises that reporting unhealthy
	/// "releases it and suspends this candidate," and that "the suspension ends at the next report of
	/// true." Releasing without suspending satisfies the first clause and breaks the second: one retry
	/// interval later the candidate competes again, wins the lease nobody else took, and resumes the
	/// leader-only work its operator just declared it unfit for. The only external symptom is leadership
	/// flapping, which is why this needs an arm rather than a reviewer.
	/// </para>
	/// <para>
	/// <b>Both halves are asserted, because each alone admits a broken provider.</b> Asserting only the
	/// safety half is satisfied by a provider that suspends permanently and can never lead again after one
	/// bad probe — the more damaging of the two failures, since a pod that recovers is supposed to resume
	/// carrying work. Asserting only the liveness half is satisfied by a provider that never suspended.
	/// </para>
	/// <para>
	/// The candidate holds real leadership before the report, so the state under test is a lease record
	/// that EXISTS and has been released, not an absent one. An arm starting from an unheld resource could
	/// not tell a suspended candidate from an unsuspended one, because neither holds anything on the first
	/// pass.
	/// </para>
	/// <para>
	/// A provider that keeps leadership through the report is not configured to step down, which the
	/// contract permits — the promise is scoped to "a provider configured to step down when unhealthy" —
	/// so the arm skips rather than failing it.
	/// </para>
	/// <para>
	/// The mutant that reddens this arm: release leadership on an unhealthy report without recording that
	/// the candidate is unhealthy, so the acquisition loop competes again on its next pass. Re-run it
	/// before trusting this paragraph.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy()
	{
		await ResetDataAsync().ConfigureAwait(false);

		var resourceName = GenerateResourceName();
		var election = CreateElection(resourceName, candidateId: null);

		try
		{
			if (election is not IHealthBasedLeaderElection health)
			{
				SkipArm(
					nameof(UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy),
					typeof(IHealthBasedLeaderElection),
					"The election does not accept candidate health, so it has no suspension to observe.");
				return;
			}

			RecordArmExecuted(nameof(UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy));

			await election.StartAsync(CancellationToken.None).ConfigureAwait(false);
			await AwaitLeadershipAsync(election,
					"The suspension is only observable on a candidate that actually held leadership.")
				.ConfigureAwait(false);

			_ = await health.UpdateHealthAsync(false, metadata: null, CancellationToken.None).ConfigureAwait(false);

			if (!await WaitUntilAsync(() => !election.IsLeader, EventTimeout).ConfigureAwait(false))
			{
				SkipArm(
					nameof(UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy),
					typeof(IHealthBasedLeaderElection),
					"The election kept leadership through an unhealthy report, so it is not configured to "
					+ "step down and there is no suspension for this arm to observe.");
				return;
			}

			// The safety half. Spent in full on every run: the arm is proving something does NOT happen.
			if (await WaitUntilAsync(() => election.IsLeader, HealthSuspensionObservationWindow).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					$"'{election.CandidateId}' reported unhealthy, released leadership, and took it back "
					+ $"within {HealthSuspensionObservationWindow} without ever reporting healthy again. "
					+ "Releasing is only half of stepping down: a candidate that competes again on the next "
					+ "retry resumes running the leader-only work its operator declared it unfit for, and "
					+ "flaps for as long as it stays unhealthy. Record the unhealthy report and gate "
					+ "acquisition on it, not only the release.");
			}

			// The liveness half. Without it, a provider that suspends permanently passes.
			_ = await health.UpdateHealthAsync(true, metadata: null, CancellationToken.None).ConfigureAwait(false);

			if (!await WaitUntilAsync(() => election.IsLeader, HealthSuspensionObservationWindow).ConfigureAwait(false))
			{
				throw new TestFixtureAssertionException(
					$"'{election.CandidateId}' reported healthy again and did not acquire leadership within "
					+ $"{HealthSuspensionObservationWindow}, with no other candidate competing for it. The "
					+ "suspension must end at the next report of true; a candidate that can never lead "
					+ "again after one bad probe is worse than one that never suspended. Note that a "
					+ "provider which can publish health only as the leader must still clear the suspension "
					+ "on a DECLINED report, or a suspended candidate can never publish the report that "
					+ "would release it.");
			}
		}
		finally
		{
			await StopAndDisposeAsync(election).ConfigureAwait(false);
		}
	}

	private static bool CarriesProbe(CandidateHealth? candidate, string candidateId, string probe) =>
		candidate is not null
		&& string.Equals(candidate.CandidateId, candidateId, StringComparison.Ordinal)
		&& candidate.Metadata is { } metadata
		&& metadata.TryGetValue("conformance_probe", out var observed)
		&& string.Equals(observed, probe, StringComparison.Ordinal);

	private static async Task RequireDecidedOutcomeAsync(IHealthBasedLeaderElection health, string state)
	{
		var outcome = await health.UpdateHealthAsync(true, metadata: null, CancellationToken.None)
			.ConfigureAwait(false);

		if (outcome == HealthUpdateOutcome.Unknown)
		{
			throw new TestFixtureAssertionException(
				$"A health report from {state} answered {nameof(HealthUpdateOutcome.Unknown)}, which is the "
				+ "zero value and never indicates success. A code path returned without deciding what the "
				+ "report did, so the caller cannot tell a published record from a declined one. Answer "
				+ $"{nameof(HealthUpdateOutcome.Applied)} when the report was published, or the refusal that "
				+ "says why it was not.");
		}
	}

	#endregion Health Reporting Tests
}
