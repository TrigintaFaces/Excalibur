// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Conformance kit for <see cref="IPositionedProjectionStore{TProjection}"/> — the contract that makes a
/// re-delivered event refusable.
/// </summary>
/// <remarks>
/// <para>
/// <b>The invariant every arm below is about.</b> For a projection <c>x</c> with stored position
/// <c>P(x)</c>: <c>state(x) = fold(apply, init, { e : pos(e) &lt;= P(x) })</c>. The position is not a
/// number the writer picks — it asserts WHICH PREFIX of the stream is folded into the state, and a write
/// is admissible only if it makes that true at the instant it commits.
/// </para>
/// <para>
/// <b>Two conjuncts, and a store that enforces only one passes half this kit.</b> A write must advance
/// FROM the position the caller read at (which orders concurrent writers) AND advance FORWARDS (which
/// refuses a re-delivery). They are independent: a store conditioning only on a version token accepts a
/// stale writer that happens to name a high position, and a store conditioning only on monotonicity
/// accepts a writer that folded a state it never read. <c>Refuse_a_position_that_does_not_advance</c> and
/// <c>Refuse_a_stale_expected_position</c> are the arms that separate them.
/// </para>
/// <para>
/// <b>Run this against real infrastructure.</b> Every interesting arm here is about what the ENGINE does
/// when two writers collide, and a mocked client returns whatever it was told — it cannot reproduce a
/// conditional write the server refuses. A kit satisfied by a mock certifies nothing.
/// </para>
/// <para>
/// <b>No arm here skips.</b> Unlike kits whose subject has optional capabilities, the capability IS the
/// subject: a store that does not provide it fails rather than reporting an unverified pass.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class MyStorePositionedProjectionConformanceTests : PositionedProjectionStoreConformanceTestKit
/// {
///     protected override Task&lt;IProjectionStore&lt;ConformanceProjection&gt;&gt; CreateStoreAsync() =&gt; ...;
///
///     [Fact]
///     public Task Create_when_nothing_is_stored_Test() =&gt; Create_when_nothing_is_stored();
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
public abstract class PositionedProjectionStoreConformanceTestKit : ConformanceTestKit
{
	/// <summary>
	/// Creates a store for the kit's projection type, backed by real infrastructure.
	/// </summary>
	/// <returns>The store under test.</returns>
	/// <remarks>
	/// Return the store as the consumer's apply path receives it — through any decorators it would
	/// normally be wrapped in. A kit run against the bare inner store certifies the provider and says
	/// nothing about the chain, and the chain is where a capability gets silently dropped.
	/// </remarks>
	protected abstract Task<IProjectionStore<ConformanceProjection>> CreateStoreAsync();

	/// <summary>
	/// Resolves the positioned capability, failing if it is absent.
	/// </summary>
	/// <returns>The positioned view of the store under test.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the store does not provide the capability.</exception>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	protected async Task<IPositionedProjectionStore<ConformanceProjection>> CreatePositionedStoreAsync()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false)
			?? throw new InvalidOperationException($"{nameof(CreateStoreAsync)} returned null.");

		return store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
			as IPositionedProjectionStore<ConformanceProjection>
			?? throw new InvalidOperationException(
				$"The store '{store.GetType().Name}' does not provide "
				+ "IPositionedProjectionStore<T>. Without it the apply path writes unconditionally, so an "
				+ "event re-delivered after a restart is folded a second time and an accumulating "
				+ "projection double-counts silently. This kit certifies that capability; a store that "
				+ "lacks it cannot pass, and must not be reported as unverified.");
	}

	/// <summary>A fresh identifier, so arms never collide in a shared backing store.</summary>
	/// <returns>An identifier unique to one arm's run.</returns>
	protected static string NewId() => "conformance-" + Guid.NewGuid().ToString("N");

	/// <summary>
	/// LIVENESS. A caller that read nothing creates the projection.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The arm that stops every safety arm below being satisfied by a store that refuses everything —
	/// the cheapest way never to double-apply, and the most expensive way to be wrong.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Create_when_nothing_is_stored()
	{
		RecordArmExecuted(nameof(Create_when_nothing_is_stored));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		var result = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 10, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(result, ProjectionAdvanceOutcome.Applied, nameof(Create_when_nothing_is_stored));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(projection is not null, "the created projection must be readable back");
		Require(position.ExpectedPositionOrNull == 10, $"the stored position must be the one written; was {Describe(position)}");

		// The KIND, not only the number. A store that inserted the state but recorded no position would
		// still satisfy the number check above through ExpectedPositionOrNull being compared to a value it
		// can only produce when Positioned -- but asserting the kind states the property directly instead
		// of relying on that, and it is the property the next writer reads.
		Require(
			position.Kind == ProjectionPositionKind.Positioned,
			"an insert must leave the row POSITIONED, so the next writer advances from a number rather "
			+ $"than having to treat it as a row nobody has positioned; read {Describe(position)}");

		// The STATE, not only the position. A store that wrote the position and dropped the state would
		// pass every assertion above while leaving the read model empty at a position that claims it is
		// folded -- which is the silent shape this whole contract exists to make impossible.
		Require(
			projection?.Total == 1,
			"the inserted state must be the one supplied; a position written without its state asserts a "
			+ "prefix the state does not hold");
	}

	/// <summary>
	/// SAFETY. A row the unconditional surface left unplaceable must never be adopted.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This is the arm that pins the UNPLACEABLE half of the two states a single "no position" sentinel
	/// used to collapse. Its sibling, <see cref="Refuse_a_row_that_carries_no_position"/>, drives a
	/// COMPLETE FOLD with no position number. Both writes are REFUSED -- a positioned write has no number
	/// to advance from in either -- with the same OUTCOME, since that reports only what the write did. What
	/// the pair separates is the stored READING: this arm requires the row to read back UNPLACEABLE and
	/// its sibling requires UNNUMBERED, so a store that dropped the position instead of recording the
	/// sentinel satisfies the refusal and fails here.
	/// </para>
	/// <para>
	/// <b>What goes wrong without it.</b> The unconditional write replaces the state with something not
	/// folded from any known prefix. If the next positioned write ADOPTS that row, it folds its batch
	/// onto unknown state and stamps its own position -- and the row then asserts "everything up to P
	/// is folded into me" about a state that does not contain it. Every event below P is missing from
	/// the read model and the stored position says otherwise. It is not bounded either: any later
	/// unconditional write puts the row back, so the miscount recurs without limit.
	/// </para>
	/// <para>
	/// <b>The refusal must be distinguishable from a supersede.</b> A superseded caller re-reads and
	/// retries; re-reading this row yields the same value and the same refusal, so reporting
	/// <see cref="ProjectionAdvanceOutcome.Superseded"/> here is an unbounded redelivery loop. The
	/// projection has to be rebuilt, and only a distinct outcome can say so.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable()
	{
		RecordArmExecuted(nameof(Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable));

		var store = await CreateStoreAsync().ConfigureAwait(false);
		var positioned = store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
			as IPositionedProjectionStore<ConformanceProjection>
			?? throw new InvalidOperationException("the store does not provide the positioned capability");

		var id = NewId();

		// POSITION IT FIRST, and this is the half that makes the arm non-vacuous. The defect lives in
		// the transition FROM positioned TO unconditionally-written, and on a store whose upsert is an
		// insert-or-update the two arms are different statements. An arm that only ever writes a fresh
		// id exercises the INSERT arm alone and passes straight over a store that drops the position on
		// UPDATE -- measured: with the update arm reverted to the old sentinel, the fresh-id version of
		// this arm still reported PASS.
		var seeded = await positioned
			.UpsertAtPositionAsync(
				id, Projection(id, 1), expectedPosition: null, newPosition: 5, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(
			seeded,
			ProjectionAdvanceOutcome.Applied,
			nameof(Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable) + " (precondition)");

		// The blind surface, now landing on a row that HAD a position: the store cannot relate this
		// state to the stream, and the position it used to hold is destroyed.
		await store.UpsertAsync(id, Projection(id, 3), CancellationToken.None).ConfigureAwait(false);

		var (_, blind) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			blind.Kind == ProjectionPositionKind.Unplaceable,
			"an unconditional write must record that the state is UNPLACEABLE, not merely that it has "
			+ "no number. Dropping the position instead makes this row indistinguishable from one "
			+ $"holding a complete fold, which is the defect; read {Describe(blind)}");

		var refused = await positioned
			.UpsertAtPositionAsync(
				id, Projection(id, 4), blind.ExpectedPositionOrNull, newPosition: 7, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(
			refused,
			ProjectionAdvanceOutcome.Unplaceable,
			nameof(Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable));

		// NO POSITION IS REPORTED, and that is not cosmetic. An unplaceable row holds a sentinel, not a
		// coordinate, so a provider that passed the raw stored value back here would hand the caller a
		// negative number to compare against an attempted position -- and the live settle predicate
		// compares exactly that way, so a sentinel arriving as a position decides a terminal refusal by
		// arithmetic on a value that means "there is no value".
		Require(
			refused.CurrentPosition is null,
			"a terminal refusal must report NO position: the row holds a sentinel rather than a "
			+ $"coordinate, and a caller comparing it as a number is comparing against a marker; reported "
			+ $"{Describe(refused.CurrentPosition)}");

		var (projection, after) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			after.Kind == ProjectionPositionKind.Unplaceable,
			$"a refused write must not have moved the position; read {Describe(after)}");
		Require(
			projection?.Total == 3,
			"a refused write must not have changed the state either -- a partial application would be "
			+ "worse than the refusal it accompanies");
	}

	/// <summary>
	/// SAFETY. A caller that read nothing may not overwrite a projection another writer is advancing.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The late starter: a processor that begins after another has been folding for a while reads the
	/// projection before it exists, and must not be allowed to reset it.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_late_starter_that_claims_absence()
	{
		RecordArmExecuted(nameof(Refuse_a_late_starter_that_claims_absence));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 5), expectedPosition: null, newPosition: 50, CancellationToken.None)
			.ConfigureAwait(false);

		var late = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 99, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(late, ProjectionAdvanceOutcome.Superseded, nameof(Refuse_a_late_starter_that_claims_absence));
		Require(
			late.CurrentPosition == 50,
			$"a refusal must report the position that beat it, so the caller can tell whether it is behind "
			+ $"or already done; reported {Describe(late.CurrentPosition)}");

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(position.ExpectedPositionOrNull == 50, $"the refused write must not have landed; position is {Describe(position)}");
		Require(projection?.Total == 5, "the refused write must not have replaced the state");
	}

	/// <summary>
	/// SAFETY. A row carrying no position number is REFUSED, never adopted.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>A caller that read no position knows nothing about which prefix the stored state covers.</b>
	/// Adopting the row -- folding this batch onto that state and stamping this batch's position -- makes
	/// the row assert a prefix nobody established. Whatever is folded into the state above this batch is
	/// then claimed as present when it is not, and nothing downstream can observe it: the row is
	/// well-formed and every value in it was written correctly. That is not a conservative approximation
	/// of the fold invariant; it makes the equality FALSE in the direction that loses data.
	/// </para>
	/// <para>
	/// <b>The refusal must be distinguishable from a supersede, and that is the whole of it.</b> A
	/// superseded caller re-reads and retries; re-reading this row yields the same value and the same
	/// refusal, so <see cref="ProjectionAdvanceOutcome.Superseded"/> here is an unbounded redelivery loop
	/// against a projection only a rebuild can repair. The arm names
	/// <see cref="ProjectionAdvanceOutcome.Unplaceable"/> rather than asserting "not Applied", because a
	/// provider reporting <see cref="ProjectionAdvanceOutcome.Superseded"/> with no position would satisfy
	/// the weaker form while telling its caller to spin forever.
	/// </para>
	/// <para>
	/// Its liveness sibling is <see cref="Rebuild_repairs_a_row_that_carries_no_position"/>. Without that
	/// arm this one is satisfied by a store that refuses everything -- the cheapest way never to
	/// double-apply and the most expensive way to be wrong -- and the refusal would be a permanent stall
	/// rather than a repairable one.
	/// </para>
	/// <para>
	/// Distinct from <see cref="Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable"/>: that arm
	/// drives the row through the blind surface, which records that the state is a fold over NO prefix.
	/// This one writes a COMPLETE fold whose coordinate is unknown -- the weaker and more sympathetic
	/// claim, and the one a store is most tempted to adopt. Both expect the same OUTCOME, because the
	/// outcome reports what the write did; what the two arms separate is the stored READING, which each
	/// asserts for its own kind.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_row_that_carries_no_position()
	{
		RecordArmExecuted(nameof(Refuse_a_row_that_carries_no_position));

		var store = await CreateStoreAsync().ConfigureAwait(false);
		var positioned = store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
			as IPositionedProjectionStore<ConformanceProjection>
			?? throw new InvalidOperationException("the store does not provide the positioned capability");

		var id = NewId();

		// Written the way a save path or a rebuild with no global numbers writes it: a COMPLETE FOLD whose
		// prefix has no global position number. NOT through the blind UpsertAsync -- that records the
		// strictly stronger "not a fold over any prefix", and an arm built on it would be re-testing the
		// case its sibling already owns.
		await positioned.UpsertUnnumberedAsync(id, Projection(id, 3), CancellationToken.None)
			.ConfigureAwait(false);

		var (_, before) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			before.Kind == ProjectionPositionKind.Unnumbered,
			"a state written as a complete fold with no position NUMBER must read back as UNNUMBERED, which "
			+ "is what says the stored state can still be READ as a complete answer while it waits to be "
			+ $"rebuilt; read {Describe(before)}");

		var refused = await positioned
			.UpsertAtPositionAsync(
				id, Projection(id, 4), before.ExpectedPositionOrNull, newPosition: 7, CancellationToken.None)
			.ConfigureAwait(false);

		// UNPLACEABLE, and specifically NOT Superseded. The outcome reports that there was no number to
		// advance from, which is what the write established; it does not claim anything about the stored
		// state, because the store classified its refusal against a read taken at a different instant.
		// Superseded is the arm that must not be reached: it invites a re-read and a retry, and there is
		// nothing to retry toward -- nothing about a numberless row changes on its own, so the caller would
		// redeliver forever. Asserting merely "not Applied" would pass against a provider reporting
		// Superseded, so the arm names the member.
		AssertOutcome(
			refused,
			ProjectionAdvanceOutcome.Unplaceable,
			nameof(Refuse_a_row_that_carries_no_position));

		Require(
			refused.CurrentPosition is null,
			"a terminal refusal must report NO position: the row holds a sentinel rather than a coordinate, "
			+ "and the live settle predicate compares a reported position as a NUMBER, so a sentinel arriving "
			+ $"here decides a refusal by arithmetic on a marker; reported {Describe(refused.CurrentPosition)}");

		var (projection, after) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			after.Kind == ProjectionPositionKind.Unnumbered,
			$"a refused write must not have moved the position; read {Describe(after)}");
		Require(
			projection?.Total == 3,
			"a refused write must not have changed the state either -- a partial application would be worse "
			+ "than the refusal it accompanies");
	}

	/// <summary>
	/// LIVENESS. A rebuild repairs a row carrying no position, so the refusal above is not a stall.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>This arm is what makes the refusal legitimate.</b> Refusing a numberless row would be a silent
	/// PERMANENT STALL if such a row had no exit: the caller reads no position, so it claims none, so it
	/// is refused -- and the next attempt reads none again and is refused identically, forever.
	/// <see cref="IPositionedProjectionStore{TProjection}.RebuildAtPositionAsync"/> is the exit. It writes
	/// the state and the position together with no expectation to satisfy, for a caller that folded the
	/// whole stream from an empty seed and can therefore number the row from what it folded.
	/// </para>
	/// <para>
	/// Without this arm the safety arm above is satisfied by a store that refuses every write, which is
	/// why the two are a pair rather than one check.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Rebuild_repairs_a_row_that_carries_no_position()
	{
		RecordArmExecuted(nameof(Rebuild_repairs_a_row_that_carries_no_position));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		await store.UpsertUnnumberedAsync(id, Projection(id, 3), CancellationToken.None)
			.ConfigureAwait(false);

		var (_, before) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		Require(
			before.Kind == ProjectionPositionKind.Unnumbered,
			"the arm proves nothing about a repair unless the row first carries no number; read "
			+ $"{Describe(before)}");

		var rebuilt = await store
			.RebuildAtPositionAsync(id, Projection(id, 9), newPosition: 7, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			rebuilt.Outcome == ProjectionRebuildOutcome.Applied,
			$"{nameof(Rebuild_repairs_a_row_that_carries_no_position)}: expected "
			+ $"{ProjectionRebuildOutcome.Applied} but the store reported {rebuilt.Outcome}. A row carrying no "
			+ "number is refused by the advancing write, so a store that cannot repair it here has turned that "
			+ "refusal into a permanent stall");

		var (projection, after) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			after.Kind == ProjectionPositionKind.Positioned && after.ExpectedPositionOrNull == 7,
			"the repaired row must read back POSITIONED at the number the rebuild wrote, or it is still "
			+ $"unadvanceable and nothing was repaired; read {Describe(after)}");
		Require(
			projection?.Total == 9,
			"the repaired row must carry the rebuilt state; a position written without its state asserts a "
			+ "prefix the state does not hold");
	}

	/// <summary>
	/// LIVENESS. A caller that advances from the position it read succeeds.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Advance_from_the_position_it_read()
	{
		RecordArmExecuted(nameof(Advance_from_the_position_it_read));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 20, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, readAt) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		var result = await store
			.UpsertAtPositionAsync(id, Projection(id, 2), readAt.ExpectedPositionOrNull, newPosition: 21, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(result, ProjectionAdvanceOutcome.Applied, nameof(Advance_from_the_position_it_read));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(position.ExpectedPositionOrNull == 21, $"the position must advance to the written value; was {Describe(position)}");
		Require(projection?.Total == 2, "the state written alongside the position must be the one stored");
	}

	/// <summary>
	/// SAFETY, first conjunct. A writer holding a stale read is refused even though its position is higher.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <b>The arm a monotonicity-only store fails.</b> Elasticsearch's external versioning, and any
	/// "write if newer" rule, accepts this write: 30 is greater than 25, so it lands — and the state it
	/// lands was folded from position 20, so every event between 20 and 25 is silently dropped from the
	/// projection while its position claims they are in it.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_stale_expected_position()
	{
		RecordArmExecuted(nameof(Refuse_a_stale_expected_position));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 20, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, staleRead) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		// Another writer advances it while the first holds its read.
		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 2), staleRead.ExpectedPositionOrNull, newPosition: 25, CancellationToken.None)
			.ConfigureAwait(false);

		// The first writer now writes a HIGHER position from its STALE read.
		var stale = await store
			.UpsertAtPositionAsync(id, Projection(id, 99), staleRead.ExpectedPositionOrNull, newPosition: 30, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(stale, ProjectionAdvanceOutcome.Superseded, nameof(Refuse_a_stale_expected_position));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			position.ExpectedPositionOrNull == 25,
			"a higher position written from a stale read must NOT land: the state it carries was folded "
			+ $"without the events in between. Position is {Describe(position)}");
		Require(projection?.Total == 2, "the stale writer's state must not have replaced the current state");
	}

	/// <summary>
	/// SAFETY, second conjunct. A re-delivery that recomputes the same position is refused.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <b>The arm a compare-and-set-only store fails.</b> The caller obtained its expected value BY
	/// READING IT, so a re-delivered batch satisfies the comparison by construction. Only monotonicity
	/// refuses it — which is precisely why both conjuncts are required and neither substitutes.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_position_that_does_not_advance()
	{
		RecordArmExecuted(nameof(Refuse_a_position_that_does_not_advance));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 4), expectedPosition: null, newPosition: 40, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, readAt) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		// The batch arrives again. The caller reads 40, folds it, and recomputes 40.
		var replay = await store
			.UpsertAtPositionAsync(id, Projection(id, 8), readAt.ExpectedPositionOrNull, newPosition: 40, CancellationToken.None)
			.ConfigureAwait(false);

		AssertOutcome(replay, ProjectionAdvanceOutcome.Superseded, nameof(Refuse_a_position_that_does_not_advance));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(position.ExpectedPositionOrNull == 40, $"the refused replay must not move the position; it is {Describe(position)}");
		Require(
			projection?.Total == 4,
			"the re-delivered batch must not have been folded a second time -- this is the double-count "
			+ "the whole contract exists to make impossible");
	}

	/// <summary>
	/// SAFETY. A deleted projection is reported as vanished and is NOT recreated.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// Deletion is how erasure removes personal data. A store that recreates the row from a replay
	/// reinstates a subject's data after it was erased, which is a compliance failure and not merely a
	/// correctness one.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Report_a_deleted_projection_as_vanished_without_recreating_it()
    {
        RecordArmExecuted(nameof(Report_a_deleted_projection_as_vanished_without_recreating_it));
        var store = await CreateStoreAsync().ConfigureAwait(false);
        var positioned = store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
            as IPositionedProjectionStore<ConformanceProjection>
            ?? throw new InvalidOperationException("the store does not provide the positioned capability");
        await AssertNativePagingOffsetOverflowAsync(store).ConfigureAwait(false);
        var initialCount = await store.CountAsync(null, CancellationToken.None).ConfigureAwait(false);
        foreach (var initiallyPresent in new[] { false, true })
        {
            var id = NewId();
            if (initiallyPresent)
            {
                _ = await positioned.UpsertAtPositionAsync(id, Projection(id, 1), null, 60, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            await store.DeleteAsync(id, CancellationToken.None).ConfigureAwait(false);
            await store.DeleteAsync(id, CancellationToken.None).ConfigureAwait(false);
            var (projection, observed) = await positioned.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);
            Require(projection is null && observed.Kind == ProjectionPositionKind.Retired,
                "a fresh read must distinguish terminal retirement from a never-created key");
            Require(await store.GetByIdAsync(id, CancellationToken.None).ConfigureAwait(false) is null,
                "a marker must not deserialize into consumer state");
            foreach (var expected in new long?[] { null, 60 })
            {
                var result = await positioned.UpsertAtPositionAsync(id, Projection(id, 2), expected, 61, CancellationToken.None)
                    .ConfigureAwait(false);
                AssertOutcome(result, ProjectionAdvanceOutcome.Vanished, "fresh and stale writers must respect deletion");
            }
            var refold = await positioned.RefoldAtPositionAsync(id, Projection(id, 2), 60, CancellationToken.None).ConfigureAwait(false);
            Require(refold.Outcome == ProjectionRefoldOutcome.Vanished, "refold must not resurrect a retired key");
            var rebuild = await positioned.RebuildAtPositionAsync(id, Projection(id, 2), 61, CancellationToken.None).ConfigureAwait(false);
            Require(rebuild.Outcome == ProjectionRebuildOutcome.Vanished, "rebuild must not resurrect a retired key");
            foreach (var write in new Func<Task>[]
            {
                () => store.UpsertAsync(id, Projection(id, 2), CancellationToken.None),
                () => positioned.UpsertUnnumberedAsync(id, Projection(id, 2), CancellationToken.None),
            })
            {
                var refused = false;
                try { await write().ConfigureAwait(false); }
                catch (InvalidOperationException) { refused = true; }
                Require(refused, "blind and unnumbered writes must explicitly refuse retirement");
            }
            Require((await positioned.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false)).Position.Kind
                == ProjectionPositionKind.Retired, "every refused writer must preserve the durable marker");
            Require(!(await store.QueryAsync(null, null, CancellationToken.None).ConfigureAwait(false)).Any(row => row.Id == id),
                "queries must exclude markers before deserialization");
            var page = await store.QueryPagedAsync(null, 1, 20, null, CancellationToken.None).ConfigureAwait(false);
            Require(!page.Items.Any(row => row.Id == id) && page.TotalItems == initialCount,
                "offset pages and their totals must hide retired keys");
            if (store.GetService(typeof(ICursorProjectionStore<ConformanceProjection>))
                is ICursorProjectionStore<ConformanceProjection> cursorStore)
            {
                var cursorPage = await cursorStore.QueryCursorAsync(null, null, 20, CancellationToken.None).ConfigureAwait(false);
                Require(!cursorPage.Items.Any(row => row.Id == id), "cursor pages must hide retired keys");
            }
        }
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var id = NewId();
            await Task.WhenAll(
                store.DeleteAsync(id, CancellationToken.None),
                positioned.UpsertAtPositionAsync(id, Projection(id, 1), null, 1, CancellationToken.None)).ConfigureAwait(false);
            var observed = await positioned.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);
            Require(observed.Projection is null && observed.Position.Kind == ProjectionPositionKind.Retired,
                "delete racing the first insert must leave a terminal marker in either serialization order");
        }
        for (var writeKind = 0; writeKind < 5; writeKind++)
        {
            var id = NewId();
            _ = await positioned.UpsertAtPositionAsync(id, Projection(id, 1), null, 1, CancellationToken.None).ConfigureAwait(false);
            async Task RaceWriteAsync()
            {
                try
                {
                    switch (writeKind)
                    {
                        case 0: await store.UpsertAsync(id, Projection(id, 2), CancellationToken.None).ConfigureAwait(false); break;
                        case 1: await positioned.UpsertUnnumberedAsync(id, Projection(id, 2), CancellationToken.None).ConfigureAwait(false); break;
                        case 2: _ = await positioned.UpsertAtPositionAsync(id, Projection(id, 2), 1, 2, CancellationToken.None).ConfigureAwait(false); break;
                        case 3: _ = await positioned.RefoldAtPositionAsync(id, Projection(id, 2), 1, CancellationToken.None).ConfigureAwait(false); break;
                        default: _ = await positioned.RebuildAtPositionAsync(id, Projection(id, 2), 2, CancellationToken.None).ConfigureAwait(false); break;
                    }
                }
                catch (InvalidOperationException) when (writeKind < 2)
                {
                    // Void write surfaces refuse a retirement that won the race by throwing.
                }
            }
            await Task.WhenAll(RaceWriteAsync(), store.DeleteAsync(id, CancellationToken.None)).ConfigureAwait(false);
            var observed = await positioned.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);
            Require(observed.Projection is null && observed.Position.Kind == ProjectionPositionKind.Retired,
                "every write surface racing deletion must leave the key retired");
        }
        Require(await store.CountAsync(null, CancellationToken.None).ConfigureAwait(false) == initialCount,
            "count must exclude every marker, including deletion of never-created keys");
        var survivor = "z-live-" + NewId();
        await store.UpsertAsync(survivor, Projection(survivor, 3), CancellationToken.None).ConfigureAwait(false);
        var visibleIds = new HashSet<string>(StringComparer.Ordinal);
        for (var pageNumber = 1; pageNumber <= initialCount + 1; pageNumber++)
        {
            var page = await store.QueryPagedAsync(null, pageNumber, 1,
                new QueryOptions(OrderBy: nameof(ConformanceProjection.Id)), CancellationToken.None).ConfigureAwait(false);
            Require(page.TotalItems == initialCount + 1 && page.Items.Count == 1,
                "retirement must be filtered before offset pagination, without dropping live rows");
            _ = visibleIds.Add(page.Items[0].Id);
        }
        Require(visibleIds.Contains(survivor), "offset traversal must reach the live survivor behind retired keys");
        if (store.GetService(typeof(ICursorProjectionStore<ConformanceProjection>))
            is ICursorProjectionStore<ConformanceProjection> mixedCursorStore)
        {
            string? cursor = null;
            visibleIds.Clear();
            for (var pages = 0; pages <= initialCount + 2; pages++)
            {
                var page = await mixedCursorStore.QueryCursorAsync(null, cursor, 1, CancellationToken.None).ConfigureAwait(false);
                foreach (var item in page.Items) { _ = visibleIds.Add(item.Id); }
                cursor = page.NextCursor;
                if (cursor is null) { break; }
            }
            Require(cursor is null && visibleIds.Count == initialCount + 1 && visibleIds.Contains(survivor),
                "cursor traversal must return every live row without exposing markers or stopping prematurely");
        }
        await store.DeleteAsync(survivor, CancellationToken.None).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Conformance tests exercise consumer-configured projection serializers.")]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Conformance tests exercise consumer-configured projection serializers.")]
    private static async Task AssertNativePagingOffsetOverflowAsync(IProjectionStore<ConformanceProjection> store)
    {
        if (store.GetService(typeof(IPageableProjectionStore<ConformanceProjection>))
            is IPageableProjectionStore<ConformanceProjection> nativePaging)
        {
            var overflowRejected = false;
            try { _ = await nativePaging.QueryPagedAsync(null, int.MaxValue, 2, null, CancellationToken.None).ConfigureAwait(false); }
            catch (OverflowException) { overflowRejected = true; }
            Require(overflowRejected, "native pagination must reject an overflowing offset instead of wrapping it");
        }
    }

	/// <summary>
	/// SAFETY, third obligation. Exactly one of two writers racing from the same read succeeds.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The property the whole contract is for, stated directly. Both writers read the same position and
	/// both name a higher one, so a store enforcing only monotonicity accepts BOTH and the loser's fold
	/// silently replaces the winner's.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Admit_exactly_one_of_two_writers_racing_from_one_read()
	{
		RecordArmExecuted(nameof(Admit_exactly_one_of_two_writers_racing_from_one_read));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 70, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, readAt) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		var first = store.UpsertAtPositionAsync(
			id, Projection(id, 2), readAt.ExpectedPositionOrNull, newPosition: 71, CancellationToken.None);
		var second = store.UpsertAtPositionAsync(
			id, Projection(id, 3), readAt.ExpectedPositionOrNull, newPosition: 72, CancellationToken.None);

		var outcomes = await Task.WhenAll(first, second).ConfigureAwait(false);
		var applied = outcomes.Count(static o => o.Outcome == ProjectionAdvanceOutcome.Applied);

		Require(
			applied == 1,
			"exactly one writer advancing from the same read may succeed; "
			+ $"{applied.ToString(System.Globalization.CultureInfo.InvariantCulture)} did. Both folded from "
			+ "the same state, so admitting both loses whatever the loser overwrote.");
	}

	/// <summary>
	/// The state and the position a read returns describe the same write.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>Read what this arm does NOT establish before relying on it.</b> The property worth having is
	/// ATOMICITY: a store that fetches state and position in two round trips can return a state from
	/// after a write paired with the position from before it, and the caller then re-folds events
	/// already present with no individual value having been wrong. This arm cannot detect that. It
	/// drives the store sequentially, with no writer interleaved between the two fetches, so a
	/// two-round-trip store passes it.
	/// </para>
	/// <para>
	/// What it does establish is the weaker pairing property: after a write, a read returns THAT
	/// write's state together with THAT write's position, rather than mixing one write's state with
	/// another's. That catches a store which stamps the position from somewhere other than the write it
	/// just performed, which is a real and easy mistake — but it is not atomicity, and the kit does not
	/// claim it. Establishing atomicity needs a writer interleaved between the two fetches, which is
	/// not expressible against an arbitrary store through this contract.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Read_the_state_and_its_position_as_one_observation()
	{
		RecordArmExecuted(nameof(Read_the_state_and_its_position_as_one_observation));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 80, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, first) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 2), first.ExpectedPositionOrNull, newPosition: 81, CancellationToken.None)
			.ConfigureAwait(false);

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection?.Total == 2 && position.ExpectedPositionOrNull == 81,
			"the state and the position must come from the same instant: read "
			+ $"Total={Describe(projection?.Total)} with position {Describe(position)}, which pairs one "
			+ "write's state with another write's position");
	}

	/// <summary>
	/// SAFETY. An UNCONDITIONAL write onto a positioned row invalidates the position.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>This is the obligation everyone forgets, and the two ways of getting it wrong fail
	/// differently.</b> `UpsertAsync` replaces the state with something the store cannot place in the
	/// stream — it was not folded from any known prefix. If the stored position survives that write,
	/// the row now asserts "everything up to P is folded into me" about a state that does not contain
	/// it, and the very next conditional write FILTERS OUT events as already-applied that were never
	/// applied. Those events are gone from the projection permanently and nothing downstream can tell:
	/// the row is well-formed and every value in it was written correctly.
	/// </para>
	/// <para>
	/// The other outcome is the correct one and is what a whole-document replacement does for free: the
	/// position is dropped, the row reads as carrying none, and the next conditional write is REFUSED --
	/// it has no number to advance from. The projection stops advancing until it is rebuilt, which is a
	/// loud failure an operator can act on rather than a silent miscount nothing downstream can see.
	/// A surviving stale position destroys the only evidence that anything is wrong. So the required end
	/// state is NO ESTABLISHED POSITION — either absent or the store's sentinel — never the stale one.
	/// </para>
	/// <para>
	/// Note this is a different case from <see cref="Refuse_a_row_that_carries_no_position"/>, which
	/// writes a complete fold to an id that was never positioned. The defect lives specifically in the
	/// transition FROM positioned TO unconditionally-written, and an arm that only covers a fresh id
	/// passes straight over it.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public virtual async Task Invalidate_the_position_when_an_unconditional_write_replaces_the_state()
	{
		RecordArmExecuted(nameof(Invalidate_the_position_when_an_unconditional_write_replaces_the_state));

		var store = await CreateStoreAsync().ConfigureAwait(false)
			?? throw new InvalidOperationException($"{nameof(CreateStoreAsync)} returned null.");

		var positioned = store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
			as IPositionedProjectionStore<ConformanceProjection>
			?? throw new InvalidOperationException("the store does not provide the positioned capability");

		var id = NewId();

		// Establish a position first. THIS is what makes the arm different from its numberless sibling.
		_ = await positioned
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 90, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, established) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			established.ExpectedPositionOrNull == 90,
			$"the arm cannot test anything unless a position was established first; read {Describe(established)}");

		// Now the unconditional surface writes over it.
		await store.UpsertAsync(id, Projection(id, 7), CancellationToken.None).ConfigureAwait(false);

		var (projection, after) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection?.Total == 7,
			"the unconditional write must actually have replaced the state, or this arm proves nothing");

		// TWO assertions, and the second is the one that survives a change to the sentinel. The first
		// pins the shape a caller sees today. The second pins the PROPERTY -- the stale position must
		// not outlive the state it described -- and stays meaningful whatever value a store adopts to
		// mean "no established position", because it names the specific value that must be gone.
		Require(
			after.ExpectedPositionOrNull is null,
			"an unconditional write must leave NO established position: the state it wrote was not folded "
			+ "from any known prefix, so a surviving position asserts a prefix the state does not contain "
			+ $"and the next conditional write silently skips real events. Read {Describe(after)}.");

		Require(
			after != established,
			$"the position {Describe(established)} survived an unconditional write that replaced the "
			+ "state. It now certifies a prefix the stored state does not contain, and the next "
			+ "conditional write will find its equality conjunct satisfied by construction and accept -- "
			+ "filtering out events as already-applied that were never applied. Those events are lost "
			+ "from the projection permanently and nothing downstream can observe it.");
	}

	/// <summary>
	/// LIVENESS. A re-fold rewrites the state and leaves the position exactly where it was.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>Why the operation exists at all.</b> Erasure mutates events IN PLACE, so the fold beneath a
	/// position changes while the position stays fixed. The advancing write cannot express that — it
	/// requires the new position to exceed the stored one, so a caught-up row is refused and the refusal
	/// reads as "someone is ahead, you are done". This arm is the one that fails against a store which
	/// simply forwards a re-fold to the advancing statement.
	/// </para>
	/// <para>
	/// It is the liveness arm for the whole re-fold set: without it, every safety arm below is satisfied
	/// by a store that refuses every re-fold.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refold_the_state_at_the_position_the_row_already_holds()
	{
		RecordArmExecuted(nameof(Refold_the_state_at_the_position_the_row_already_holds));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 5), expectedPosition: null, newPosition: 100, CancellationToken.None)
			.ConfigureAwait(false);

		// The events at or below 100 changed -- an erasure tombstoned one of them -- so the same prefix
		// now folds to a different state.
		var result = await store
			.RefoldAtPositionAsync(id, Projection(id, 2), atPosition: 100, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(result, ProjectionRefoldOutcome.Applied, nameof(Refold_the_state_at_the_position_the_row_already_holds));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection?.Total == 2,
			$"the re-folded state must have replaced the stored one; read Total={Describe(projection?.Total)}. "
			+ "A store that refuses here leaves an erased subject's data in the projection while the "
			+ "caller is told the recovery succeeded.");
		Require(
			position.ExpectedPositionOrNull == 100,
			$"a re-fold must not move the position; it is {Describe(position)}. The prefix the state "
			+ "covers is unchanged -- only its contents moved -- and retreating the position makes the "
			+ "row look behind, so the next batch re-folds events it already has.");
	}

	/// <summary>
	/// SAFETY. A re-fold is refused when another writer advanced the row in the meantime.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <b>This is the arm that proves dropping monotonicity did not drop the ordering conjunct.</b> A
	/// re-fold does not advance, so the only condition left is that the row still holds the position
	/// named. A store that implements the re-fold as an unconditional replace passes every other arm in
	/// this set and fails this one.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_refold_when_the_row_advanced_after_the_read()
	{
		RecordArmExecuted(nameof(Refuse_a_refold_when_the_row_advanced_after_the_read));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 110, CancellationToken.None)
			.ConfigureAwait(false);

		var (_, readAt) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		// A live processor advances the row between the caller's read and its re-fold.
		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 3), readAt.ExpectedPositionOrNull, newPosition: 111, CancellationToken.None)
			.ConfigureAwait(false);

		var refold = await store
			.RefoldAtPositionAsync(id, Projection(id, 9), atPosition: 110, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(refold, ProjectionRefoldOutcome.Superseded, nameof(Refuse_a_refold_when_the_row_advanced_after_the_read));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(position.ExpectedPositionOrNull == 111, $"the refused re-fold must not move the position; it is {Describe(position)}");
		Require(
			projection?.Total == 3,
			$"the refused re-fold must not have written; read Total={Describe(projection?.Total)}");
		Require(
			refold.CurrentPosition == 111,
			"a refusal must report what the row holds now so the caller can replay against it; "
			+ $"reported {Describe(refold.CurrentPosition)}");
	}

	/// <summary>
	/// SAFETY. A re-fold naming a position the row does not hold is refused.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// Distinct from the arm above: there the caller was overtaken in flight, here it arrived stale. Both
	/// must be refused, and a store that compares against the wrong column passes one and fails the other.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_refold_at_a_position_the_row_does_not_hold()
	{
		RecordArmExecuted(nameof(Refuse_a_refold_at_a_position_the_row_does_not_hold));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 4), expectedPosition: null, newPosition: 120, CancellationToken.None)
			.ConfigureAwait(false);

		var refold = await store
			.RefoldAtPositionAsync(id, Projection(id, 8), atPosition: 119, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(refold, ProjectionRefoldOutcome.Superseded, nameof(Refuse_a_refold_at_a_position_the_row_does_not_hold));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(position.ExpectedPositionOrNull == 120, $"the refused re-fold must not move the position; it is {Describe(position)}");
		Require(projection?.Total == 4, $"the refused re-fold must not have written; read Total={Describe(projection?.Total)}");
	}

	/// <summary>
	/// SAFETY. A row carrying no established position yields RequiresRebuild, not Superseded.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The distinction is the whole point of the fourth outcome. <c>Superseded</c> tells the caller to
	/// re-read and try again, which here loops forever: nothing about an unpositioned row changes on its
	/// own, so there is never a position to match. <c>RequiresRebuild</c> is terminal and the caller
	/// escalates.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public virtual async Task Report_requires_rebuild_for_a_row_with_no_established_position()
	{
		RecordArmExecuted(nameof(Report_requires_rebuild_for_a_row_with_no_established_position));

		var store = await CreateStoreAsync().ConfigureAwait(false)
			?? throw new InvalidOperationException($"{nameof(CreateStoreAsync)} returned null.");

		var positioned = store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
			as IPositionedProjectionStore<ConformanceProjection>
			?? throw new InvalidOperationException("the store does not provide the positioned capability");

		var id = NewId();

		_ = await positioned
			.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: 130, CancellationToken.None)
			.ConfigureAwait(false);

		// The unconditional surface invalidates the position -- the established route to an unpositioned
		// row, and the one the framework itself produces.
		await store.UpsertAsync(id, Projection(id, 7), CancellationToken.None).ConfigureAwait(false);

		var (_, invalidated) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			invalidated.Kind == ProjectionPositionKind.Unplaceable,
			"the arm cannot test anything unless the unconditional write left the row UNPLACEABLE first. "
			+ "Reading merely 'no number' here would let a store pass by dropping the position, which is "
			+ $"the conflation this suite exists to catch; read {Describe(invalidated)}");

		var refold = await positioned
			.RefoldAtPositionAsync(id, Projection(id, 2), atPosition: 130, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(
			refold,
			ProjectionRefoldOutcome.RequiresRebuild,
			nameof(Report_requires_rebuild_for_a_row_with_no_established_position));
	}

	/// <summary>
	/// SAFETY. A re-fold against a row holding a COMPLETE FOLD with no number is terminal, not superseded.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// The sibling of <see cref="Report_requires_rebuild_for_a_row_with_no_established_position"/>, which
	/// drives the row through the blind surface and so tests the UNPLACEABLE kind. This one writes a
	/// complete fold with no number, and a store discriminating on the wrong condition -- testing
	/// <c>== Unplaceable</c> where it should test <c>!= Positioned</c> -- passes that arm and fails this one.
	/// </para>
	/// <para>
	/// <b>Superseded is the answer that must not appear.</b> It tells the caller to re-read and retry, and
	/// nothing about a numberless row changes on its own, so there is never a position to match: the caller
	/// loops forever. <see cref="ProjectionRefoldOutcome.RequiresRebuild"/> is terminal and the caller
	/// escalates. That is the distinction the fourth outcome exists for, and an erasure remedy is what runs
	/// into it -- a re-fold is the operation erasure needs.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Report_requires_rebuild_for_a_refold_against_an_unnumbered_row()
	{
		RecordArmExecuted(nameof(Report_requires_rebuild_for_a_refold_against_an_unnumbered_row));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		await store.UpsertUnnumberedAsync(id, Projection(id, 3), CancellationToken.None)
			.ConfigureAwait(false);

		var (_, before) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);

		Require(
			before.Kind == ProjectionPositionKind.Unnumbered,
			"the arm tests nothing unless the row first holds a complete fold with no number; read "
			+ $"{Describe(before)}");

		var refold = await store
			.RefoldAtPositionAsync(id, Projection(id, 8), atPosition: 160, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(
			refold,
			ProjectionRefoldOutcome.RequiresRebuild,
			nameof(Report_requires_rebuild_for_a_refold_against_an_unnumbered_row));

		Require(
			refold.CurrentPosition is null,
			"a terminal refusal must report NO position: the row holds a sentinel rather than a coordinate, "
			+ $"and a caller comparing it as a number compares against a marker; reported "
			+ $"{Describe(refold.CurrentPosition)}");

		var (projection, after) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			after.Kind == ProjectionPositionKind.Unnumbered,
			$"the refused re-fold must not have moved the position; read {Describe(after)}");
		Require(
			projection?.Total == 3,
			"the refused re-fold must not have written either -- a partial application would be worse than "
			+ "the refusal it accompanies");
	}

	/// <summary>
	/// SAFETY. Re-folding twice at the same position is idempotent.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// This arm is what discharges the safety argument for an operation that does not advance. Without
	/// it, "repeating a re-fold is harmless because it writes the same bytes" is prose; with it, it is a
	/// measured property of every provider.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Apply_the_same_refold_twice_without_changing_the_result()
	{
		RecordArmExecuted(nameof(Apply_the_same_refold_twice_without_changing_the_result));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		_ = await store
			.UpsertAtPositionAsync(id, Projection(id, 6), expectedPosition: null, newPosition: 140, CancellationToken.None)
			.ConfigureAwait(false);

		var first = await store
			.RefoldAtPositionAsync(id, Projection(id, 3), atPosition: 140, CancellationToken.None)
			.ConfigureAwait(false);

		var second = await store
			.RefoldAtPositionAsync(id, Projection(id, 3), atPosition: 140, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(first, ProjectionRefoldOutcome.Applied, nameof(Apply_the_same_refold_twice_without_changing_the_result));
		AssertRefold(second, ProjectionRefoldOutcome.Applied, nameof(Apply_the_same_refold_twice_without_changing_the_result));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection?.Total == 3 && position.ExpectedPositionOrNull == 140,
			$"a repeated re-fold must leave the row identical; read Total={Describe(projection?.Total)} at "
			+ $"position {Describe(position)}");
	}

	/// <summary>
	/// SAFETY. A re-fold against an ABSENT row reports Vanished and creates nothing.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <b>The highest-value arm in this set.</b> An absent row means the projection was DELETED, deletion
	/// is how erasure removes personal data, and a store that creates the row here reinstates a subject's
	/// data after the erasure removed it — while reporting success. That is a compliance failure, not a
	/// correctness one, and it is invisible from outside: the row is well-formed and every value in it
	/// was written correctly.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Report_a_refold_against_an_absent_row_as_vanished_without_creating_it()
	{
		RecordArmExecuted(nameof(Report_a_refold_against_an_absent_row_as_vanished_without_creating_it));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		var refold = await store
			.RefoldAtPositionAsync(id, Projection(id, 1), atPosition: 150, CancellationToken.None)
			.ConfigureAwait(false);

		AssertRefold(
			refold,
			ProjectionRefoldOutcome.Vanished,
			nameof(Report_a_refold_against_an_absent_row_as_vanished_without_creating_it));

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection is null,
			"a re-fold must NEVER create a row: an absent row was deleted, and recreating it reinstates "
			+ "the personal data the deletion removed");
		Require(position.ExpectedPositionOrNull is null, $"nothing must have been written; the row reports position {Describe(position)}");
	}

	private static void AssertRefold(ProjectionRefoldResult result, ProjectionRefoldOutcome expected, string arm) =>
		Require(
			result.Outcome == expected,
			$"{arm}: expected {expected} but the store reported {result.Outcome} "
			+ $"(CurrentPosition {Describe(result.CurrentPosition)})");

	/// <summary>
	/// SAFETY. A rebuild must not resurrect a row an erasure deleted.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// <b>The one arm covering <see cref="IPositionedProjectionStore{TProjection}.RebuildAtPositionAsync"/>,
	/// and the member is the most dangerous of the family.</b> It is unconditional on POSITION by design —
	/// a caller that folded from an empty seed has no prior prefix to be conditional on — so the only
	/// thing standing between it and a resurrected row is that it must also be conditional on the row
	/// EXISTING. Those are different questions, and giving up the first is exactly what makes forgetting
	/// the second easy.
	/// </para>
	/// <para>
	/// <b>A whole-stream replay is precisely the write that CAN reconstruct erased data.</b> Deletion is
	/// how erasure removes personal data; the events behind an erased subject are tombstones, but a
	/// rebuild that recreated the row would write whatever it folded before the deletion landed. So a
	/// provider whose implementation has any create arm — <c>WHEN NOT MATCHED THEN INSERT</c>,
	/// <c>IsUpsert = true</c>, <c>ON CONFLICT</c>, a plain document <c>put</c> — turns a routine rebuild
	/// into a compliance failure, silently, and reports success.
	/// </para>
	/// <para>
	/// RED when a provider regains a create arm: the outcome comes back <c>Applied</c> instead of
	/// <c>Vanished</c>, and the row is readable again afterwards.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Rebuild_must_not_resurrect_a_deleted_row()
	{
		RecordArmExecuted(nameof(Rebuild_must_not_resurrect_a_deleted_row));

		var store = await CreateStoreAsync().ConfigureAwait(false)
			?? throw new InvalidOperationException($"{nameof(CreateStoreAsync)} returned null.");

		var positioned = store.GetService(typeof(IPositionedProjectionStore<ConformanceProjection>))
			as IPositionedProjectionStore<ConformanceProjection>
			?? throw new InvalidOperationException("the store does not provide the positioned capability");

		var id = NewId();

		_ = await positioned
			.UpsertAtPositionAsync(id, Projection(id, 9), expectedPosition: null, newPosition: 9, CancellationToken.None)
			.ConfigureAwait(false);

		// The erasure. From here the row does not exist, and nothing may put it back.
		await store.DeleteAsync(id, CancellationToken.None).ConfigureAwait(false);

		var rebuilt = await positioned
			.RebuildAtPositionAsync(id, Projection(id, 11), newPosition: 11, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			rebuilt.Outcome == ProjectionRebuildOutcome.Vanished,
			$"{nameof(Rebuild_must_not_resurrect_a_deleted_row)}: expected "
			+ $"{ProjectionRebuildOutcome.Vanished} but the store reported {rebuilt.Outcome}. A rebuild is "
			+ "UPDATE-only: an absent row means the projection was deleted, and a whole-stream replay is "
			+ "exactly the write that could reinstate what the erasure removed");

		var (projection, position) = await positioned.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection is null,
			"an erased projection must stay erased: a rebuild against a deleted row must report Vanished "
			+ "and must not recreate it");
		Require(
			position.ExpectedPositionOrNull is null,
			"nothing must have been written, so no position may be readable back; the row reports "
			+ $"position {Describe(position)}");
	}

	/// <summary>
	/// SAFETY. A clear removes every live row, in every no-number state, and keeps every retirement marker.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// An in-place rebuild clears its destination so every row afterwards is its own work, and a resumed
	/// rebuild relies on that. A row left behind in any state is a row the resumed fold would treat as its
	/// own. A retirement marker removed by the clear lets the rebuild recreate a deleted key.
	/// </para>
	/// <para>
	/// RED when a provider's clear skips a row kind (a positioned, unnumbered or unplaceable row survives),
	/// or removes the retirement marker (the retired key reads back as an ordinary missing row).
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Clear_removes_every_live_row_and_keeps_retirement()
	{
		RecordArmExecuted(nameof(Clear_removes_every_live_row_and_keeps_retirement));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var (positioned, unnumbered, unplaceable, retired) = (NewId(), NewId(), NewId(), NewId());

		_ = await store.UpsertAtPositionAsync(positioned, Projection(positioned, 1), null, 4, CancellationToken.None)
			.ConfigureAwait(false);
		await store.UpsertUnnumberedAsync(unnumbered, Projection(unnumbered, 2), CancellationToken.None).ConfigureAwait(false);
		await store.UpsertAsync(unplaceable, Projection(unplaceable, 3), CancellationToken.None).ConfigureAwait(false);
		_ = await store.UpsertAtPositionAsync(retired, Projection(retired, 4), null, 5, CancellationToken.None)
			.ConfigureAwait(false);
		await store.DeleteAsync(retired, CancellationToken.None).ConfigureAwait(false);

		Require(await store.ClearAsync(null, CancellationToken.None).ConfigureAwait(false), "an unfenced clear must be applied");

		foreach (var id in new[] { positioned, unnumbered, unplaceable })
		{
			var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);
			Require(
				projection is null && position.Kind != ProjectionPositionKind.Retired && position.ExpectedPositionOrNull is null,
				$"a clear must remove every live row; '{id}' still reads {Describe(position)}"
				+ (projection is null ? string.Empty : " with state"));
		}

		var (_, retiredPosition) = await store.GetWithPositionAsync(retired, CancellationToken.None).ConfigureAwait(false);
		Require(
			retiredPosition.Kind == ProjectionPositionKind.Retired,
			$"a clear must keep a retirement marker, or a rebuild recreates a deleted key; it reads {Describe(retiredPosition)}");

		var count = await store.CountAsync(null, CancellationToken.None).ConfigureAwait(false);
		Require(count == 0, $"a cleared destination must count no projections; it counts {count}");
	}

	/// <summary>
	/// LIVENESS. After a clear the destination accepts a fresh insert, and still refuses the retired key.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The partner of the arm above: a clear that left the destination unwritable, or that refused every
	/// later insert, would pass it. RED when the cleared key cannot be created again, or when the retired
	/// key can.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Accept_a_fresh_insert_after_a_clear()
	{
		RecordArmExecuted(nameof(Accept_a_fresh_insert_after_a_clear));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var (live, retired) = (NewId(), NewId());

		_ = await store.UpsertAtPositionAsync(live, Projection(live, 1), null, 7, CancellationToken.None).ConfigureAwait(false);
		await store.DeleteAsync(retired, CancellationToken.None).ConfigureAwait(false);
		Require(await store.ClearAsync(null, CancellationToken.None).ConfigureAwait(false), "an unfenced clear must be applied");

		var recreated = await store.UpsertAtPositionAsync(live, Projection(live, 2), null, 3, CancellationToken.None)
			.ConfigureAwait(false);
		AssertOutcome(recreated, ProjectionAdvanceOutcome.Applied, nameof(Accept_a_fresh_insert_after_a_clear));

		var (projection, position) = await store.GetWithPositionAsync(live, CancellationToken.None).ConfigureAwait(false);
		Require(
			projection?.Total == 2 && position.ExpectedPositionOrNull == 3,
			$"the key cleared must be writable from absence again; it reads total {projection?.Total} at {Describe(position)}");

		var refused = await store.UpsertAtPositionAsync(retired, Projection(retired, 2), null, 3, CancellationToken.None)
			.ConfigureAwait(false);
		Require(
			refused.Outcome != ProjectionAdvanceOutcome.Applied,
			"the retired key must stay unwritable after a clear; an insert into it was Applied");
	}

	/// <summary>
	/// SAFETY. A clear under a fencing token lower than one the destination has recorded is refused, and removes nothing.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A rebuild that lost its tenure can reach its clear after a newer rebuild has cleared the destination and
	/// written rows. Applying the stale clear would remove those rows while the newer rebuild's progress says they
	/// exist; nothing would report it.
	/// </para>
	/// <para>
	/// RED when a provider ignores the token (the stale clear reports success, or the newer row is gone), or
	/// does not record the token it accepted.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_clear_under_a_stale_fencing_token()
	{
		RecordArmExecuted(nameof(Refuse_a_clear_under_a_stale_fencing_token));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var written = NewId();

		Require(await store.ClearAsync(7, CancellationToken.None).ConfigureAwait(false), "the first fenced clear must be applied");
		_ = await store.UpsertAtPositionAsync(written, Projection(written, 1), null, 3, CancellationToken.None).ConfigureAwait(false);

		var stale = await store.ClearAsync(6, CancellationToken.None).ConfigureAwait(false);

		Require(!stale, "a clear under a token lower than the recorded one must be refused");
		var (projection, position) = await store.GetWithPositionAsync(written, CancellationToken.None).ConfigureAwait(false);
		Require(
			projection?.Total == 1 && position.ExpectedPositionOrNull == 3,
			$"a refused clear must remove nothing; the row written after the newer clear reads {Describe(position)}");
		var count = await store.CountAsync(null, CancellationToken.None).ConfigureAwait(false);
		Require(count == 1, $"the destination must still count the one row, and never the fence; it counts {count}");
		var fence = await store.GetRebuildFenceAsync(CancellationToken.None).ConfigureAwait(false);
		Require(fence == 7, $"a refused clear must leave the recorded token at 7; the fence reads {fence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}");
	}

	/// <summary>
	/// LIVENESS. A clear under the recorded token, a newer token, or no token at all is applied.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The partner of the arm above: a store that refused every fenced clear would pass it. RED when an equal or
	/// newer token is refused, when an unfenced clear is refused, or when the fence shows up as a row.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Admit_a_clear_under_the_current_or_a_newer_fencing_token()
	{
		RecordArmExecuted(nameof(Admit_a_clear_under_the_current_or_a_newer_fencing_token));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var before = await store.GetRebuildFenceAsync(CancellationToken.None).ConfigureAwait(false);
		Require(before is null, $"a destination no fenced clear has touched records no token; it reads {before}");
		Require(await store.ClearAsync(7, CancellationToken.None).ConfigureAwait(false), "the first fenced clear must be applied");

		foreach (var token in new long?[] { 7, 8, null })
		{
			var id = NewId();
			_ = await store.UpsertAtPositionAsync(id, Projection(id, 1), null, 3, CancellationToken.None).ConfigureAwait(false);

			Require(
				await store.ClearAsync(token, CancellationToken.None).ConfigureAwait(false),
				$"a clear under token {token?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} must be applied after one under 7");
			var (projection, _) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);
			Require(projection is null, "an applied clear must remove the row written before it");
		}

		var count = await store.CountAsync(null, CancellationToken.None).ConfigureAwait(false);
		Require(count == 0, $"the fence must never be counted as a projection; the cleared destination counts {count}");
		var recorded = await store.GetRebuildFenceAsync(CancellationToken.None).ConfigureAwait(false);
		Require(recorded == 8, $"the fence must record the highest accepted token, 8, and an unfenced clear records none; it reads {recorded}");
	}

	/// <summary>
	/// SAFETY. A rebuild write under a fencing token lower than the one the destination recorded is refused, and
	/// writes nothing.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// This is the write of a rebuild that stalled past its lease and woke after a newer rebuild cleared the
	/// destination. Both shapes are exercised: the insert of an absent row, which is what such a writer does on a
	/// cleared destination, and the advance of an existing one. RED when the fenced overload ignores the fence, or
	/// when it writes and then reports the refusal.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_rebuild_write_under_a_stale_fencing_token()
	{
		RecordArmExecuted(nameof(Refuse_a_rebuild_write_under_a_stale_fencing_token));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var absent = NewId();
		var existing = NewId();
		Require(await store.ClearAsync(7, CancellationToken.None).ConfigureAwait(false), "the fenced clear must be applied");
		_ = await store.UpsertAtPositionAsync(existing, Projection(existing, 1), null, 3, 7, CancellationToken.None)
			.ConfigureAwait(false);

		var inserted = await store.UpsertAtPositionAsync(absent, Projection(absent, 9), null, 4, 6, CancellationToken.None)
			.ConfigureAwait(false);
		var advanced = await store.UpsertAtPositionAsync(existing, Projection(existing, 9), 3, 5, 6, CancellationToken.None)
			.ConfigureAwait(false);

		Require(inserted.Outcome == ProjectionAdvanceOutcome.Fenced, $"a stale insert must be refused as Fenced; it was {inserted.Outcome}");
		Require(advanced.Outcome == ProjectionAdvanceOutcome.Fenced, $"a stale advance must be refused as Fenced; it was {advanced.Outcome}");
		var (absentRow, absentAt) = await store.GetWithPositionAsync(absent, CancellationToken.None).ConfigureAwait(false);
		Require(absentRow is null, $"a refused insert must create nothing; the row reads {Describe(absentAt)}");
		var (existingRow, existingAt) = await store.GetWithPositionAsync(existing, CancellationToken.None).ConfigureAwait(false);
		Require(
			existingRow?.Total == 1 && existingAt.ExpectedPositionOrNull == 3,
			$"a refused advance must change nothing; the row reads {Describe(existingAt)}");
	}

	/// <summary>
	/// LIVENESS. A rebuild write under the recorded token or a newer one is applied exactly as the unfenced write would be.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The partner of the arm above: a store that refused every fenced write would pass it. RED when an equal or
	/// newer token is refused, or when the fenced overload loses the ordinary compare-and-set refusals.
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Admit_a_rebuild_write_under_the_current_or_a_newer_fencing_token()
	{
		RecordArmExecuted(nameof(Admit_a_rebuild_write_under_the_current_or_a_newer_fencing_token));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		Require(await store.ClearAsync(7, CancellationToken.None).ConfigureAwait(false), "the fenced clear must be applied");
		var current = await store.UpsertAtPositionAsync(id, Projection(id, 2), null, 3, 7, CancellationToken.None)
			.ConfigureAwait(false);
		var newer = await store.UpsertAtPositionAsync(id, Projection(id, 3), 3, 4, 8, CancellationToken.None)
			.ConfigureAwait(false);
		var redelivered = await store.UpsertAtPositionAsync(id, Projection(id, 4), 3, 4, 8, CancellationToken.None)
			.ConfigureAwait(false);

		Require(current.Outcome == ProjectionAdvanceOutcome.Applied, $"a write under the recorded token must be applied; it was {current.Outcome}");
		Require(newer.Outcome == ProjectionAdvanceOutcome.Applied, $"a write under a newer token must be applied; it was {newer.Outcome}");
		Require(
			redelivered.Outcome == ProjectionAdvanceOutcome.Superseded && redelivered.CurrentPosition == 4,
			$"a fenced write keeps the compare-and-set refusal; a redelivery returned {redelivered.Outcome} at {redelivered.CurrentPosition}");
		var (row, at) = await store.GetWithPositionAsync(id, CancellationToken.None).ConfigureAwait(false);
		Require(row?.Total == 3 && at.ExpectedPositionOrNull == 4, $"the admitted writes must be the stored state; the row reads {Describe(at)}");
	}

	/// <summary>
	/// SAFETY. A rebuild write into a destination whose fence record is absent is refused as <c>Fenced</c>, and the
	/// live unfenced write into the same destination is still applied.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// An absent fence record is the epoch-0 fence. A rebuild write presents the epoch of a clear that recorded a
	/// token, so a destination holding no record has lost the record that clear wrote, and its rows cannot be assumed
	/// to be that rebuild's work. Admitting the write would let a resumed rebuild fold onto a destination it never
	/// cleared.
	/// </para>
	/// <para>
	/// RED when a provider treats an absent record as no fence and admits the write. The liveness half is RED when the
	/// unfenced write, which the live apply path makes, is refused too.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_rebuild_write_into_a_destination_with_no_fence_record()
	{
		RecordArmExecuted(nameof(Refuse_a_rebuild_write_into_a_destination_with_no_fence_record));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var (fenced, live) = (NewId(), NewId());
		var before = await store.GetRebuildFenceAsync(CancellationToken.None).ConfigureAwait(false);
		Require(before is null, $"a destination no fenced clear has touched records no token; it reads {before}");

		var refused = await store.UpsertAtPositionAsync(fenced, Projection(fenced, 1), null, 2, 5, CancellationToken.None)
			.ConfigureAwait(false);
		Require(
			refused.Outcome == ProjectionAdvanceOutcome.Fenced,
			$"a rebuild write into a destination with no fence record must be refused as Fenced; it was {refused.Outcome}");
		var (row, at) = await store.GetWithPositionAsync(fenced, CancellationToken.None).ConfigureAwait(false);
		Require(row is null, $"a refused rebuild write must create nothing; the row reads {Describe(at)}");

		var admitted = await store.UpsertAtPositionAsync(live, Projection(live, 1), null, 2, CancellationToken.None)
			.ConfigureAwait(false);
		AssertOutcome(admitted, ProjectionAdvanceOutcome.Applied, nameof(Refuse_a_rebuild_write_into_a_destination_with_no_fence_record));
	}

	/// <summary>
	/// SAFETY. A negative position is REFUSED at the entry point, not stored.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A negative in the position field is not merely meaningless — it is unreadable back. Only two of
	/// the eight providers fold a negative to "no position" on read; the other six return the stored
	/// number verbatim, so a planted negative comes back as an ORDINARY POSITION and the advancing
	/// write's own filter matches it. Four of the eight then classify a negative as superseded rather
	/// than requiring a rebuild, which makes recovery retry until it exhausts its attempts and throw a
	/// message that is false — it reports another writer as having advanced the row when none did.
	/// </para>
	/// <para>
	/// Guarding the input is what makes that state inexpressible. Defending the output would leave it
	/// expressible and handled correctly in four places out of eight.
	/// </para>
	/// <para>
	/// <b>The expected position is guarded for a second reason, and it is the sharper one.</b> A positioned
	/// write refuses every row carrying no number, and the sentinels for those states ARE negatives -- so a
	/// caller naming one as "the position I read" would match exactly the row the refusal exists to
	/// protect. That is the adopt licence through a different door, and only the entry guard closes it.
	/// <see cref="ProjectionPosition.ExpectedPositionOrNull"/> is the one legal source for the argument and
	/// never yields a negative.
	/// </para>
	/// </remarks>
	[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	[System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Projection serialization is reflective; a conformance kit exercises the store the consumer configured, whose serializer the kit does not choose.")]
	public virtual async Task Refuse_a_negative_position_argument()
	{
		RecordArmExecuted(nameof(Refuse_a_negative_position_argument));

		var store = await CreatePositionedStoreAsync().ConfigureAwait(false);
		var id = NewId();

		var advanceRefused = false;
		try
		{
			_ = await store
				.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: null, newPosition: -2, CancellationToken.None)
				.ConfigureAwait(false);
		}
		catch (ArgumentOutOfRangeException)
		{
			advanceRefused = true;
		}

		Require(advanceRefused, "an advancing write must refuse a negative newPosition rather than store it");

		var expectationRefused = false;
		try
		{
			_ = await store
				.UpsertAtPositionAsync(id, Projection(id, 1), expectedPosition: -1, newPosition: 1, CancellationToken.None)
				.ConfigureAwait(false);
		}
		catch (ArgumentOutOfRangeException)
		{
			expectationRefused = true;
		}

		Require(
			expectationRefused,
			"an advancing write must refuse a negative expectedPosition rather than compare against it. The "
			+ "negatives are the sentinel space for the two states that carry no number, so a caller naming one "
			+ "as the position it read would match precisely the row a positioned write refuses by design");

		var refoldRefused = false;
		try
		{
			_ = await store
				.RefoldAtPositionAsync(id, Projection(id, 1), atPosition: -2, CancellationToken.None)
				.ConfigureAwait(false);
		}
		catch (ArgumentOutOfRangeException)
		{
			refoldRefused = true;
		}

		Require(refoldRefused, "a re-fold must refuse a negative atPosition rather than match against it");

		var (projection, position) = await store.GetWithPositionAsync(id, CancellationToken.None)
			.ConfigureAwait(false);

		Require(
			projection is null,
			"a refused call must not have created the row; a negative planted on a create is the shape "
			+ "that comes back as an ordinary position on six of the eight providers");
		Require(position.ExpectedPositionOrNull is null, $"nothing must have been stored; the row reports position {Describe(position)}");
	}

	private static ConformanceProjection Projection(string id, int total) => new() { Id = id, Total = total };

	private static string Describe(long? value) =>
		value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";

	/// <summary>
	/// Renders a position for a failure message, naming the KIND when there is no number.
	/// </summary>
	/// <remarks>
	/// A bare "null" cannot distinguish the two no-number states, and those are exactly the states these
	/// arms exist to keep apart -- a failure message that collapses them sends the reader looking in the
	/// wrong place.
	/// </remarks>
	private static string Describe(ProjectionPosition value) => value.ToString();

	private static string Describe(int? value) =>
		value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";

	private static void AssertOutcome(ProjectionAdvanceResult result, ProjectionAdvanceOutcome expected, string arm) =>
		Require(
			result.Outcome == expected,
			$"{arm}: expected {expected} but the store reported {result.Outcome} "
			+ $"(CurrentPosition {Describe(result.CurrentPosition)})");

	private static void Require(bool condition, string because)
	{
		if (!condition)
		{
			throw new ConformanceAssertionException(because);
		}
	}
}

/// <summary>
/// The projection type <see cref="PositionedProjectionStoreConformanceTestKit"/> stores.
/// </summary>
/// <remarks>
/// <b>It ACCUMULATES on purpose.</b> An assigning projection reaches the same final state whether or not a
/// batch was folded twice, so it passes every arm of this kit against a store with no conditional write at
/// all. The double-count has to be observable for the kit to be measuring anything.
/// </remarks>
public sealed class ConformanceProjection
{
	/// <summary>Gets or sets the projection identifier.</summary>
	/// <value>The identifier the store keys this projection by.</value>
	public string Id { get; set; } = string.Empty;

	/// <summary>Gets or sets the accumulated total.</summary>
	/// <value>A running total, so a second fold of the same events is visible in the value.</value>
	public int Total { get; set; }
}

/// <summary>
/// Thrown when a conformance arm's expectation does not hold.
/// </summary>
/// <remarks>
/// The kit carries its own failure type rather than depending on an assertion library, so it can be
/// consumed from xUnit, NUnit or MSTest without dragging one of them into a shipped package.
/// </remarks>
public sealed class ConformanceAssertionException : Exception
{
	/// <summary>Initializes a new instance of the <see cref="ConformanceAssertionException"/> class.</summary>
	public ConformanceAssertionException()
	{
	}

	/// <summary>Initializes a new instance of the <see cref="ConformanceAssertionException"/> class.</summary>
	/// <param name="message">What was expected, and what the store did instead.</param>
	public ConformanceAssertionException(string message)
		: base(message)
	{
	}

	/// <summary>Initializes a new instance of the <see cref="ConformanceAssertionException"/> class.</summary>
	/// <param name="message">What was expected, and what the store did instead.</param>
	/// <param name="innerException">The underlying failure.</param>
	public ConformanceAssertionException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}
