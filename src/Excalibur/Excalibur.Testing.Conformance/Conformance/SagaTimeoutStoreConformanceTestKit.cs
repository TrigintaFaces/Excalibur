// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Conformance arms for <see cref="ISagaTimeoutStore"/>, derived once per real store.
/// </summary>
/// <remarks>
/// <para>
/// THE BATCH BOUND IS THE STORE'S OBLIGATION AND NOTHING ELSE ENFORCES IT. Hosted delivery passes its
/// configured batch size to <see cref="ISagaTimeoutStore.ClaimDueTimeoutsAsync"/> and does not trim the
/// result, so a store that ignores <c>batchSize</c> causes an unbounded dispatch on every poll cycle. That
/// is a stampede rather than a compile error, and no test of the delivery service can see it.
/// </para>
/// <para>
/// A CLAIM IS A LEASE, AND THE FAILURE IS SILENT. A claimed timeout handed to a second claimer is delivered
/// twice, and nothing downstream ever learns: the saga observes one extra timeout message with no error
/// anywhere. These arms bind both halves — no due timeout reaches two claimers (safety) and every due
/// timeout reaches one (liveness) — because a store that claims nothing at all satisfies the safety half
/// on its own.
/// </para>
/// <para>
/// INSTANT, NOT WALL CLOCK. <see cref="SagaTimeout.DueAt"/> is a <see cref="DateTimeOffset"/>. A store whose
/// column type discards the offset stores the caller's local reading and then fires a timeout early, or
/// holds an overdue one back, by exactly that offset. Two arms express the same future and past instant in
/// opposite offsets to catch it.
/// </para>
/// <para>
/// To bind a store: derive, implement <see cref="CreateStoreAsync"/> and <see cref="CleanupAsync"/>, and
/// declare an attributed member per arm for your test runner — including
/// <see cref="ConformanceTestKit.ConformanceSuite_ShouldWireEveryArm"/>, which names any arm left unwired.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
public abstract class SagaTimeoutStoreConformanceTestKit : ConformanceTestKit
{
	private static readonly int[] NonPositiveBatchSizes = [0, -1];

	/// <summary>Gets the store under test, built by <see cref="CreateStoreAsync"/> before each arm.</summary>
	protected ISagaTimeoutStore Store { get; private set; } = null!;

	/// <summary>Gets the cancellation token used by every store operation in the current arm.</summary>
	/// <value>None by default; override with the test runner's per-test cancellation token.</value>
	protected virtual CancellationToken TestCancellationToken => CancellationToken.None;

	/// <summary>
	/// Gets how long an arm waits for a just-scheduled timeout to become visible to the store's own
	/// due-timeout read before it claims.
	/// </summary>
	/// <value>Ten seconds by default. Raise it for a store whose index propagates more slowly.</value>
	/// <remarks>
	/// This bounds a propagation barrier, not an assertion: a store that orders its due read through a
	/// separately-maintained, eventually-consistent index can omit a just-written row for a brief interval
	/// while the row is durably present throughout. The barrier's own observation is deliberately never
	/// asserted on, so a store whose diagnostic read lags the whole window still has its claim arm run and
	/// judged — the wait removes a false failure without adding one.
	/// </remarks>
	protected virtual TimeSpan DueTimeoutPropagationTimeout => TimeSpan.FromSeconds(10);

	/// <summary>Builds the store under test. Called once before each arm.</summary>
	/// <returns>The store every arm in this kit asserts against.</returns>
	protected abstract Task<ISagaTimeoutStore> CreateStoreAsync();

	/// <summary>Removes the state an arm left behind. Called once after each arm.</summary>
	/// <returns>A task that completes when the store is empty again.</returns>
	protected abstract Task CleanupAsync();

	/// <summary>Creates the store before each arm.</summary>
	/// <returns>A task that completes once <see cref="Store"/> is available.</returns>
	public async ValueTask InitializeAsync() => Store = await CreateStoreAsync().ConfigureAwait(false);

	/// <summary>Releases the store's state after each arm.</summary>
	/// <returns>A task that completes once cleanup has run.</returns>
	public async ValueTask DisposeAsync() => await CleanupAsync().ConfigureAwait(false);

	/// <summary>
	/// Requires that the store return no more than <c>batchSize</c> timeouts when more are due.
	/// </summary>
	/// <returns>A task that completes when the bound holds.</returns>
	/// <remarks>
	/// The safety half of the bound. Its liveness partner is
	/// <see cref="ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue"/>, without which a
	/// store that claims nothing would satisfy this arm forever.
	/// </remarks>
	public virtual async Task ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue));

		var asOf = DateTimeOffset.UtcNow;
		await ScheduleDueTimeoutsAsync(count: 5, asOf).ConfigureAwait(false);

		var claimed = await Store.ClaimDueTimeoutsAsync(asOf, batchSize: 2, TestCancellationToken)
			.ConfigureAwait(false);

		Require(
			claimed.Count <= 2,
			$"the store returned {claimed.Count} timeouts for a batch size of 2; hosted delivery does not trim "
			+ "the result, so a store that ignores the bound dispatches the whole backlog on every poll cycle");
	}

	/// <summary>
	/// Requires that the store return exactly <c>batchSize</c> timeouts when at least that many are due.
	/// </summary>
	/// <returns>A task that completes when the store fills the batch.</returns>
	/// <remarks>
	/// The liveness half: the bound must not be honoured by starving the caller. A store that returns
	/// nothing passes every other claim arm in this kit.
	/// </remarks>
	public virtual async Task ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue));

		var asOf = DateTimeOffset.UtcNow;
		await ScheduleDueTimeoutsAsync(count: 3, asOf).ConfigureAwait(false);

		var claimed = await Store.ClaimDueTimeoutsAsync(asOf, batchSize: 3, TestCancellationToken)
			.ConfigureAwait(false);

		Require(
			claimed.Count == 3,
			$"three timeouts were due and the store claimed {claimed.Count}; a store that honours the batch "
			+ "bound by claiming less than is due stalls delivery while passing every safety arm");
	}

	/// <summary>
	/// Requires that a second claimer not receive a timeout the first already claimed.
	/// </summary>
	/// <returns>A task that completes when the two claims are disjoint.</returns>
	public virtual async Task ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout));

		var asOf = DateTimeOffset.UtcNow;
		await ScheduleDueTimeoutsAsync(count: 4, asOf).ConfigureAwait(false);

		var first = await Store.ClaimDueTimeoutsAsync(asOf, batchSize: 2, TestCancellationToken)
			.ConfigureAwait(false);
		var second = await Store.ClaimDueTimeoutsAsync(asOf, batchSize: 2, TestCancellationToken)
			.ConfigureAwait(false);

		Require(first.Count == 2, $"the first claimer took {first.Count} of two available timeouts");
		Require(second.Count == 2, $"the second claimer took {second.Count} of the two timeouts left unclaimed");

		var firstIds = first.Select(claim => claim.Timeout.TimeoutId).ToHashSet(StringComparer.Ordinal);
		var overlap = second.Count(claim => firstIds.Contains(claim.Timeout.TimeoutId));

		Require(
			overlap == 0,
			$"{overlap} timeout(s) were handed to both claimers; a claim is a lease, so a store that satisfies "
			+ "the batch bound by returning the same rows twice double-fires every one of them");
	}

	/// <summary>
	/// Requires that every due timeout be claimed by exactly one of several concurrent claimers.
	/// </summary>
	/// <returns>A task that completes when the union of the claims is the due set, without duplicates.</returns>
	/// <remarks>
	/// <para>
	/// The sequential arm above cannot see this. A store whose select and claim are two steps rather than one
	/// double-claims only when two claimers read the same due set <em>before</em> either records its claim,
	/// which requires them to run at the same time.
	/// </para>
	/// <para>
	/// RED on mutant: split the store's atomic select-and-claim into a read followed by a separate,
	/// unsynchronised write. Concurrent claimers then select overlapping due sets and the union carries
	/// duplicate identifiers.
	/// </para>
	/// </remarks>
	public virtual async Task ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce));

		const int DueCount = 12;
		const int Workers = 4;
		var asOf = DateTimeOffset.UtcNow;
		await ScheduleDueTimeoutsAsync(DueCount, asOf).ConfigureAwait(false);

		// Every worker is permitted to claim the whole batch, so the due set is the only thing bounding them.
		// Parallel.ForEachAsync rather than a loop of awaits: a store whose claim completes synchronously
		// would otherwise serialise, and the interleaving this arm exists to exercise would never occur.
		var claims = new System.Collections.Concurrent.ConcurrentBag<List<string>>();
		await Parallel.ForEachAsync(
				Enumerable.Range(0, Workers),
				new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = TestCancellationToken },
				async (_, token) =>
				{
					var claimed = await Store.ClaimDueTimeoutsAsync(asOf, DueCount, token).ConfigureAwait(false);
					claims.Add(claimed.Select(claim => claim.Timeout.TimeoutId).ToList());
				})
			.ConfigureAwait(false);

		var all = claims.SelectMany(static ids => ids).ToList();
		var distinct = all.Distinct(StringComparer.Ordinal).Count();

		Require(
			all.Count == distinct,
			$"{all.Count - distinct} timeout(s) were claimed by more than one concurrent worker; two workers "
			+ "holding the same claim both deliver it, and a non-atomic claim is how that happens");

		Require(
			distinct == DueCount,
			$"{distinct} of {DueCount} due timeouts were claimed by any worker; a missing identifier is a "
			+ "delivery dropped rather than deferred, because nothing re-reads a due set it believes empty");
	}

	/// <summary>
	/// Requires that a non-positive batch size be rejected rather than read as a request to drain everything.
	/// </summary>
	/// <returns>A task that completes when each non-positive size is refused.</returns>
	public virtual async Task ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize));

		foreach (var batchSize in NonPositiveBatchSizes)
		{
			await RequireThrowsAsync<ArgumentOutOfRangeException>(
				() => Store.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, batchSize, TestCancellationToken),
				$"a batch size of {batchSize} is a caller error, and a store that treats it as \"no bound\" "
				+ "turns one miscalculated configuration value into an unbounded dispatch")
				.ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Requires that a timeout which is not yet due never be claimed, whatever the batch size.
	/// </summary>
	/// <returns>A task that completes when nothing is claimed.</returns>
	public virtual async Task ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue));

		var asOf = DateTimeOffset.UtcNow;
		await ScheduleTimeoutAsync(dueAt: asOf.AddMinutes(10)).ConfigureAwait(false);

		var claimed = await Store.ClaimDueTimeoutsAsync(asOf, batchSize: 10, TestCancellationToken)
			.ConfigureAwait(false);

		Require(
			claimed.Count == 0,
			$"the store claimed {claimed.Count} timeout(s) due ten minutes from now; a timeout delivered early "
			+ "is a saga compensated for an elapse that never happened");
	}

	/// <summary>
	/// Requires that a future timeout expressed in a western offset not be claimable now.
	/// </summary>
	/// <returns>A task that completes when nothing is claimed.</returns>
	/// <remarks>
	/// The offset-discarding failure, in the direction that fires early. A store holding a
	/// <see cref="DateTime"/> column stores the caller's local reading of an instant one hour away, which in
	/// a western offset already looks past.
	/// </remarks>
	public virtual async Task ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset));

		var dueAt = DateTimeOffset.UtcNow.AddHours(1).ToOffset(TimeSpan.FromHours(-5));
		await ScheduleTimeoutAsync(dueAt).ConfigureAwait(false);

		var claimed = await Store.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, batchSize: 10, TestCancellationToken)
			.ConfigureAwait(false);

		Require(
			claimed.Count == 0,
			$"the store claimed {claimed.Count} timeout(s) due one hour from now; a timeout is due at an "
			+ "instant, not at a wall-clock reading, so the offset used to express it must not move it");
	}

	/// <summary>
	/// Requires that an overdue timeout expressed in an eastern offset still be claimable now.
	/// </summary>
	/// <returns>A task that completes when the overdue timeout is claimed.</returns>
	/// <remarks>The mirror of the arm above, in the direction that holds a due timeout back.</remarks>
	public virtual async Task ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset()
	{
		RecordArmExecuted(nameof(ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset));

		var dueAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToOffset(TimeSpan.FromHours(5));
		await ScheduleTimeoutAsync(dueAt).ConfigureAwait(false);
		await AwaitDueVisibilityAsync(dueAt, count: 1).ConfigureAwait(false);

		var claimed = await Store.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, batchSize: 10, TestCancellationToken)
			.ConfigureAwait(false);

		Require(
			claimed.Count == 1,
			$"the store claimed {claimed.Count} timeout(s) that fell due five minutes ago; a timeout held back "
			+ "by the offset used to express it is delivered late by exactly that offset, or never");
	}

	/// <summary>
	/// Requires that renewing the current claim leave it leased and still retirable by that same claim.
	/// </summary>
	/// <returns>A task that completes when the renewed claim retires the timeout.</returns>
	/// <remarks>
	/// Hosted delivery renews a claim's lease immediately before delivering it, so the lease bounds one
	/// delivery rather than a whole batch. A store that does not expose
	/// <see cref="ISagaTimeoutClaimRenewal"/> is still delivered from — its duplicate window is then the time
	/// taken to deliver the batch — so this arm is gated rather than required.
	/// </remarks>
	public virtual async Task TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable()
	{
		var renewal = ResolveRenewal(nameof(TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable));
		if (renewal is null)
		{
			return;
		}

		var asOf = DateTimeOffset.UtcNow;
		await ScheduleDueTimeoutsAsync(count: 1, asOf).ConfigureAwait(false);
		var claim = await ClaimExactlyOneAsync(asOf).ConfigureAwait(false);

		Require(
			await renewal.TryRenewClaimAsync(claim, TestCancellationToken).ConfigureAwait(false),
			"the store refused to renew the claim it had just issued, so delivery can never extend a lease "
			+ "and a batch slower than one lease duplicates every timeout after the first");

		var reclaimed = await Store.ClaimDueTimeoutsAsync(asOf, 1, TestCancellationToken).ConfigureAwait(false);
		Require(
			reclaimed.Count == 0,
			"a renewed claim is still leased, and the store handed the timeout to a second claimer anyway");

		var outcome = await Store.MarkDeliveredAsync(claim, TestCancellationToken).ConfigureAwait(false);
		Require(
			outcome == SagaTimeoutRetirementOutcome.Retired,
			$"retiring the renewed claim reported {outcome}; renewal must restart the lease of the claim it "
			+ "was given rather than supersede it, or no processor can ever retire what it delivered");
	}

	/// <summary>
	/// Requires that renewal be conditional on the claim token, and refused once the timeout is retired.
	/// </summary>
	/// <returns>A task that completes when a foreign token is refused and the real one is not disturbed.</returns>
	/// <remarks>
	/// A processor that lost its claim has to learn that before delivering. The liveness half matters as
	/// much: refusing a foreign token must not disturb the claim that is current, or a store could satisfy
	/// the safety half by refusing everything.
	/// </remarks>
	public virtual async Task TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne()
	{
		var renewal = ResolveRenewal(nameof(TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne));
		if (renewal is null)
		{
			return;
		}

		var asOf = DateTimeOffset.UtcNow;
		await ScheduleDueTimeoutsAsync(count: 1, asOf).ConfigureAwait(false);
		var claim = await ClaimExactlyOneAsync(asOf).ConfigureAwait(false);

		var foreign = claim with { ClaimToken = claim.ClaimToken + "-other" };
		Require(
			!await renewal.TryRenewClaimAsync(foreign, TestCancellationToken).ConfigureAwait(false),
			"the store renewed a lease for a token that is not the current claim's, so a processor whose "
			+ "claim was taken over keeps extending someone else's lease and delivers the timeout twice");

		Require(
			await renewal.TryRenewClaimAsync(claim, TestCancellationToken).ConfigureAwait(false),
			"refusing a foreign token disturbed the claim that is current; a store that refuses every "
			+ "renewal satisfies the safety half of this arm while making renewal useless");

		var outcome = await Store.MarkDeliveredAsync(claim, TestCancellationToken).ConfigureAwait(false);
		Require(outcome == SagaTimeoutRetirementOutcome.Retired, $"retiring the current claim reported {outcome}");

		Require(
			!await renewal.TryRenewClaimAsync(claim, TestCancellationToken).ConfigureAwait(false),
			"the store renewed the lease of a timeout it had already retired, so a stalled processor is told "
			+ "to go on holding a claim over a row that no longer exists");
	}

	/// <summary>
	/// Resolves the renewal capability through the store's own service lookup, recording a skip when absent.
	/// </summary>
	/// <param name="arm">The arm requesting the capability.</param>
	/// <returns>The capability, or null when the store does not expose it and the arm must not run.</returns>
	/// <remarks>
	/// <see cref="ISagaTimeoutClaimRenewal"/> is a separate contract, not a member of
	/// <see cref="ISagaTimeoutStore"/>, and the lookup's default implementation returns null unless the store
	/// implements the facet itself. Requiring it would fail a store that is correct against the contract this
	/// kit certifies. <see cref="ConformanceTestKit.ValidateCapability{TCapability}"/> still refuses the
	/// dishonest case: a store that demonstrably implements the facet cannot hide it behind a null lookup.
	/// </remarks>
	private ISagaTimeoutClaimRenewal? ResolveRenewal(string arm)
	{
		var renewal = ValidateCapability<ISagaTimeoutClaimRenewal>(
			Store,
			Store.GetService(typeof(ISagaTimeoutClaimRenewal)));

		if (renewal is null)
		{
			SkipArm(
				arm,
				typeof(ISagaTimeoutClaimRenewal),
				"The store does not expose the claim-renewal capability. Delivery still works without it: the "
				+ "lease then bounds the whole claimed batch rather than one delivery, so the duplicate window "
				+ "is the time taken to deliver the batch. Recorded rather than returned silently, so a store "
				+ "whose renewal is unverified is not read as one whose renewal passed.");
		}

		return renewal;
	}

	private async Task<ClaimedSagaTimeout> ClaimExactlyOneAsync(DateTimeOffset asOf)
	{
		var claimed = await Store.ClaimDueTimeoutsAsync(asOf, 1, TestCancellationToken).ConfigureAwait(false);
		Require(claimed.Count == 1, $"expected one claim for the single due timeout but the store returned {claimed.Count}");
		return claimed[0];
	}

	private async Task ScheduleDueTimeoutsAsync(int count, DateTimeOffset asOf)
	{
		for (var index = 0; index < count; index++)
		{
			// Stagger DueAt into the past so the contract's DueAt-ascending order is deterministic and
			// every timeout is already due at asOf.
			await ScheduleTimeoutAsync(dueAt: asOf.AddSeconds(-(count - index))).ConfigureAwait(false);
		}

		await AwaitDueVisibilityAsync(asOf, count).ConfigureAwait(false);
	}

	/// <summary>Waits until the store's own due read sees the scheduled rows, without asserting that it did.</summary>
	private Task AwaitDueVisibilityAsync(DateTimeOffset asOf, int count) =>
		ReadUntilAsync(
			token => Store.GetDueTimeoutsAsync(asOf, token),
			due => due.Count >= count,
			DueTimeoutPropagationTimeout,
			TestCancellationToken);

	private Task ScheduleTimeoutAsync(DateTimeOffset dueAt) =>
		Store.ScheduleTimeoutAsync(
			new SagaTimeout(
				TimeoutId: Guid.NewGuid().ToString(),
				SagaId: Guid.NewGuid().ToString(),
				SagaType: "ConformanceSaga",
				TimeoutType: "ConformanceTimeout",
				TimeoutData: null,
				DueAt: dueAt,
				ScheduledAt: dueAt.AddMinutes(-1)),
			TestCancellationToken);

	private static void Require(bool condition, string because)
	{
		if (!condition)
		{
			throw new TestFixtureAssertionException(because);
		}
	}

	private static async Task RequireThrowsAsync<TException>(Func<Task> operation, string because)
		where TException : Exception
	{
		try
		{
			await operation().ConfigureAwait(false);
		}
		catch (TException)
		{
			return;
		}

		throw new TestFixtureAssertionException(
			$"expected {typeof(TException).Name} and the call completed instead: {because}");
	}
}
