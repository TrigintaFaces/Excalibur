// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.Postgres;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.Postgres.Cdc;

/// <summary>
/// Locks that the processor releases write-ahead-log retention only on a checkpoint-store answer that
/// establishes the durable checkpoint COVERS the position being released.
/// </summary>
/// <remarks>
/// <para>
/// <b>The durable checkpoint and the server's WAL retention are two independent durable facts, and only
/// one of them destroys data.</b> Acknowledging the replication slot lets the server discard WAL below
/// the acknowledged position, and that WAL is the only remaining copy of every change the stored
/// checkpoint does not already cover. The processor previously acknowledged on an answer it never read:
/// it awaited a <see cref="CdcPositionSaveOutcome" />-returning save, discarded the result, advanced its
/// published position and acknowledged the slot unconditionally.
/// </para>
/// <para>
/// <b>What that lost, and why nothing reported it.</b> A <see cref="CdcPositionSaveOutcome.Contended" />
/// or <see cref="CdcPositionSaveOutcome.Unknown" /> save writes nothing, so the stored position stays
/// behind while the server is told it may discard the WAL in front of it. The next restart resumes from
/// the stored position, finds it unservable, and falls into stale-position recovery — which skips forward.
/// The changes in the gap are gone, no exception was raised, and the stored checkpoint looks healthy
/// afterwards. That silence is what makes it the catastrophic class rather than merely a bug.
/// </para>
/// <para>
/// <b>Why the refusal arms confirm a real position first.</b> A fixture whose processor has confirmed
/// nothing publishes <see cref="PostgresCdcPosition.Start" />, and "refused to advance" is then
/// indistinguishable from "advanced to the start position" — an implementation that always reported
/// Start would pass. Each refusal arm therefore first confirms a non-start position with an accepting
/// answer, so the state under test is a checkpoint that EXISTS and must not move, which is the only state
/// that separates the fixed code from the broken code.
/// </para>
/// <para>
/// <b>Both sides of the guard are armed.</b> Two arms for the answers it must refuse
/// (<see cref="CdcPositionSaveOutcome.Contended" />, <see cref="CdcPositionSaveOutcome.Unknown" />) and
/// two for the answers it must admit (<see cref="CdcPositionSaveOutcome.Advanced" />,
/// <see cref="CdcPositionSaveOutcome.RefusedAsStale" />). The admit side is not decoration: a guard
/// testing only for <c>Advanced</c> would hold WAL indefinitely whenever a second writer is ahead on the
/// same consumer id, because every save is then a stale refusal — a disk-space failure traded for a
/// data-loss one. A stale refusal means the stored position is already at or beyond the one offered, so
/// coverage is established and releasing retention is safe.
/// </para>
/// <para>
/// <b>Mutant → RED.</b> Widening the predicate in <c>PostgresCdcProcessor.CheckpointCovers</c> to admit
/// every outcome (the shipped behaviour before this lock) turns both refusal arms RED. Narrowing it to
/// <c>Advanced</c> alone turns the <c>RefusedAsStale</c> arm RED. Both were run.
/// </para>
/// <para>
/// <b>Why these arms reach the property without a replication connection.</b> The published position and
/// the slot acknowledgement are advanced by the same guarded branch, and the acknowledgement is skipped
/// when no replication connection exists. The published position is therefore the observable proxy for
/// the acknowledgement, and it is the value a caller checkpoints from.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Core")]
public sealed class PostgresCdcRetentionCoverageShould
{
	private static readonly PostgresCdcPosition Covered =
		new(new NpgsqlTypes.NpgsqlLogSequenceNumber(0x1000UL));

	private static readonly PostgresCdcPosition Offered =
		new(new NpgsqlTypes.NpgsqlLogSequenceNumber(0x2000UL));

	/// <summary>
	/// SAFETY: a contended save establishes no coverage, so retention must not be released past it.
	/// </summary>
	[Fact]
	public async Task Refuse_to_release_retention_when_the_save_was_contended() =>
		await AssertRefusedAsync(CdcPositionSaveOutcome.Contended);

	/// <summary>
	/// SAFETY: an undecided save establishes no coverage, so retention must not be released past it.
	/// </summary>
	[Fact]
	public async Task Refuse_to_release_retention_when_the_save_outcome_is_unknown() =>
		await AssertRefusedAsync(CdcPositionSaveOutcome.Unknown);

	/// <summary>
	/// LIVENESS: a written save establishes coverage, so retention must be released.
	/// </summary>
	[Fact]
	public async Task Release_retention_when_the_save_advanced() =>
		await AssertAdmittedAsync(CdcPositionSaveOutcome.Advanced);

	/// <summary>
	/// LIVENESS: a stale refusal means something at or beyond the offered position is already stored, so
	/// coverage is established and retention must be released. Refusing here would hold WAL forever
	/// whenever a second writer is ahead.
	/// </summary>
	[Fact]
	public async Task Release_retention_when_the_save_was_refused_as_stale() =>
		await AssertAdmittedAsync(CdcPositionSaveOutcome.RefusedAsStale);

	private static async Task AssertRefusedAsync(CdcPositionSaveOutcome outcome)
	{
		var store = new OutcomeStateStore();
		var processor = CreateProcessor(store);

		// Establish a checkpoint that EXISTS. Without this the refusal below is indistinguishable from
		// an implementation that always publishes the start position.
		await processor.ConfirmPositionAsync(Covered, CancellationToken.None);
		(await processor.GetCurrentPositionAsync(CancellationToken.None)).ShouldBe(
			Covered,
			"fixture precondition: the accepting save must have advanced the published position, otherwise "
			+ "the refusal arm below cannot tell a refusal from a processor that never advances at all.");

		store.Outcome = outcome;
		await processor.ConfirmPositionAsync(Offered, CancellationToken.None);

		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			Covered,
			$"a '{outcome}' save wrote nothing and reported no position at or beyond the one offered, so the "
			+ "write-ahead log in front of the stored checkpoint is still the only copy of those changes. "
			+ "Advancing here acknowledges the slot, lets the server discard that log, and leaves the next "
			+ "restart resuming from a position the server can no longer serve — which skips the gap "
			+ "silently while the stored checkpoint looks healthy.");
	}

	private static async Task AssertAdmittedAsync(CdcPositionSaveOutcome outcome)
	{
		var store = new OutcomeStateStore();
		var processor = CreateProcessor(store);

		await processor.ConfirmPositionAsync(Covered, CancellationToken.None);

		store.Outcome = outcome;
		await processor.ConfirmPositionAsync(Offered, CancellationToken.None);

		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			Offered,
			$"a '{outcome}' save establishes that the durable checkpoint covers the offered position, so "
			+ "retention may be released. Refusing to advance on this answer makes the processor hold "
			+ "write-ahead log indefinitely, which on PostgreSQL fills the server's disk.");
	}

	private static PostgresCdcProcessor CreateProcessor(IPostgresCdcStateStore store) =>
		new(
			Options.Create(new PostgresCdcOptions
			{
				ConnectionString = "Host=localhost;Database=test;Username=test;Password=test",
				ProcessorId = "retention-coverage-arm",
				ReplicationSlotName = "retention_coverage_arm",
				PublicationName = "retention_coverage_arm_pub",
			}),
			store,
			NullLogger<PostgresCdcProcessor>.Instance);

	/// <summary>
	/// Answers every typed save with <see cref="Outcome" />, so an arm can place the store in the one
	/// state that separates the fixed code from the broken code.
	/// </summary>
	private sealed class OutcomeStateStore : IPostgresCdcStateStore
	{
		public CdcPositionSaveOutcome Outcome { get; set; } = CdcPositionSaveOutcome.Advanced;

		public Task<PostgresCdcPosition> GetLastPositionAsync(
			string processorId, string slotName, CancellationToken cancellationToken) =>
			Task.FromResult(PostgresCdcPosition.Start);

		public Task<CdcPositionSaveOutcome> SavePositionAsync(
			string processorId, string slotName, PostgresCdcPosition position, CancellationToken cancellationToken) =>
			Task.FromResult(Outcome);

		public Task<ChangePosition?> GetPositionAsync(string consumerId, CancellationToken cancellationToken) =>
			Task.FromResult<ChangePosition?>(null);

		public Task<CdcPositionSaveOutcome> SavePositionAsync(
			string consumerId, ChangePosition position, CancellationToken cancellationToken) =>
			Task.FromResult(Outcome);

		public Task<bool> DeletePositionAsync(string consumerId, CancellationToken cancellationToken) =>
			Task.FromResult(true);

		public async IAsyncEnumerable<(string ConsumerId, ChangePosition Position)> GetAllPositionsAsync(
			[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
		{
			await Task.CompletedTask.ConfigureAwait(false);
			yield break;
		}

		public Task<IReadOnlyList<PostgresCdcStateEntry>> GetAllStatesAsync(
			string processorId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<PostgresCdcStateEntry>>([]);

		public Task SaveStateAsync(PostgresCdcStateEntry entry, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task ClearStateAsync(string processorId, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
