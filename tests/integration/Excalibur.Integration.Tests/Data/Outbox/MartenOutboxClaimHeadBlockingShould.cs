// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.Marten;

using global::Marten;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-PostgreSQL locks on drain progress: a claimable message is nominated however many INELIGIBLE
/// messages sit ahead of it in drain order.
/// </summary>
/// <remarks>
/// <para>
/// The property, which the guarantee document now states beside the disjointness property: <b>nomination is
/// not head-blocked.</b> An eligible staged message is eventually nominated regardless of how many
/// ineligible ones precede it, because the cap on a drain applies AFTER the eligibility predicate rather
/// than before it.
/// </para>
/// <para>
/// It did not hold. The candidate query capped at the requested batch size, and that query cannot see the
/// claims table — eligibility (a live lease, a retry floor) is decided by the claim statement afterwards.
/// So a batch's worth of ineligible messages at the head filled the candidate list, the claim won nothing,
/// and the drain returned empty on every poll while healthy messages waited behind them. Nothing reported
/// it: an empty drain is indistinguishable from an empty outbox.
/// </para>
/// <para>
/// A mock cannot prove this. The eligibility filter is a <c>WHERE</c> clause on PostgreSQL evaluated inside
/// <c>INSERT … ON CONFLICT DO UPDATE … RETURNING</c>, and what the drain gets back is that statement's
/// <c>RETURNING</c> set. The two sibling cloud stores already carry an equivalent arm; this provider did not.
/// </para>
/// <para>
/// NOT skip-gated.
/// </para>
/// </remarks>
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Database", "Postgres")]
public sealed class MartenOutboxClaimHeadBlockingShould
{
	/// <summary>Long enough that the blockers' leases cannot age out mid-arm.</summary>
	private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(10);

	/// <summary>
	/// One document store per arm, keyed by that arm's schema, and never disposed: <c>DocumentStore.For</c>
	/// builds an <c>NpgsqlDataSource</c> that Npgsql pools by connection string, so disposing one would
	/// break every later arm in this collection.
	/// </summary>
	/// <remarks>
	/// Per-arm rather than shared because both arms below assert on EXACT sets of messages. A document
	/// another arm staged is a legitimate candidate for this one's drain — it sits in the same table with
	/// the same status, and its claim lives in the other arm's claims table where this drain cannot see it —
	/// so a shared schema would make the drain hand back somebody else's messages and the assertions would
	/// fail for a reason that has nothing to do with the property under test.
	/// </remarks>
	private static readonly Dictionary<string, IDocumentStore> DocumentStores = new(StringComparer.Ordinal);

	private readonly PostgresOutboxStoreContainerFixture _fixture;

	public MartenOutboxClaimHeadBlockingShould(PostgresOutboxStoreContainerFixture fixture) => _fixture = fixture;

	/// <summary>
	/// LIVENESS, and the arm the filed defect names: a healthy message behind a full batch of leased ones is
	/// still claimed.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The batch size equals the number of blockers deliberately. That is the state that discriminates:
	/// with the cap on the wrong side of the filter the candidate list is exactly the blockers, so the claim
	/// wins nothing. One blocker fewer, or one message larger a batch, and the arm passes either way.
	/// RED input: cap the candidate read at <c>batchSize</c> instead of over-offering.
	/// </remarks>
	[Fact]
	public async Task ClaimAHealthyMessage_BehindAFullBatchOfMessagesLeasedByAnotherDispatcher()
	{
		const int BatchSize = 3;
		_fixture.DockerAvailable.ShouldBeTrue(
			"drain progress is a delivery-liveness control -- never skipped");

		var schema = NewSchemaName();
		var holder = NewStore(schema);

		// A full batch of messages at the head, all taken by another dispatcher and held under a live lease.
		var blocked = new List<string>();

		for (var i = 0; i < BatchSize; i++)
		{
			blocked.Add(await StageAsync(holder).ConfigureAwait(false));
		}

		var held = await ClaimAsync(holder, BatchSize).ConfigureAwait(false);
		held.Count.ShouldBe(BatchSize,
			"control: the holder must actually hold every message at the head, or nothing is blocking.");

		// The message behind them. Staged last, so it is last in drain order.
		var healthy = await StageAsync(holder).ConfigureAwait(false);

		// A separate instance is a separate dispatcher: the claim identity is per instance.
		var drainer = NewStore(schema);
		var drained = await ClaimAsync(drainer, BatchSize).ConfigureAwait(false);

		drained.ShouldBe([healthy],
			"the drain returned nothing while a claimable message was waiting. The candidate read was capped "
			+ "before the eligibility filter ran, so a batch's worth of leased messages at the head consumed "
			+ "every candidate slot and the claim won none of them -- and an empty drain looks exactly like an "
			+ "empty outbox.");

		// SAFETY, in the same arm: reaching past the blockers must not mean taking them.
		foreach (var id in blocked)
		{
			drained.ShouldNotContain(id,
				"over-offering candidates must not hand out a message under another dispatcher's live lease -- "
				+ "the claim statement, not the candidate read, is what excludes it.");
		}
	}

	/// <summary>
	/// SAFETY and LIVENESS: the drain returns no more than it was asked for, and the surplus it offered is
	/// RELEASED rather than left leased.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The second half is the one that matters and the one a cap alone would not give. Over-offering claims
	/// more rows than the batch needs; if the surplus were simply dropped it would sit leased by a dispatcher
	/// that never received it and never sends it, stranded until the lease aged out — a fix that converted
	/// head-blocking into a slow leak. The arm asserts a second dispatcher can take them immediately.
	/// RED input: return every winner instead of capping, or omit the release on the surplus.
	/// </remarks>
	[Fact]
	public async Task ReturnNoMoreThanTheBatchSize_AndLeaveTheSurplusImmediatelyClaimable()
	{
		const int Staged = 10;
		const int BatchSize = 3;
		_fixture.DockerAvailable.ShouldBeTrue("never skipped");

		var schema = NewSchemaName();
		var first = NewStore(schema);
		var staged = new List<string>();

		for (var i = 0; i < Staged; i++)
		{
			staged.Add(await StageAsync(first).ConfigureAwait(false));
		}

		var drained = await ClaimAsync(first, BatchSize).ConfigureAwait(false);

		drained.Count.ShouldBe(BatchSize,
			"a drain must hand back exactly what it was asked for; over-offering is how candidates are found, "
			+ "not a licence to return more messages than the caller's batch.");

		// The surplus the drain claimed and did not return must be free again at once, for anybody.
		var second = NewStore(schema);
		var remaining = await ClaimAsync(second, Staged).ConfigureAwait(false);

		remaining.Count.ShouldBe(Staged - BatchSize,
			"every message the drain offered but did not return must have been released. Left leased, it "
			+ "would be held by a dispatcher that never received it and so will never send it, unsendable "
			+ "until the lease ages out.");

		remaining.Order(StringComparer.Ordinal)
			.ShouldBe(staged.Except(drained, StringComparer.Ordinal).Order(StringComparer.Ordinal),
				"and the released set must be exactly the messages the first drain did not return.");
	}

	private static string NewSchemaName() => $"mo_hb_{Guid.NewGuid():N}"[..18];

	private static async Task<string> StageAsync(MartenOutboxStore store)
	{
		var message = new OutboundMessage("test.message", [1, 2, 3], "dest");
		await store.StageMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
		return message.Id;
	}

	private static async Task<IReadOnlyList<string>> ClaimAsync(MartenOutboxStore store, int batch) =>
		[.. (await store.GetUnsentMessagesAsync(batch, CancellationToken.None).ConfigureAwait(false))
			.Select(static m => m.Id)];

	private MartenOutboxStore NewStore(string schema)
	{
		IDocumentStore documentStore;

		lock (DocumentStores)
		{
			if (!DocumentStores.TryGetValue(schema, out var existing))
			{
				existing = DocumentStore.For(opts =>
				{
					opts.Connection(_fixture.ConnectionString);
					opts.AutoCreateSchemaObjects = global::JasperFx.AutoCreate.All;
					opts.DatabaseSchemaName = schema;
				});

				DocumentStores[schema] = existing;
			}

			documentStore = existing;
		}

		var options = new MartenOutboxStoreOptions
		{
			ClaimTimeout = ClaimTimeout,
			ClaimsSchemaName = schema,
			ClaimsTableName = "excalibur_outbox_claims",
		};

		return new MartenOutboxStore(
			documentStore, Options.Create(options), NullLogger<MartenOutboxStore>.Instance, null);
	}
}
