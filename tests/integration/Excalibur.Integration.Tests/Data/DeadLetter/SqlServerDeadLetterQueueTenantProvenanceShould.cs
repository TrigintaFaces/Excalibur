// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.Fixtures;
using Tests.Shared.Helpers;

using Xunit;

namespace Excalibur.Integration.Tests.Data.DeadLetter;

/// <summary>
/// Real-SqlServer provenance lock for the dead-letter queue.
/// </summary>
/// <remarks>
/// <para>
/// The DLQ stores the originating tenant as provenance so a replay re-enters the SAME tenant it was
/// dead-lettered from. An operator (no tenant) or a different tenant replaying tenant A's entry must execute
/// under A's context, or replay becomes a cross-tenant injection vector.
/// </para>
/// <para>
/// <b>Real infrastructure, never skipped.</b> The predicates under test are evaluated by the real engine
/// against a real composite primary key: whether a half-key <c>WHERE Id = @Id</c> reaches another tenant's
/// row is decided by the database, not by the caller. A mocked connection returns whatever it was told and
/// would certify the defect as fixed.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
[Collection(SqlServerDeadLetterTestCollection.CollectionName)]
public sealed class SqlServerDeadLetterQueueTenantProvenanceShould(SqlServerContainerFixture fixture)
{
	private const string TenantA = "tenant-A";
	private const string TenantB = "tenant-B";

	private readonly SqlServerContainerFixture _fixture = fixture;

	[Theory]
	[InlineData("named", null, "dead-letter.order")]
	[InlineData("named", "external.order", "external.order")]
	[InlineData("named", " ", "dead-letter.order")]
	[InlineData("dto", null, "")]
	[InlineData("dispatch", null, "")]
	public async Task PreserveFailureCaptureWithoutInventingClrIdentities(string kind, string? explicitName, string expected)
	{
		await EnsureSchemaAsync().ConfigureAwait(false);
		object message = kind switch
		{
			"named" => new NamedOrderPayload("order"),
			"dispatch" => new UnnamedOrderMessage(),
			_ => new OrderPayload("order"),
		};
		var replayCount = 0;
		var queue = QueueFor(TenantA, _ => { replayCount++; return Task.CompletedTask; });
		var metadata = explicitName is null ? null : new Dictionary<string, string> { ["MessageType"] = explicitName };
		var id = await queue.EnqueueAsync(message, DeadLetterReason.MaxRetriesExceeded, CancellationToken.None, metadata: metadata);
		var entry = await queue.GetEntryAsync(id, CancellationToken.None);
		entry.ShouldNotBeNull();
		entry.MessageType.ShouldBe(expected);
		entry.Payload.ShouldNotBeEmpty();
		(await queue.ReplayAsync(id, CancellationToken.None)).ShouldBeTrue();
		replayCount.ShouldBe(1);
	}

	[MessageName("dead-letter.order")]
	private sealed record NamedOrderPayload(string OrderId);

	private sealed class UnnamedOrderMessage : IDispatchMessage;

	private sealed class FixedTenantContext(string? tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => TenantId is not null;
	}

	[Fact]
	public async Task ReEnterTheStoredTenant_WhenReplayedByAnOperatorOrAnotherTenant()
	{
		// SAFETY — replay provenance, in two halves. Tenant A dead-letters a message; an OPERATOR (no
		// tenant context) and then TENANT B attempt to replay it.
		//
		// The operator reaches it — inspection and replay are estate-wide on this admin surface — and must
		// execute it under the tenant STORED on the entry, never the ambient caller's. RED if replay
		// re-enters the ambient context (cross-tenant injection).
		//
		// Tenant B does not reach it at all: a tenant-scoped caller addresses only its own partition, so
		// another tenant's entry resolves as not found. RED if B can replay A's dead letter.
		await EnsureSchemaAsync().ConfigureAwait(false);

		var observed = new List<string?>();
		Task Handler(object _)
		{
			observed.Add(TenantContextHolder.Current);
			return Task.CompletedTask;
		}

		var entryId = await QueueFor(TenantA).EnqueueAsync(
			new OrderPayload("order-1"), DeadLetterReason.MaxRetriesExceeded, CancellationToken.None)
			.ConfigureAwait(false);

		// Operator: no ambient tenant at all, and it must SAY it wants the estate. ReplayAllTenantsEntryAsync
		// is the named operator seam; the entry is reached because the call site spelled the intent, not
		// because a scope was left unset. It must then run under the tenant STORED on the entry.
		var operatorReplayed = await QueueFor(null, Handler)
			.ReplayAllTenantsEntryAsync(entryId, CancellationToken.None)
			.ConfigureAwait(false);

		// A DIFFERENT tenant is ambient. It must not reach the entry AT ALL: a tenant-scoped caller
		// addresses only its own partition, so tenant A's entry resolves as not found.
		bool otherTenantReplayed;
		using (TenantContextHolder.BeginScope(TenantB))
		{
			otherTenantReplayed = await QueueFor(TenantB, Handler).ReplayAsync(entryId, CancellationToken.None)
				.ConfigureAwait(false);
		}

		// NON-VACUITY, and it is load-bearing: `ShouldAllBe` is vacuously TRUE on an empty list, so a
		// replay path that silently never invoked the handler would satisfy the tenant assertion below
		// while proving nothing. The operator's replay must actually have run.
		operatorReplayed.ShouldBeTrue("an operator replays across the estate; the entry must be reachable");
		observed.Count.ShouldBe(1,
			"exactly one replay executes: the operator's. Observed " + observed.Count + " invocation(s).");

		// SAFETY 1 — replay re-enters the tenant STORED on the entry, never the caller's. Proven through
		// the operator, who carries no tenant at all: if replay used the ambient context the handler would
		// observe none, and if it used the caller's it would observe none here too. Only the stored tenant
		// produces TenantA.
		observed.ShouldAllBe(t => t == TenantA,
			"replay must re-enter the tenant STORED on the entry (" + TenantA + "), never the ambient " +
			"caller's. Observed: [" + string.Join(", ", observed.Select(t => t ?? "<none>")) + "]");

		// SAFETY 2 — and the stronger half. Tenant B does not get to replay tenant A's dead letter under
		// ANY context: it cannot address the entry, so the handler never runs for it.
		//
		// This arm previously expected B to replay it and merely land in A's context. That is a weaker
		// contract than the one implemented, which keeps another tenant's entry unaddressable rather than
		// executing it on their behalf, and it is the contract this surface documents: a tenant-scoped
		// caller supplies its partition and an entry outside it resolves as not found.
		otherTenantReplayed.ShouldBeFalse(
			"tenant B must not replay tenant A's dead letter — a scoped caller cannot address another " +
			"tenant's entry, so the replay reports not-found rather than executing it");
	}

	[Fact]
	public async Task RoundTripIntoTheSameTenant_WhenEnqueuedInspectedAndReplayed()
	{
		// LIVENESS — proves the safety arm is not satisfied by a queue that replays NOTHING (an inert store is
		// trivially "never cross-tenant"). The full admin journey must work end to end: enqueue under a tenant,
		// find the entry on the estate-wide inspect path, replay it, and land back in the SAME tenant.
		await EnsureSchemaAsync().ConfigureAwait(false);

		string? replayedUnder = null;
		Task Handler(object _)
		{
			replayedUnder = TenantContextHolder.Current;
			return Task.CompletedTask;
		}

		var entryId = await QueueFor(TenantA).EnqueueAsync(
			new OrderPayload("order-2"), DeadLetterReason.MaxRetriesExceeded, CancellationToken.None)
			.ConfigureAwait(false);

		// Estate-wide inspect, through the NAMED operator seam. An admin surface sees the entry regardless of
		// ambient tenant because the caller asked for the estate by name.
		var entries = await QueueFor(null).GetAllTenantsEntriesAsync(null, CancellationToken.None)
			.ConfigureAwait(false);
		entries.Select(e => e.Id).ShouldContain(entryId,
			"the estate-wide admin inspect path must surface the entry — a queue that returns nothing would " +
			"satisfy every cross-tenant SAFETY assertion while being completely inert");

		// PROVENANCE (oy615q). The estate-wide inspect path is exactly where an operator needs to see WHICH
		// tenant an entry belongs to — DeadLetterEntry.TenantId must reflect the stored value, not be left
		// null on a provider that has one.
		entries.Single(e => e.Id == entryId).TenantId.ShouldBe(TenantA,
			"an operator inspecting the estate-wide dead-letter list must be able to see which tenant an "
			+ "entry belongs to");

		var replayed = await QueueFor(null, Handler)
			.ReplayAllTenantsEntryAsync(entryId, CancellationToken.None)
			.ConfigureAwait(false);

		replayed.ShouldBeTrue("the replay must actually run — an inert replay proves nothing");
		replayedUnder.ShouldBe(TenantA, "the round trip must land back in the originating tenant");
	}

	[Theory]
	[InlineData(TenantA, TenantB)]
	[InlineData(TenantA, TenantA + " ")]
	[InlineData(TenantA + " ", TenantA)]
	public async Task RefuseTheScopedReadPathToAForeignTenantsEntryWhileTheNamedOperatorSeamReachesIt(string ownerTenant, string readerTenant)
	{
		// This is the arm that was PARKED because the contract was not written down. It is written down now:
		// IDeadLetterQueue states it is tenant-scoped, and estate-wide inspection lives on the admin surface
		// under names that say so. The two halves are asserted against the SAME entry id so the difference
		// is attributable to the operation called and to nothing else.
		await EnsureSchemaAsync().ConfigureAwait(false);

		// A padded tenant cannot author a row through the store any more: an owner differing from its reader
		// only by trailing whitespace is PLANTED — enqueued under a throwaway tenant, then re-stamped with the
		// raw client — so the stored-row property under test (the reader's "T" predicate must not match a
		// stored "T ") is still exercised against the real engine.
		var ownerPadded = ownerTenant != ownerTenant.Trim();
		var writer = ownerPadded ? $"staging-{Guid.NewGuid():N}" : ownerTenant;
		var entryId = await QueueFor(writer).EnqueueAsync(
			new OrderPayload("order-3"), DeadLetterReason.MaxRetriesExceeded, CancellationToken.None)
			.ConfigureAwait(false);
		if (ownerPadded)
		{
			(await RawPaddedTenant.RetagAsync(_fixture.ConnectionString, "dbo.DeadLetterQueue", writer, ownerTenant)
				.ConfigureAwait(false)).ShouldBe(1);
		}

		if (readerTenant != readerTenant.Trim())
		{
			// A padded READER is no longer a caller the store admits: every scoped door refuses it before any
			// SQL runs, so it cannot read, list or replay the entry — the strongest form of this arm's safety.
			var padded = QueueFor(readerTenant, _ => throw new InvalidOperationException("Padded reader replay executed"));
			_ = await Should.ThrowAsync<ArgumentException>(() => padded.GetEntryAsync(entryId, CancellationToken.None)).ConfigureAwait(false);
			_ = await Should.ThrowAsync<ArgumentException>(() => padded.GetEntriesAsync(CancellationToken.None)).ConfigureAwait(false);
			_ = await Should.ThrowAsync<ArgumentException>(() => padded.ReplayAsync(entryId, CancellationToken.None)).ConfigureAwait(false);

			// LIVENESS — the entry is there, the operator seam reaches it, and its owner still reads it.
			(await QueueFor(TenantB).GetAllTenantsEntryAsync(entryId, CancellationToken.None).ConfigureAwait(false))
				.ShouldNotBeNull().Id.ShouldBe(entryId);
			(await QueueFor(ownerTenant).GetEntryAsync(entryId, CancellationToken.None).ConfigureAwait(false)).ShouldNotBeNull();
			return;
		}

		// SAFETY — the SCOPED read refuses a foreign tenant's entry. Entries carry the failed message body,
		// so this is the half that must not regress: RED if the scoped path is ever widened back to the
		// estate, which is exactly what an unconditional predicate-less query would do.
		var scopedMiss = await QueueFor(readerTenant).GetEntryAsync(entryId, CancellationToken.None)
			.ConfigureAwait(false);
		scopedMiss.ShouldBeNull(
			"a tenant-scoped caller must not read another tenant's dead-letter entry, body included");

		// LIVENESS — and the entry is genuinely there. Without this the assertion above is satisfied by a
		// store that has stopped returning anything to anyone, which is the failure the scoped read cannot
		// be allowed to hide behind.
		var operatorHit = await QueueFor(TenantB).GetAllTenantsEntryAsync(entryId, CancellationToken.None)
			.ConfigureAwait(false);
		operatorHit.ShouldNotBeNull(
			"the named estate-wide seam must reach the same entry — otherwise the miss above proves nothing");
		operatorHit.Id.ShouldBe(entryId);
		(await QueueFor(readerTenant).GetEntriesAsync(CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
		(await QueueFor(readerTenant, _ => throw new InvalidOperationException("Foreign replay executed"))
			.ReplayAsync(entryId, CancellationToken.None).ConfigureAwait(false)).ShouldBeFalse();
		if (ownerPadded)
		{
			// The planted owner cannot be addressed through a scoped door; its row is proven intact by raw SQL.
			(await RawPaddedTenant.CountAsync(_fixture.ConnectionString, "dbo.DeadLetterQueue", ownerTenant,
				"Id = @v AND IsReplayed = 0", entryId).ConfigureAwait(false)).ShouldBe(1);
		}
		else
		{
			(await QueueFor(ownerTenant).GetEntryAsync(entryId, CancellationToken.None).ConfigureAwait(false)).ShouldNotBeNull();
		}
	}

	// The arm above was PARKED while the tenancy contract for GetEntryAsync/ReplayAsync was undecided:
	// asserting either scoping or estate-wide reach would have manufactured a requirement by test. The
	// contract is now stated on the interface — tenant-scoped on IDeadLetterQueue, estate-wide under
	// explicitly named operations on IDeadLetterQueueAdmin — so the arm binds a written contract rather
	// than inventing one.

	/// <param name="tenantId">
	/// The caller's tenant, or <see langword="null"/> for an operator with no tenant established.
	/// </param>
	/// <param name="replayHandler">The handler invoked on replay.</param>
	/// <param name="connectionFactory">Optional connection factory for controlled interleavings.</param>
	/// <returns>A queue for that caller.</returns>
	private SqlServerDeadLetterQueue QueueFor(string? tenantId, Func<object, Task>? replayHandler = null,
		Func<SqlConnection>? connectionFactory = null) =>
		new(
			connectionFactory ?? (() => new SqlConnection(_fixture.ConnectionString)),
			new SqlServerDeadLetterQueueOptions(),
			NullLogger<SqlServerDeadLetterQueue>.Instance,
			// The operator is modelled as the reserved untenanted partition: it is the term an absent
			// context used to resolve to, and it is the nearest constructible state now that the context is
			// required. It is NOT equivalent for these arms, and that is deliberately left visible rather
			// than papered over.
			//
			// The operator arms below need an ESTATE-WIDE read — they reach an entry stored under TenantA —
			// and they no longer get it from this parameter. AmbientScope() returns the caller's partition
			// on every path and no value here yields null, which is deliberate: estate-wide reach must not
			// be obtainable by leaving something unset. The arms call the NAMED seams instead
			// (GetAllTenantsEntriesAsync / ReplayAllTenantsEntryAsync), which pass the null scope
			// themselves. So this parameter now decides only which partition a SCOPED call addresses.
			//
			// A context resolving null is still not the substitute: tenancy active and unresolved fails
			// closed with TenantRequiredException, which threw before the assertion was ever reached.
			tenantId is null
				? UntenantedTestTenantContext.Instance
				: new FixedTenantContext(tenantId),
			replayHandler);

	private async Task EnsureSchemaAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"dead-letter replay provenance is a cross-tenant security boundary — this real-SqlServer lock must " +
			"never be skipped; a skipped lock is the gap that ships the defect");

		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);

		foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(
			"src/Excalibur/Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql"))
		{
			_ = await connection.ExecuteAsync(batch).ConfigureAwait(false);
		}
		_ = await connection.ExecuteAsync("DELETE FROM [dbo].[DeadLetterQueue]").ConfigureAwait(false);
	}

	[Fact]
	public async Task KeepSameIdTrailingSpaceTenantsIndependentAndRejectAmbiguousAdminOperations()
	{
		await EnsureSchemaAsync().ConfigureAwait(false);
		var id = await QueueFor(TenantA).EnqueueAsync(new OrderPayload("shared-id"),
			DeadLetterReason.MaxRetriesExceeded, CancellationToken.None).ConfigureAwait(false);
		await using (var connection = new SqlConnection(_fixture.ConnectionString))
		{
			await connection.OpenAsync().ConfigureAwait(false);
			_ = await connection.ExecuteAsync("""
				INSERT INTO dbo.DeadLetterQueue (Id, TenantId, MessageType, Payload, Reason, Metadata)
				SELECT Id, @Tenant, MessageType, Payload, Reason, Metadata FROM dbo.DeadLetterQueue WHERE Id = @Id
				""", new { Tenant = TenantA + " ", Id = id }).ConfigureAwait(false);
		}
		var observed = new List<string?>();
		Task Replay(object _) { observed.Add(TenantContextHolder.Current); return Task.CompletedTask; }
		// The padded sibling was planted by raw SQL above: no scoped door admits "tenant-A " any more, so its
		// row is observed by exact (value AND byte length) raw counts, and the store acts only as "tenant-A".
		var padded = TenantA + " ";
		Task<int> PaddedRows(bool replayed) => RawPaddedTenant.CountAsync(_fixture.ConnectionString,
			"dbo.DeadLetterQueue", padded, "Id = @v AND IsReplayed = " + (replayed ? "1" : "0"), id);
		var first = QueueFor(TenantA, Replay);
		var admin = QueueFor(null, Replay);
		(await first.GetEntryAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldNotBeNull().TenantId.ShouldBe(TenantA);
		(await PaddedRows(replayed: false).ConfigureAwait(false)).ShouldBe(1);
		_ = await Should.ThrowAsync<ArgumentException>(() => QueueFor(padded, Replay).GetEntryAsync(id, CancellationToken.None)).ConfigureAwait(false);
		await Should.ThrowAsync<InvalidOperationException>(() => admin.GetAllTenantsEntryAsync(id, CancellationToken.None)).ConfigureAwait(false);
		await Should.ThrowAsync<InvalidOperationException>(() => admin.ReplayAllTenantsEntryAsync(id, CancellationToken.None)).ConfigureAwait(false);
		await Should.ThrowAsync<InvalidOperationException>(() => admin.PurgeAsync(id, CancellationToken.None)).ConfigureAwait(false);
		observed.ShouldBeEmpty();
		await Should.ThrowAsync<InvalidOperationException>(() =>
			QueueFor(TenantA, _ => throw new InvalidOperationException("Before external effect"))
				.ReplayAsync(id, CancellationToken.None)).ConfigureAwait(false);
		(await first.GetEntryAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldNotBeNull().IsReplayed.ShouldBeFalse();
		(await PaddedRows(replayed: false).ConfigureAwait(false)).ShouldBe(1);
		(await first.ReplayAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();
		observed.ShouldBe(new[] { TenantA });
		(await first.GetEntryAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldNotBeNull().IsReplayed.ShouldBeTrue();
		// SAFETY — replaying "tenant-A" marked only its own row: the same-id padded sibling is untouched.
		(await PaddedRows(replayed: false).ConfigureAwait(false)).ShouldBe(1);
		(await PaddedRows(replayed: true).ConfigureAwait(false)).ShouldBe(0);
		(await first.ReplayAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldBeFalse();
	}

	[Fact]
	public async Task PurgeOnlyTheResolvedTenantWhenATrailingSpaceSiblingAppearsAfterLookup()
	{
		await EnsureSchemaAsync().ConfigureAwait(false);
		var id = await QueueFor(TenantA).EnqueueAsync(new OrderPayload("purge-interleaving"),
			DeadLetterReason.MaxRetriesExceeded, CancellationToken.None).ConfigureAwait(false);
		var connections = 0;
		SqlConnection Factory()
		{
			if (++connections == 2)
			{
				// The synchronous factory boundary is after lookup and before the purge statement.
				using var insertConnection = new SqlConnection(_fixture.ConnectionString);
				_ = insertConnection.Execute("""
					INSERT INTO dbo.DeadLetterQueue (Id, TenantId, MessageType, Payload, Reason, Metadata)
					SELECT Id, @Tenant, MessageType, Payload, Reason, Metadata FROM dbo.DeadLetterQueue WHERE Id = @Id
					""", new { Tenant = TenantA + " ", Id = id });
			}
			return new SqlConnection(_fixture.ConnectionString);
		}
		(await QueueFor(null, connectionFactory: Factory).PurgeAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();
		connections.ShouldBe(2);
		(await QueueFor(TenantA).GetEntryAsync(id, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		// The sibling planted mid-purge survives; it is counted exactly by raw SQL since no door admits it.
		(await RawPaddedTenant.CountAsync(_fixture.ConnectionString, "dbo.DeadLetterQueue", TenantA + " ", "Id = @v", id)
			.ConfigureAwait(false)).ShouldBe(1);
	}

	private sealed record OrderPayload(string OrderId);
}
