// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.MongoDB;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Driver;

using Shouldly;

using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Binds the commit-certainty outcome of a MongoDB append whose acknowledgement is lost.
/// </summary>
/// <remarks>
/// <para>
/// The third store onto the shared commit boundary, after Postgres and SQL Server. What it asserts is
/// that the store does not claim <see cref="AppendOutcome.Failed"/> — which states that nothing was
/// written — for an append it cannot prove did not commit.
/// </para>
/// <para>
/// This store lands on the boundary's FLOOR rather than on a measurement, and the difference from SQL
/// Server is worth stating because it is the next improvement rather than a defect. Mongo does carry an
/// identity probe, but it runs on the duplicate-key and version-mismatch paths — the shapes a losing
/// racer arrives in. A generic fault after a successful write reaches neither, so there is nothing to
/// measure with and <see cref="AppendOutcome.Unknown"/> is the honest answer on both sides. SQL Server
/// can do better because its probe also sits in the after-failure position. Moving Mongo's there would
/// turn the committed case below into <see cref="AppendOutcome.AlreadyCommitted"/>.
/// </para>
/// </remarks>
[Collection(MongoDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "FaultInjection")]
public sealed class MongoDbEventStoreCommitOutcomeShould(MongoDbEventStoreContainerFixture fixture)
{
	/// <summary>
	/// Verifies this store reports NO global position, on both the committed and the already-committed
	/// path, because an allocate-then-write counter cannot promise a gapless committed prefix.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	[Fact]
	public async Task ReportNoGlobalPositionBecauseItsCounterCannotPromiseAGaplessPrefix()
	{
		// WHY NULL IS THE CORRECT ANSWER HERE, and why reporting the number would be the defect:
		// this store reserves a contiguous block of sequence numbers with a single atomic Inc BEFORE it
		// writes the events, so two concurrent writers can reserve [1..3] and [4..6] and commit in the
		// opposite order. A reader at head 6 is then missing 1..3 -- a GAP. IGlobalStreamQuery's contract
		// is a dense, gapless prefix that stops at the first gap, and the relational stores satisfy it by
		// holding their counter row's lock until COMMIT. An allocate-then-write counter cannot.
		//
		// This store previously reported those numbers on append while never assigning
		// StoredEvent.GlobalPosition on read-back, so the same event answered 42 on write and 0 on read.
		// A consumer computing lag from the two -- which AppendResult's own documentation tells them to do
		// -- read a head of zero forever, silently. One store, one story: no global order, said plainly.
		fixture.DockerAvailable.ShouldBeTrue("Global-position evidence requires real MongoDB; never skip.");

		var store = new MongoDbEventStore(
			Options.Create(new MongoDbEventStoreOptions
			{
				ConnectionString = fixture.ConnectionString,
				DatabaseName = fixture.DatabaseName,
			}),
			NullLogger<MongoDbEventStore>.Instance,
			SingleTenantTestContext.Instance);

		var aggregateId = $"agg-{Guid.NewGuid():N}";
		TestDomainEvent[] events = [new() { AggregateId = aggregateId, Data = "global-position-probe" }];

		var first = await store.AppendAsync(aggregateId, "Order", events, -1, CancellationToken.None)
			.ConfigureAwait(false);

		first.Outcome.ShouldBe(AppendOutcome.Committed);
		first.FirstEventPosition.ShouldBeNull(
			"this store has no global order to report; a number here is one no reader of ours can honour");
		first.LastEventPosition.ShouldBeNull(
			"AppendResult documents LastEventPosition as the value a reader must wait for, and this "
			+ "package implements no IGlobalStreamQuery for them to wait on");

		// The retry path must tell the SAME story. A store that reports null on first append and a number
		// on the idempotent retry is the two-stories defect wearing the other face.
		var retry = await store.AppendAsync(aggregateId, "Order", events, -1, CancellationToken.None)
			.ConfigureAwait(false);

		retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
		retry.FirstEventPosition.ShouldBeNull("the retry path must report no position, exactly as the first append did");
		retry.LastEventPosition.ShouldBeNull("the retry path must report no position, exactly as the first append did");
	}

	/// <summary>
	/// Verifies a lost write acknowledgement is reported as Unknown, never as Failed.
	/// </summary>
	/// <param name="committed">Whether the injected fault is raised after the write really landed.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReportUnknownWhenTheWriteAcknowledgementIsLost(bool committed)
	{
		// No explicit schema step: the store creates its own collections on first append. The Docker
		// assertion is a hard requirement rather than a skip -- an arm that passes by not running is the
		// gap this whole line of work exists to close.
		fixture.DockerAvailable.ShouldBeTrue("Commit-outcome evidence requires real MongoDB; never skip.");

		var id = Guid.NewGuid().ToString("N");
		var store = new MongoDbEventStore(
			Options.Create(new MongoDbEventStoreOptions
			{
				ConnectionString = fixture.ConnectionString,
				DatabaseName = fixture.DatabaseName,
			}),
			NullLogger<MongoDbEventStore>.Instance,
			SingleTenantTestContext.Instance)
		{
			WriteEventDocumentsInterceptor = async (write, token) =>
			{
				if (committed)
				{
					// The REAL write, so the committed case is genuinely durable and a Failed report
					// would be a falsehood about state the caller can go and read.
					await write(token).ConfigureAwait(false);
				}

				// A MongoException specifically: the store's terminal handler is an allow-list on that type,
				// so a plain Exception would propagate instead of exercising the path under test.
				throw new MongoException("Injected loss of write acknowledgement");
			},
		};

		TestDomainEvent[] events = [new() { AggregateId = id, Data = "stable-payload" }];
		var result = await store.AppendAsync(id, "CommitOutcome", events, -1, CancellationToken.None)
			.ConfigureAwait(true);

		// THE INVARIANT: never Failed. The terminal handler cannot separate a fault that preceded the
		// write from one that followed a write which landed, so it has no grounds for asserting that
		// nothing was written.
		result.Outcome.ShouldNotBe(
			AppendOutcome.Failed,
			"Failed asserts nothing was written, which this store cannot establish once a write was sent");
		result.Outcome.ShouldBe(AppendOutcome.Unknown, "no probe reaches a generic post-write fault here");
		result.IsConcurrencyConflict.ShouldBeFalse("no other writer took this version");
		result.NextExpectedVersion.ShouldBeNull("an indeterminate append reached no known version");

		// LIVENESS, and the half that makes the committed case worth asserting: the event really is
		// durable when the fault followed a real write.
		var loaded = await store.LoadAsync(id, "CommitOutcome", CancellationToken.None).ConfigureAwait(true);
		loaded.Count.ShouldBe(committed ? 1 : 0);
	}
}
