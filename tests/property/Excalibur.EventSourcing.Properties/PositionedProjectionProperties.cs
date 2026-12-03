// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Properties;

/// <summary>
/// R3 for the positioned-projection seam: the fold invariant, checked against GENERATED delivery
/// schedules rather than chosen ones.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this adds over the conformance kit, and why the distinction is not pedantic.</b> The
/// conformance kit states the same contract as nine hand-written arms. Those arms encode the
/// interleavings somebody thought of. This suite generates delivery schedules — overlapping batches,
/// re-deliveries, out-of-order arrival, batches that skip forward, the same batch twice in a row — and
/// checks the invariant against every one of them. It is still SAMPLING and it is still not a proof:
/// it does not search the state space, it draws from it. That is exactly what this rung is and it must
/// not be described as more.
/// </para>
/// <para>
/// <b>The invariant.</b> For a projection with stored position <c>P</c>:
/// <c>state = fold(apply, init, { e : pos(e) &lt;= P })</c>. The projection accumulates, so the folded
/// state is a COUNT and the invariant is checkable by arithmetic: the stored total must equal the
/// number of DISTINCT events at or below the stored position. An assigning projection would satisfy
/// this for any schedule whatsoever, which is why it would be the wrong shape to generate against.
/// </para>
/// <para>
/// <b>A failure reproduces.</b> Every case carries its seed, the failure message prints it and the
/// schedule that produced it, and the suite shrinks — it retries the failing seed with progressively
/// shorter prefixes of the schedule and reports the shortest one that still breaks, because a
/// forty-step counterexample is evidence and a three-step one is a diagnosis.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "EventSourcing")]
public sealed class PositionedProjectionProperties
{
	/// <summary>How many generated schedules to run. Each is an independent delivery history.</summary>
	private const int Cases = 300;

	/// <summary>
	/// The root seed. Fixed so the suite is deterministic: a generated suite that draws from a random
	/// root fails on somebody else's machine and passes on yours, which makes it unusable as a gate.
	/// Change it deliberately to sample a different region.
	/// </summary>
	private const int RootSeed = 20260926;

	[Fact]
	public async Task Hold_the_fold_invariant_across_generated_delivery_schedules()
	{
        var deletionCases = 0;
		for (var caseIndex = 0; caseIndex < Cases; caseIndex++)
		{
			var seed = RootSeed + caseIndex;
			var generated = GenerateCase(seed);
            if (generated.Pre != PreState.PresentUnnumbered && generated.DeleteAfter.Count > 0) { deletionCases++; }

			var failure = await RunAsync(generated).ConfigureAwait(false);

			if (failure is null)
			{
				continue;
			}

			var shortest = await ShrinkAsync(generated).ConfigureAwait(false);

			Assert.Fail(
				$"The fold invariant broke on generated case seed {seed.ToString(CultureInfo.InvariantCulture)}."
				+ Environment.NewLine + failure
				+ Environment.NewLine + Environment.NewLine
				+ "Shortest case that still breaks it:" + Environment.NewLine
				+ Describe(shortest));
		}
        Assert.True(deletionCases > 0, "The generator must exercise terminal deletion of writable keys.");
	}

	/// <summary>
	/// The same generator, asserting the property the whole contract exists for: no event is ever
	/// folded twice.
	/// </summary>
	/// <remarks>
	/// Stated separately from the invariant above because the two can fail independently. A store that
	/// stopped writing satisfies "no double fold" trivially, and the invariant arm is what refuses that;
	/// a store that double-counted but also advanced its position consistently could satisfy neither.
	/// </remarks>
	[Fact]
	public async Task Never_fold_an_event_twice_across_generated_delivery_schedules()
	{
		var unnumberedCases = 0;
		for (var caseIndex = 0; caseIndex < Cases; caseIndex++)
		{
			var seed = RootSeed + 100_000 + caseIndex;
			var generated = GenerateCase(seed);

			var store = new CountingStore();
			var apply = BuildApply();
			var provider = Provider(store);

			Seed(store, generated);
			if (generated.Pre == PreState.PresentUnnumbered)
			{
				unnumberedCases++;
			}

			var refused = false;

			for (var batchIndex = 0; batchIndex < generated.Schedule.Count && !refused; batchIndex++)
			{
				try
				{
					await apply(
							ToEvents(generated.Schedule[batchIndex]),
							Context(),
							provider,
							CancellationToken.None)
						.ConfigureAwait(false);
				}
				catch (InvalidOperationException error) when (generated.Pre == PreState.PresentUnnumbered)
				{
					// A terminal refusal must leave the original row intact.
					Assert.Contains("THIS WILL NOT RESOLVE ON RETRY", error.Message);
					refused = true;
				}

				if (generated.Pre == PreState.PresentUnnumbered)
				{
					Assert.True(refused, $"seed {seed}: a row carrying NO position was adopted instead of refused."
						+ Environment.NewLine + Describe(generated));
					Assert.NotNull(store.Get(ProjectionId));
					Assert.Equal(0, store.Get(ProjectionId)!.Total);
					Assert.Null(store.PositionOf(ProjectionId));
					break;
				}
				if (generated.DeleteAfter.Contains(batchIndex))
				{
					store.Remove(ProjectionId);
				}
			}

			var delivered = generated.Schedule.SelectMany(static b => b).Distinct().Count();
			var stored = store.Get(ProjectionId)?.Total ?? 0;

			Assert.True(
				stored <= delivered,
				$"seed {seed.ToString(CultureInfo.InvariantCulture)}: the projection folded "
				+ $"{stored.ToString(CultureInfo.InvariantCulture)} events from a history containing only "
				+ $"{delivered.ToString(CultureInfo.InvariantCulture)} distinct ones, so at least one was "
				+ "applied more than once." + Environment.NewLine + Describe(generated));
		}
		Assert.True(unnumberedCases > 0, "The generator must exercise existing rows carrying no position.");
	}

    [Fact]
    public async Task FoldRedirectedKeysExactlyOnceAcrossGeneratedOverlaps()
    {
        var exercisedAheadOverride = 0;
        for (var caseIndex = 0; caseIndex < Cases; caseIndex++)
        {
            var seed = RootSeed + 200_000 + caseIndex;
            var random = new Random(seed);
            var primaryPrefix = random.Next(0, 5);
            var overridePrefix = random.Next(primaryPrefix + 1, primaryPrefix + 7);
            var store = new CountingStore();
            if (primaryPrefix > 0) { store.SeedRow(ProjectionId, new Counter { Total = primaryPrefix }, primaryPrefix); }
            store.SeedRow("shared", new Counter { Total = overridePrefix }, overridePrefix);
            exercisedAheadOverride++;
            var services = new ServiceCollection();
            services.AddSingleton<IProjectionStore<Counter>>(store);
            services.AddTransient<RouteToShared>();
            using var provider = services.BuildServiceProvider();
            var builder = new ProjectionBuilder<Counter>(services);
            builder.WhenHandledBy<Counted, RouteToShared>();
            var registry = new InMemoryProjectionRegistry();
            builder.Build(registry);
            var apply = registry.GetRegistration(typeof(Counter))!.InlineApply!;
            var deliveredThrough = 0;
            var schedule = new List<long[]>();
            for (var batchIndex = 0; batchIndex < random.Next(3, 12); batchIndex++)
            {
                var end = overridePrefix + 1 + random.Next(0, 8);
                var batch = Enumerable.Range(1, end).Select(static value => (long)value).ToArray();
                schedule.Add(batch);
                await apply(ToEvents(batch), Context(), provider, CancellationToken.None).ConfigureAwait(false);
                deliveredThrough = Math.Max(deliveredThrough, end);
                var correct = store.Get(ProjectionId)?.Total == Math.Max(primaryPrefix, deliveredThrough)
                    && store.Get("shared")?.Total == Math.Max(overridePrefix, deliveredThrough);
                Assert.True(correct,
                    $"seed {seed}: redirected fold violated the prefix invariant. "
                    + $"Initial primary={primaryPrefix}, override={overridePrefix}; shortest failing batch prefix "
                    + string.Join(";", schedule.Select(static values => $"[{string.Join(",", values)}]")));
            }
        }
        Assert.True(exercisedAheadOverride > 0, "The generator must put the override ahead of its primary.");
    }

    private sealed class RouteToShared : IProjectionEventHandler<Counter, Counted>
    {
        public Task HandleAsync(Counter state, Counted @event, ProjectionHandlerContext context,
            CancellationToken cancellationToken)
        {
            context.OverrideProjectionId = "shared";
            state.Total++;
            return Task.CompletedTask;
        }
    }

	/// <summary>
	/// Runs a schedule and returns a description of the broken invariant, or null when it held.
	/// </summary>
	private static async Task<string?> RunAsync(GeneratedCase generated)
	{
		var store = new CountingStore();
		var apply = BuildApply();
		var provider = Provider(store);

		Seed(store, generated);

		// Retirement is terminal within a generation; history is never reset by deletion.
		var delivered = new HashSet<long>();

		for (var batchIndex = 0; batchIndex < generated.Schedule.Count; batchIndex++)
		{
			var batch = generated.Schedule[batchIndex];

			try
			{
				await apply(ToEvents(batch), Context(), provider, CancellationToken.None).ConfigureAwait(false);
			}
			catch (InvalidOperationException) when (generated.Pre == PreState.PresentUnnumbered)
			{
				// EXPECTED, and asserting it is the point of generating this pre-state. A row that exists
				// carrying no position cannot be advanced: the position names which prefix of the stream is
				// folded into the stored state, and no caller can establish that for a state somebody else
				// wrote without one. The contract refuses TERMINALLY rather than returning a retryable
				// outcome, because re-reading yields the same row and the same refusal.
				//
				// What must hold is that the refusal wrote NOTHING. A refusal that half-applied would leave
				// the row asserting a prefix it does not hold, which is the data-loss shape this whole
				// contract exists to prevent.
				var refusedPosition = store.PositionOf(ProjectionId);
				var refusedTotal = store.Get(ProjectionId)?.Total ?? 0;

				if (refusedPosition is not null || refusedTotal != 0)
				{
					return "a positioned write onto a row carrying NO position was refused, which is correct, "
						+ "but it did not leave the row untouched: position is now "
						+ $"{Format(refusedPosition)} and the folded total is "
						+ $"{refusedTotal.ToString(CultureInfo.InvariantCulture)}. A terminal refusal must "
						+ "write nothing.";
				}

				return null;
			}

			foreach (var position in batch)
			{
				_ = delivered.Add(position);
			}

			if (generated.DeleteAfter.Contains(batchIndex))
			{
				store.Remove(ProjectionId);
			}
		}

		// An unnumbered pre-state that was never refused is itself a failure: the batches all carry
		// positions, so a positioned write was attempted against a row with no position to advance from,
		// and silently accepting that is the defect.
		if (generated.Pre == PreState.PresentUnnumbered && generated.Schedule.Count > 0)
		{
			return "a row carrying NO position accepted a positioned write instead of refusing it. The "
				+ "stored position would then assert a prefix nobody established, and every event below "
				+ "it would be missing from the read model while the position claimed otherwise.";
		}

        if (generated.DeleteAfter.Count > 0)
        {
            var read = await store.GetWithPositionAsync(ProjectionId, CancellationToken.None).ConfigureAwait(false);
            return read.Projection is null && read.Position.Kind == ProjectionPositionKind.Retired
                ? null : "a key was recreated after terminal deletion within the same generation";
        }

		var storedPosition = store.PositionOf(ProjectionId);
		var storedTotal = store.Get(ProjectionId)?.Total ?? 0;

		// The oracle for a live key: everything delivered at or below the stored position,
		// counted once each.
		var expected = delivered.Count(position => storedPosition is { } at && position <= at);

		if (storedTotal == expected)
		{
			return null;
		}

		return $"stored position {Format(storedPosition)} carries a folded total of "
			+ $"{storedTotal.ToString(CultureInfo.InvariantCulture)}, but the distinct events at or below "
			+ $"that position number {expected.ToString(CultureInfo.InvariantCulture)}. The position "
			+ "asserts which prefix is folded in, so those two must be equal.";
	}

	/// <summary>
	/// Returns the shortest prefix of a failing schedule that still fails.
	/// </summary>
	/// <remarks>
	/// Prefix shrinking only, deliberately: a delivery history is ordered, and dropping a batch from the
	/// middle produces a history the generator could not have produced, so a "counterexample" found that
	/// way might not correspond to anything reachable.
	/// </remarks>
	private static async Task<GeneratedCase> ShrinkAsync(GeneratedCase generated)
	{
		// The PRE-STATE and the deletion points are preserved, not shrunk. Both are part of what makes a
		// case reachable: dropping the pre-state would produce a history the generator could not have
		// produced, which is the same reason only prefixes of the schedule are tried.
		for (var length = 1; length < generated.Schedule.Count; length++)
		{
			var candidate = generated with
			{
				Schedule = generated.Schedule.Take(length).ToArray(),
				DeleteAfter = generated.DeleteAfter.Where(i => i < length).ToHashSet(),
			};

			if (await RunAsync(candidate).ConfigureAwait(false) is not null)
			{
				return candidate;
			}
		}

		return generated;
	}

	/// <summary>
	/// Builds one delivery schedule: a sequence of batches of global positions.
	/// </summary>
	/// <remarks>
	/// The shapes here are the ones that break naive implementations, and each is deliberate rather than
	/// incidental noise: a fresh batch advancing the stream; an exact RE-DELIVERY of the previous batch
	/// (the restart case); an OVERLAPPING batch that repeats part of the previous one and extends past
	/// it (the resumed-from-an-older-checkpoint case); and a batch that SKIPS forward, leaving a gap the
	/// projection never sees, which is legitimate because a projection observes a subsequence of the
	/// global stream.
	/// </remarks>
	/// <summary>
	/// The store state a generated case starts from.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b><see cref="PresentUnnumbered"/> is the precondition the generator could not previously
	/// produce, and it is the one the positioned-projection defect needs.</b> Every case started from an
	/// EMPTY store, so a row that EXISTS while carrying NO position was unreachable — and that row is the
	/// whole defect. The arm asserting no double fold was alive, correctly written, and blind to it.
	/// </para>
	/// <para>
	/// <b>There is deliberately no numbered pre-state, and the reason is the oracle rather than
	/// laziness.</b> Seeding a row at position N would have the store refuse every delivered position at
	/// or below N as superseded, while the oracle counts those positions as events that ought to be
	/// folded in — so the property would report failures the implementation never caused. Adding that
	/// shape requires teaching the oracle which refusals were legitimate, which is a separate change.
	/// </para>
	/// </remarks>
	private enum PreState
	{
		/// <summary>No row exists. The only state the generator used to produce.</summary>
		Absent,

		/// <summary>A row exists carrying no position number.</summary>
		PresentUnnumbered,
	}

	/// <summary>One generated case: where the store starts, what arrives, and when the row is deleted.</summary>
	/// <param name="Pre">The store state the case starts from.</param>
	/// <param name="Schedule">The delivery batches, in order.</param>
	/// <param name="DeleteAfter">Batch indices after which the row is deleted beneath the projection.</param>
	private sealed record GeneratedCase(
		PreState Pre,
		IReadOnlyList<long[]> Schedule,
		IReadOnlySet<int> DeleteAfter);

	/// <summary>
	/// Builds one generated case: a pre-state, a delivery schedule, and the points at which the row is
	/// deleted beneath the projection.
	/// </summary>
	/// <remarks>
	/// A DELETION mid-schedule is the deleted-then-recreated shape. It drives the refold path's
	/// <c>Vanished</c> outcome, and the following batch then has to re-create the row from nothing — a
	/// transition the generator could not previously reach because nothing ever removed a row.
	/// </remarks>
	private static GeneratedCase GenerateCase(int seed)
	{
		var schedule = GenerateSchedule(seed);

		// A separate stream from the schedule's, so adding these dimensions does not shift the schedules
		// the previous generator produced: every case it used to cover is still covered.
		var random = new Random(unchecked(seed * 31) + 7);

		var pre = random.Next(0, 3) == 0 ? PreState.PresentUnnumbered : PreState.Absent;

		var deleteAfter = new HashSet<int>();
		if (schedule.Count > 1 && random.Next(0, 3) == 0)
		{
			_ = deleteAfter.Add(random.Next(0, schedule.Count - 1));
		}

		return new GeneratedCase(pre, schedule, deleteAfter);
	}

	/// <summary>Puts the store into the generated pre-state.</summary>
	/// <remarks>
	/// The seeded row folds ZERO events, deliberately: the row's existence is the precondition under
	/// test, and seeding a non-zero total would make the no-double-fold arithmetic unsound without
	/// testing anything further.
	/// </remarks>
	private static void Seed(CountingStore store, GeneratedCase generated)
	{
		if (generated.Pre == PreState.PresentUnnumbered)
		{
			store.SeedRow(ProjectionId, new Counter { Total = 0 }, position: null);
		}
	}

	private static IReadOnlyList<long[]> GenerateSchedule(int seed)
	{
		var random = new Random(seed);
		var batches = new List<long[]>();
		var head = 0L;
		long[]? previous = null;

		var batchCount = random.Next(1, 9);

		for (var i = 0; i < batchCount; i++)
		{
			var shape = previous is null ? 0 : random.Next(0, 4);

			switch (shape)
			{
				case 1 when previous is not null:
					// Exact re-delivery: the reader restarted from a mark it had already passed.
					batches.Add(previous);
					continue;

				case 2 when previous is { Length: > 1 }:
					// Overlap: part of the previous batch arrives again, followed by new events.
					var keep = random.Next(1, previous.Length + 1);
					var extend = random.Next(1, 4);
					var overlapped = new long[keep + extend];
					Array.Copy(previous, previous.Length - keep, overlapped, 0, keep);
					for (var j = 0; j < extend; j++)
					{
						head++;
						overlapped[keep + j] = head;
					}

					batches.Add(overlapped);
					previous = overlapped;
					continue;

				case 3:
					// A gap: the projection simply has no event for those positions.
					head += random.Next(2, 6);
					break;

				default:
					break;
			}

			var size = random.Next(1, 5);
			var batch = new long[size];
			for (var j = 0; j < size; j++)
			{
				head++;
				batch[j] = head;
			}

			batches.Add(batch);
			previous = batch;
		}

		return batches;
	}

	/// <summary>
	/// Renders a generated case so a failure can be reproduced by reading it.
	/// </summary>
	/// <remarks>
	/// The pre-state and the deletion points are printed as well as the batches. A failure message that
	/// showed only the schedule would be unreproducible for exactly the cases this generator was extended
	/// to reach, which is the worst place to lose reproducibility.
	/// </remarks>
	private static string Describe(GeneratedCase generated)
	{
		var builder = new StringBuilder();

		_ = builder.Append("pre-state: ").AppendLine(generated.Pre switch
		{
			PreState.PresentUnnumbered =>
				"a row EXISTS carrying NO position (a complete fold over an unknown prefix)",
			_ => "no row",
		});

		for (var i = 0; i < generated.Schedule.Count; i++)
		{
			_ = builder
				.Append("  batch ")
				.Append(i.ToString(CultureInfo.InvariantCulture))
				.Append(": [")
				.Append(string.Join(", ", generated.Schedule[i].Select(
					static v => v.ToString(CultureInfo.InvariantCulture))))
				.Append(']');

			if (generated.DeleteAfter.Contains(i))
			{
				_ = builder.Append("   <- row DELETED after this batch");
			}

			_ = builder.AppendLine();
		}

		return builder.ToString();
	}

	private static string Format(long? value) =>
		value?.ToString(CultureInfo.InvariantCulture) ?? "none";

	private const string ProjectionId = "generated-aggregate";

	private static IReadOnlyList<ProjectionEvent> ToEvents(long[] positions) =>
		[.. positions.Select(static p => new ProjectionEvent(new Counted(), ProjectionId, p))];

	private static ProjectionRegistration.InlineApplyDelegate BuildApply()
	{
		var builder = new ProjectionBuilder<Counter>(new ServiceCollection());
		builder.When<Counted>(static (p, _) => p.Total++);

		var registry = new InMemoryProjectionRegistry();
		builder.Build(registry);

		return registry.GetRegistration(typeof(Counter))!.InlineApply!;
	}

	private static IServiceProvider Provider(CountingStore store)
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton<IProjectionStore<Counter>>(store);
		return services.BuildServiceProvider();
	}

	private static EventNotificationContext Context() =>
		new(ProjectionId, "Agg", 1, DateTimeOffset.UnixEpoch);

	private sealed class Counter
	{
		public int Total { get; set; }
	}

	[MessageName("Test.PositionedProjectionInvariant.Counted")]
	private sealed record Counted : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString("N");

		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UnixEpoch;

		public string EventType { get; init; } = nameof(Counted);

		public IDictionary<string, object>? Metadata { get; init; }
	}

	/// <summary>
	/// A positioned store enforcing exactly the contract's two conjuncts, and nothing else.
	/// </summary>
	/// <remarks>
	/// Implements the interface directly so the suite binds the CONTRACT rather than re-testing a
	/// first-party base class that would supply the member under test.
	/// </remarks>
	private sealed class CountingStore : IPositionedProjectionStore<Counter>, IProjectionTenantBoundary
	{
		public ProjectionTenantBoundary Boundary => ProjectionTenantBoundary.EstateWide;
		private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
		private readonly Dictionary<string, (Counter State, long? Position)> _rows =
			new(StringComparer.Ordinal);

		internal Counter? Get(string id) => _rows.TryGetValue(id, out var r) ? r.State : null;

		/// <summary>Places a row directly, bypassing the contract, to establish a generated pre-state.</summary>
		internal void SeedRow(string id, Counter state, long? position) => _rows[id] = (state, position);

		/// <summary>Removes the row, modelling a delete beneath a running projection.</summary>
		internal bool Remove(string id)
		{
			_ = _retired.Add(id);
			return _rows.Remove(id);
		}

		internal long? PositionOf(string id) => _rows.TryGetValue(id, out var r) ? r.Position : null;

		// A complete fold whose prefix has no global position number -- distinct from the blind
		// UpsertAsync, which records that the state is not a fold over any prefix at all.
		public Task UpsertUnnumberedAsync(
			string id, Counter projection, CancellationToken cancellationToken) =>
			UpsertAsync(id, projection, cancellationToken);

		public Task<(Counter? Projection, ProjectionPosition Position)> GetWithPositionAsync(
			string id, CancellationToken cancellationToken) =>
			Task.FromResult(_rows.TryGetValue(id, out var r)
				? (Clone(r.State), ProjectionPosition.FromStored(r.Position))
				: ((Counter?)null, _retired.Contains(id) ? ProjectionPosition.Retired : ProjectionPosition.Unplaceable));

		public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, Counter projection, long? expectedPosition, long newPosition, long fencingToken, CancellationToken cancellationToken) =>
		    UpsertAtPositionAsync(id, projection, expectedPosition, newPosition, cancellationToken);

		public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(
			string id, Counter projection, long? expectedPosition, long newPosition,
			CancellationToken cancellationToken)
		{
			if (_retired.Contains(id)) { return Task.FromResult(new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null)); }
			var present = _rows.TryGetValue(id, out var existing);
			var stored = present ? existing.Position : null;

			// A null expectation is INSERT-IF-ABSENT and nothing else. An existing row carrying no number is
			// refused -- terminally, because re-reading yields the same row and the same refusal -- and NOT
			// adopted: a caller that read no position knows nothing about which prefix that state covers. The
			// equality below cannot express this, since null == null, which is exactly how the real providers
			// used to adopt.
			//
			// UNPLACEABLE, which is the terminal outcome for either no-number state -- and specifically NOT
			// Superseded, which would tell the caller to retry against a row that never changes.
			if (expectedPosition is null && present && existing.Position is null)
			{
				return Task.FromResult(new ProjectionAdvanceResult(
					ProjectionAdvanceOutcome.Unplaceable, null));
			}

			if (stored != expectedPosition || (stored is { } at && newPosition <= at))
			{
				return Task.FromResult(new ProjectionAdvanceResult(
					ProjectionAdvanceOutcome.Superseded, stored));
			}

			_rows[id] = (Clone(projection), newPosition);
			return Task.FromResult(new ProjectionAdvanceResult(
				ProjectionAdvanceOutcome.Applied, newPosition));
		}

		// Rewrites the state at the position the row already holds. Never creates: an absent row was
		// deleted, and deletion is how erasure removes personal data.
		public Task<ProjectionRefoldResult> RefoldAtPositionAsync(
			string id, Counter projection, long atPosition, CancellationToken cancellationToken)
		{
			if (!_rows.TryGetValue(id, out var row))
			{
				return Task.FromResult(new ProjectionRefoldResult(ProjectionRefoldOutcome.Vanished, null));
			}

			if (row.Position is not { } stored)
			{
				return Task.FromResult(new ProjectionRefoldResult(ProjectionRefoldOutcome.RequiresRebuild, null));
			}

			if (stored != atPosition)
			{
				return Task.FromResult(new ProjectionRefoldResult(ProjectionRefoldOutcome.Superseded, stored));
			}

			_rows[id] = (Clone(projection), atPosition);

			return Task.FromResult(new ProjectionRefoldResult(ProjectionRefoldOutcome.Applied, atPosition));
		}

		// Overwrites BOTH state and position of an EXISTING row, for a caller that folded the whole
		// stream from an empty seed. Unconditional on POSITION but conditional on EXISTENCE: an absent
		// row was deleted, deletion is how erasure removes personal data, and a replay must not restore it.
		public Task<ProjectionRebuildResult> RebuildAtPositionAsync(
			string id, Counter projection, long newPosition, CancellationToken cancellationToken)
		{
			ArgumentOutOfRangeException.ThrowIfNegative(newPosition);

			if (!_rows.ContainsKey(id))
			{
				return Task.FromResult(new ProjectionRebuildResult(ProjectionRebuildOutcome.Vanished));
			}

			_rows[id] = (Clone(projection), newPosition);

			return Task.FromResult(new ProjectionRebuildResult(ProjectionRebuildOutcome.Applied));
		}

		// Retired keys live in their own set, so removing every row keeps them.
		public Task<long?> GetRebuildFenceAsync(CancellationToken cancellationToken) => Task.FromResult<long?>(null);

		public Task<bool> ClearAsync(long? fencingToken, CancellationToken cancellationToken)
		{
			_rows.Clear();
			return Task.FromResult(true);
		}

		public Task<Counter?> GetByIdAsync(string id, CancellationToken cancellationToken) =>
			Task.FromResult(Get(id));

		public Task UpsertAsync(string id, Counter projection, CancellationToken cancellationToken)
		{
			if (_retired.Contains(id)) { throw new InvalidOperationException("Projection key is retired."); }
			_rows[id] = (Clone(projection), PositionOf(id));
			return Task.CompletedTask;
		}

		public Task DeleteAsync(string id, CancellationToken cancellationToken)
		{
			_ = Remove(id);
			return Task.CompletedTask;
		}

		public Task<IReadOnlyList<Counter>> QueryAsync(
			IDictionary<string, object>? filters, QueryOptions? options, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<Counter>>([.. _rows.Values.Select(static v => v.State)]);

		public Task<long> CountAsync(IDictionary<string, object>? filters, CancellationToken cancellationToken) =>
			Task.FromResult((long)_rows.Count);

		private static Counter Clone(Counter c) => new() { Total = c.Total };
	}
}
