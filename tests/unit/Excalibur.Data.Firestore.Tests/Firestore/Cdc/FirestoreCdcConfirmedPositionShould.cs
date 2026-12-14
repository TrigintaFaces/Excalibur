// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.Firestore;

using Google.Cloud.Firestore;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Firestore.Tests.Firestore.Cdc;

/// <summary>
/// Locks that the processor publishes the CONFIRMED position to a caller, never the one it advanced while
/// traversing documents.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this detects needed no concurrency and no exception.</b> Documents are traversed in
/// DOCUMENT-ID order while a position orders by update time first, so the last document handed to a handler
/// does not dominate the documents the batch skipped. Handle a document updated at t5 whose id sorts first;
/// a document updated at t1 whose id sorts later is then skipped as already-processed. Publishing the
/// internal position let the caller confirm (t5, firstId), after which the skipped document is unreachable
/// against every future stored position, in every future process.
/// </para>
/// <para>
/// <b>What these arms do NOT establish, stated because the heading invites the wider reading.</b> They bind
/// which field the accessor publishes. They do not show that the batch path is a complete change feed: the
/// skip still happens, and polling current documents observes neither deletions nor intermediate versions.
/// That is a separate, tracked defect in the query's ordering. What is fixed here is that the skip is no
/// longer compounded by a durable confirmation that hides it.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class FirestoreCdcConfirmedPositionShould
{
	/// <summary>
	/// SAFETY: the accessor reports what was confirmed, so a caller cannot confirm past skipped documents.
	/// </summary>
	/// <remarks>
	/// The arm the mutation reddens: publish the internally-advanced field instead and this reports the
	/// resume point rather than the confirmed position.
	/// </remarks>
	[Fact]
	public async Task Report_a_confirmed_position_back_to_the_caller()
	{
		var processor = CreateProcessor();
		var confirmed = FirestoreCdcPosition.FromUpdateTime("orders", DateTimeOffset.UnixEpoch.AddSeconds(500), "doc-a");

		await processor.ConfirmPositionAsync(confirmed, CancellationToken.None);
		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			confirmed,
			"the accessor must publish the CONFIRMED position. Publishing the internally-advanced one -- which "
			+ "tracks the last document handled in DOCUMENT-ID order, not in the position's own update-time "
			+ "order -- lets a caller durably confirm a watermark covering documents that were skipped and "
			+ "never handled, which makes them permanently unreachable.");
	}

	/// <summary>
	/// SAFETY: a failed durable save must not advance what the accessor publishes.
	/// </summary>
	/// <remarks>
	/// Without this, the field could be advanced before the store write, so a caller would read back a
	/// confirmation that does not exist in the store -- and on the next process start the resume point would
	/// be older than the position the previous process reported as confirmed.
	/// </remarks>
	[Fact]
	public async Task Not_advance_the_published_position_when_the_durable_save_fails()
	{
		var store = new RecordingStateStore { ThrowOnSave = true };
		var processor = CreateProcessor(store);
		var attempted = FirestoreCdcPosition.FromUpdateTime("orders", DateTimeOffset.UnixEpoch.AddSeconds(900), "doc-z");

		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => processor.ConfirmPositionAsync(attempted, CancellationToken.None));
		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldNotBe(
			attempted,
			"a save that threw did not confirm anything, so the published position must not move. Advancing "
			+ "it first would report a confirmation the store does not hold, and the next process would "
			+ "resume from an older point than the previous one claimed.");
	}

	/// <summary>
	/// SAFETY: a save that RETURNED without writing must not advance what the accessor publishes.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The sibling arm above covers the save that THREW. This one covers the save that returned normally and
	/// did not write, which is the case the typed overload could not express at all while it returned plain
	/// <see cref="Task"/>: a store that declined and a store that wrote were the same observation, so the
	/// processor published a checkpoint the store does not hold. On the next process start the resume point is
	/// older than the position the previous process reported as confirmed, and nothing downstream ever learns.
	/// </para>
	/// <para>
	/// <b>The first confirmation is load-bearing, not setup.</b> Against a processor that has confirmed nothing,
	/// "refused to advance" and "advanced to the start position" are indistinguishable, so the assertion would
	/// pass with no gate in the code. Confirming <c>earlier</c> first makes the published value a position that
	/// only the gate can keep.
	/// </para>
	/// <para>
	/// The mutation that reddens it: gate on anything other than
	/// <see cref="CdcPositionSaveOutcome.Advanced"/> by name -- drop the condition, or invert it to exclude the
	/// refusals (<c>is not Contended</c>), which lets <see cref="CdcPositionSaveOutcome.Unknown"/> through.
	/// </para>
	/// </remarks>
	[Theory]
	[InlineData(CdcPositionSaveOutcome.Unknown)]
	[InlineData(CdcPositionSaveOutcome.Contended)]
	[InlineData(CdcPositionSaveOutcome.RefusedAsStale)]
	public async Task Not_advance_the_published_position_when_the_store_declines_without_throwing(
		CdcPositionSaveOutcome declined)
	{
		var store = new RecordingStateStore();
		var processor = CreateProcessor(store);
		var earlier = FirestoreCdcPosition.FromUpdateTime("orders", DateTimeOffset.UnixEpoch.AddSeconds(100), "doc-a");
		var attempted = FirestoreCdcPosition.FromUpdateTime("orders", DateTimeOffset.UnixEpoch.AddSeconds(900), "doc-z");

		await processor.ConfirmPositionAsync(earlier, CancellationToken.None);
		store.Outcome = declined;
		await processor.ConfirmPositionAsync(attempted, CancellationToken.None);
		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			earlier,
			$"the store answered {declined}, so it does not hold {nameof(attempted)} and the published position "
			+ "must still be the one it does hold. Publishing the attempted position asserts a durable "
			+ "checkpoint that was never written, and the changes it covers are then skipped forever.");
	}

	/// <summary>
	/// LIVENESS: a later confirmation is reported, so the published value is not latched to the first.
	/// </summary>
	/// <remarks>
	/// The safety arms above are both satisfied by an accessor returning a constant. This one is not.
	/// </remarks>
	[Fact]
	public async Task Report_the_latest_confirmation_rather_than_the_first()
	{
		var processor = CreateProcessor();
		var first = FirestoreCdcPosition.FromUpdateTime("orders", DateTimeOffset.UnixEpoch.AddSeconds(100), "doc-a");
		var later = FirestoreCdcPosition.FromUpdateTime("orders", DateTimeOffset.UnixEpoch.AddSeconds(200), "doc-b");

		await processor.ConfirmPositionAsync(first, CancellationToken.None);
		await processor.ConfirmPositionAsync(later, CancellationToken.None);
		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			later,
			"the accessor must track the latest confirmation. One latched to the first value would pass both "
			+ "safety arms while reporting a stale position forever, which redelivers without bound.");
	}

	private static FirestoreCdcProcessor CreateProcessor(RecordingStateStore? store = null) =>
		new(
			LazyDb(),
			Options.Create(new FirestoreCdcOptions
			{
				CollectionPath = "orders",
				ProcessorName = "confirmed-position-arm",
			}),
			store ?? new RecordingStateStore(),
			NullLogger<FirestoreCdcProcessor>.Instance);

	/// <summary>
	/// A client that is never contacted. gRPC channels connect lazily, and every arm here exercises only
	/// the confirm path (which reaches the injected state store) and the accessor (which reads a field), so
	/// no call ever leaves the process. An insecure loopback endpoint is used rather than an environment
	/// variable so the arms carry no global state and stay safe to run in parallel.
	/// </summary>
	private static FirestoreDb LazyDb() =>
		new FirestoreDbBuilder
		{
			ProjectId = "confirmed-position-arm",
			Endpoint = "localhost:1",
			ChannelCredentials = Grpc.Core.ChannelCredentials.Insecure,
		}.Build();

	/// <summary>
	/// Accepts every save unless told to throw or to answer with a non-advancing outcome. These arms are about
	/// which FIELD the accessor publishes, so the store only has to let the confirm path reach its decision
	/// without touching Firestore.
	/// </summary>
	private sealed class RecordingStateStore : IFirestoreCdcStateStore
	{
		public bool ThrowOnSave { get; init; }

		/// <summary>
		/// The outcome the typed save answers with. Defaults to the one that advances, and is settable so an
		/// arm can confirm a REAL position first and only then start declining -- against a store that has
		/// confirmed nothing, "declined to advance" and "advanced to the start position" are the same
		/// observation and the assertion passes without the gate existing at all.
		/// </summary>
		public CdcPositionSaveOutcome Outcome { get; set; } = CdcPositionSaveOutcome.Advanced;

		public Task<FirestoreCdcPosition?> GetPositionAsync(
			string processorName, CancellationToken cancellationToken) =>
			Task.FromResult<FirestoreCdcPosition?>(null);

		public Task<CdcPositionSaveOutcome> SavePositionAsync(
			string processorName, FirestoreCdcPosition position, CancellationToken cancellationToken) =>
			ThrowOnSave
				? throw new InvalidOperationException("durable save refused")
				: Task.FromResult(Outcome);

		// IFirestoreCdcStateStore SHADOWS the base GetPositionAsync with `new` and an incompatible return
		// type, so the base member needs an explicit implementation. Noted rather than worked around:
		// a derived interface hiding a base member this way is awkward for any implementor.
		Task<ChangePosition?> ICdcStateStore.GetPositionAsync(
			string consumerId, CancellationToken cancellationToken) =>
			Task.FromResult<ChangePosition?>(null);

		public Task<CdcPositionSaveOutcome> SavePositionAsync(
			string consumerId, ChangePosition position, CancellationToken cancellationToken) =>
			Task.FromResult(CdcPositionSaveOutcome.Advanced);

		public Task<bool> DeletePositionAsync(string consumerId, CancellationToken cancellationToken) =>
			Task.FromResult(true);

		public async IAsyncEnumerable<(string ConsumerId, ChangePosition Position)> GetAllPositionsAsync(
			[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
		{
			await Task.CompletedTask.ConfigureAwait(false);
			yield break;
		}

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}

