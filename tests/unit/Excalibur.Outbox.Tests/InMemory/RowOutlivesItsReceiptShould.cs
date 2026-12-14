// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Shouldly;

namespace Excalibur.Outbox.Tests.InMemory;

/// <summary>
/// A staged-but-unsent message whose prepared-admission receipt has been removed by retention cleanup
/// must resolve to a TERMINAL outcome, read from the surviving row, rather than to an abstention every
/// retry would repeat identically.
///
/// <para>
/// These began as characterization arms asserting <c>Unknown</c> — the behaviour before the fix — and were
/// inverted when rollback-and-probe landed. The RED input for the whole file is restoring that abstention:
/// answering <c>Unknown</c> when a row exists, which is what made a reconciler halt here forever and never
/// advance its checkpoint past this event.
/// </para>
/// </summary>
/// <remarks>
/// <para>
/// THE ASYMMETRY THAT CREATES THE STATE. A receipt is removed once its admission deadline has passed,
/// whatever became of the message. A row is removed only once it has been SENT. So an unsent row outlives
/// its own receipt, and <c>CleanupAllTenantsSentMessagesAsync</c> performs both removals in one call —
/// which is why a single ordinary retention sweep is enough to reach the state.
/// </para>
/// <para>
/// WHY THIS MATTERS BEYOND ONE MESSAGE. The reconciler treats a refusal as a reason to stop and leave its
/// checkpoint where it is, deliberately, because advancing past a refusal would drop an obligation
/// silently. A refusal that never resolves therefore halts the walk permanently, so one message in this
/// state blocks recovery for every message behind it.
/// </para>
/// <para>
/// The message id here is deliberately reused across attempts rather than regenerated: in the shipped
/// system the outbox message id IS the domain event's id, so every re-staging attempt presents the same
/// identity by construction. Nothing about this needs a second tenant or a consumer-chosen id.
/// </para>
/// </remarks>
public sealed class RowOutlivesItsReceiptShould
{
	private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

	private static (ServiceProvider Provider, IOutboxStore Store, FakeTimeProvider Clock) Build()
	{
		var clock = new FakeTimeProvider(Start);
		var services = new ServiceCollection();
		services.AddSingleton<TimeProvider>(clock);
		services.AddSingleton<ILogger<global::Excalibur.Outbox.InMemory.InMemoryOutboxStore>>(
			NullLogger<global::Excalibur.Outbox.InMemory.InMemoryOutboxStore>.Instance);
		_ = services.AddInMemoryOutboxStore();
		var provider = services.BuildServiceProvider();
		return (provider, provider.GetRequiredService<IOutboxStore>(), clock);
	}

	private static OutboundMessage Message(string id) => new()
	{
		Id = id,
		MessageType = "urn:test:widget-counted",
		Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
		Headers = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			[OutboxHeaderNames.TenantId] = "acme",
		},
	};

	/// <summary>
	/// Reaching the state uses nothing but the public surface: stage, let the deadline pass, run the
	/// ordinary retention cleanup. The row is still there afterwards because it was never sent.
	/// </summary>
	private static async Task<(IOutboxStore Store, string Id)> ReachRowWithoutReceiptAsync(
		ServiceProvider provider, IOutboxStore store, FakeTimeProvider clock, CancellationToken ct)
	{
		var preparer = (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;
		var id = Guid.NewGuid().ToString("N");

		var prepared = await preparer.PrepareMessageAsync(Message(id), clock.GetUtcNow().AddMinutes(5), ct);
		(await prepared.StageAsync(ct)).ShouldBe(OutboxStageResult.Staged,
			"the first staging must succeed, or this arm is not testing what it claims");

		// Past the admission deadline, and past nothing else: the message is still unsent.
		clock.Advance(TimeSpan.FromMinutes(10));

		// Resolved through the capability probe rather than by casting, because that is how a host reaches
		// an optional store facet and it keeps this arm honest about the real seam.
		var admin = (IOutboxStoreAdmin)store.GetService(typeof(IOutboxStoreAdmin))!;
		_ = await admin.CleanupAllTenantsSentMessagesAsync(clock.GetUtcNow().AddDays(-1), 100, ct);

		return (store, id);
	}

	[Fact]
	public async Task LeaveTheRowInPlaceWhenRetentionCleanupRemovesItsReceipt()
	{
		var (provider, store, clock) = Build();
		await using var _ = provider;
		var ct = TestContext.Current.CancellationToken;

		var (_, id) = await ReachRowWithoutReceiptAsync(provider, store, clock, ct);

		// LIVENESS half: the row genuinely survives. Without this the arms below could be passing
		// because the message was cleaned away, which would be a different system entirely.
		var unsent = await store.GetUnsentMessagesAsync(10, ct);
		unsent.Select(static m => m.Id).ShouldContain(id,
			"an unsent row must survive a retention sweep; only sent rows are purged");
	}

	[Fact]
	public async Task ReportConflictWhenRestagingARowThisTenantOwnsWhoseReceiptWasRemoved()
	{
		var (provider, store, clock) = Build();
		await using var _ = provider;
		var ct = TestContext.Current.CancellationToken;

		var (_, id) = await ReachRowWithoutReceiptAsync(provider, store, clock, ct);

		// What the reconciler does: the same message identity, a FRESH deadline from its own clock.
		var preparer = (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;
		var again = await preparer.PrepareMessageAsync(Message(id), clock.GetUtcNow().AddMinutes(5), ct);

		var result = await again.StageAsync(ct);

		result.ShouldBe(OutboxStageResult.Conflict,
			"the store PROBES the surviving row and finds this tenant owns it, so it reports Conflict -- "
			+ "which a reconciler accepts as evidence the row is there, letting the checkpoint advance. "
			+ "RED input: returning Unknown here, which is what this did before and which no retry could "
			+ "ever resolve, so the reconciler halted on it forever.");
	}

	/// <summary>
	/// THE DISCRIMINATING CONTROL for the two arms around it. They assert <c>Unknown</c> and they pass, so
	/// on their own they cannot distinguish "the surviving row refuses this identity" from "the cleanup
	/// broke staging altogether". A different message id, staged through the same store after the same
	/// cleanup, must still succeed — and if this arm ever fails, the two Unknown arms prove nothing.
	/// </summary>
	[Fact]
	public async Task StillStageADifferentMessageAfterTheSameCleanup()
	{
		var (provider, store, clock) = Build();
		await using var host = provider;
		var ct = TestContext.Current.CancellationToken;

		_ = await ReachRowWithoutReceiptAsync(provider, store, clock, ct);

		var preparer = (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;
		var fresh = await preparer.PrepareMessageAsync(
			Message(Guid.NewGuid().ToString("N")), clock.GetUtcNow().AddMinutes(5), ct);

		(await fresh.StageAsync(ct)).ShouldBe(OutboxStageResult.Staged,
			"the store must still accept an identity with no surviving row, or the Unknown arms are "
			+ "measuring a broken store rather than the row-without-receipt state");
	}

	[Fact]
	public async Task AnswerTheSameTerminalOutcomeOnEveryRetryRatherThanAbstainingForever()
	{
		var (provider, store, clock) = Build();
		await using var _ = provider;
		var ct = TestContext.Current.CancellationToken;

		var (_, id) = await ReachRowWithoutReceiptAsync(provider, store, clock, ct);
		var preparer = (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;

		// Three sweeps, each with a fresh deadline, each a sweep the reconciler would make. The property
		// is RETRY-INVARIANCE: the identity and owner of a durable row never change, so the probe must
		// give the SAME terminal answer every time. That is what makes it a decision the caller can act
		// on rather than an abstention it must repeat. Before the fix every attempt answered Unknown,
		// which looks similar and means the opposite: nothing was established, so retry -- forever.
		foreach (var attempt in Enumerable.Range(1, 3))
		{
			clock.Advance(TimeSpan.FromMinutes(1));
			var handle = await preparer.PrepareMessageAsync(Message(id), clock.GetUtcNow().AddMinutes(5), ct);
			(await handle.StageAsync(ct)).ShouldBe(OutboxStageResult.Conflict,
				$"attempt {attempt}: the probe reads the same durable row and must answer identically");
		}
	}

	/// <summary>
	/// The foreign-tenant arm of the three-way probe, and the only case that needs the new outcome. A row
	/// held by a DIFFERENT tenant is not this submission's evidence, so it must not be reported as
	/// acceptance — a reconciler accepting it would discharge an obligation it never fulfilled.
	/// </summary>
	[Fact]
	public async Task ReportIdentityNotAvailableWhenTheSurvivingRowBelongsToAnotherTenant()
	{
		var (provider, store, clock) = Build();
		await using var _ = provider;
		var ct = TestContext.Current.CancellationToken;

		var (_, id) = await ReachRowWithoutReceiptAsync(provider, store, clock, ct);

		// Same message identity, a different tenant. In the shipped system this needs a consumer-chosen
		// id, which is why it is the rarer half — but it must not be confused with the owner's own retry.
		var foreign = Message(id);
		foreign.Headers[OutboxHeaderNames.TenantId] = "globex";
		foreign.TenantId = "globex";

		var preparer = (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;
		var handle = await preparer.PrepareMessageAsync(foreign, clock.GetUtcNow().AddMinutes(5), ct);

		(await handle.StageAsync(ct)).ShouldBe(OutboxStageResult.IdentityNotAvailable,
			"a row owned by another tenant is not evidence about this submission, so it must be reported "
			+ "as unavailable rather than as Conflict, which a reconciler would accept");
	}
}
