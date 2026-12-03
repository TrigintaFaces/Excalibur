// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Tests.Shared.Helpers;

using Xunit;

namespace Tests.Shared.Conformance.Saga;

/// <summary>
/// Conformance kit for a DURABLE saga timeout store: failure holds that survive the process, the
/// timer-recovery receiver, and leases judged on the store's clock. Every store is resolved through its
/// provider's own saga-builder registration, never constructed by hand.
/// </summary>
/// <remarks>
/// <para>
/// Hosted delivery refuses a timeout store without durable holds, and committing timer-owing saga state
/// refuses a store without the recovery receiver, so a store that passes only the claim kit
/// (<see cref="SagaTimeoutStoreConformanceTestBase"/>) cannot run a saga that schedules a timeout. These arms
/// are the rest of the contract, written against behaviour and run against the real database.
/// </para>
/// <para>
/// To bind a provider: derive, implement <see cref="ConfigureProvider"/> with the provider's
/// <c>AddSagas(saga =&gt; saga.UseX(...))</c> registration, and <see cref="CleanupAsync"/>.
/// </para>
/// </remarks>
public abstract class SagaTimeoutDurableStoreConformanceTestBase : SagaTimerConsumptionConformanceTestBase
{
	private static readonly string[] ExpectedFirstHeldPageIds = ["hold-a", "hold-b"];

	/// <inheritdoc/>
	/// <remarks>A scope-document store keeps one Known entry per tracked timer in the scope's document.</remarks>
	protected sealed override async Task<int> CountRetainedTimerAuthorityAsync(ISagaTimeoutStore store, string tenantId, Guid sagaId)
	{
		var durable = store as Excalibur.Saga.Storage.Durable.DurableSagaTimeoutStore
			?? throw new InvalidOperationException("The provider's timeout store is not a scope-document store.");
		var scope = await durable.ReadScopeDocumentAsync(tenantId, sagaId.ToString("D"), CancellationToken.None).ConfigureAwait(false);
		return scope?.Recovery?.Known.Count ?? 0;
	}

	/// <summary>
	/// Replaces the stored body of one timeout scope with a document the store cannot read, leaving the fields
	/// claim discovery uses untouched, so the scope is still nominated and every operation on it fails.
	/// </summary>
	/// <param name="tenantId">The scope's tenant.</param>
	/// <param name="sagaKey">The scope's saga key (a GUID saga identifier in its canonical form).</param>
	protected abstract Task CorruptScopeAsync(string tenantId, string sagaKey);

	// ------------------------------------------------------------------ wiring

	[Fact]
	public async Task RegisterADurableStoreThatHostedDeliveryAccepts()
	{
		var provider = NewProvider("hold-tenant", 120);
		var store = provider.GetRequiredService<ISagaTimeoutStore>();
		store.GetType().Name.ShouldNotContain("InMemory", Case.Insensitive, "the provider must register its durable timeout store");
		var facet = Facet(store);
		facet.HoldsSurviveProcessRestart.ShouldBeTrue("hosted delivery refuses holds that die with the process");
		await facet.ValidateFailureStorageAsync(CancellationToken.None).ConfigureAwait(false);
		(store.GetService(typeof(ISagaTimerRecoveryStore)) as ISagaTimerRecoveryStore)
			.ShouldNotBeNull("timer-owing saga state cannot commit without the recovery receiver");
		(store.GetService(typeof(ISagaTimeoutClaimRenewal)) as ISagaTimeoutClaimRenewal).ShouldNotBeNull();
		var validators = provider.GetServices<IStartupPrerequisiteValidator>().ToArray();
		validators.ShouldNotBeEmpty("WithTimeouts registers the startup validator that refuses a volatile timeout store");
		foreach (var validator in validators) { validator.Validate(); }
	}

	// ------------------------------------------------------------------ scope isolation

	/// <summary>
	/// A scope that fails on every operation does not stop the poll: it is skipped and reported, the healthy
	/// scope's timer is still claimed in the same poll, and the failing scope is not nominated ahead of healthy
	/// work on the next poll. A poll whose earliest-due scope is unreadable must not claim nothing for everyone.
	/// </summary>
	[Fact]
	public async Task SkipAndReportAScopeThatCannotBeWritten_AndStillClaimTheHealthyScope()
	{
		var poisoned = DueTimeout() with { DueAt = DateTimeOffset.UtcNow.AddHours(-3) };
		await NewStore("poison-tenant").ScheduleTimeoutAsync(poisoned, CancellationToken.None).ConfigureAwait(false);
		var healthy = DueTimeout() with { DueAt = DateTimeOffset.UtcNow.AddHours(-1) };
		await NewStore("healthy-tenant").ScheduleTimeoutAsync(healthy, CancellationToken.None).ConfigureAwait(false);
		await CorruptScopeAsync("poison-tenant", Guid.Parse(poisoned.SagaId).ToString("D")).ConfigureAwait(false);

		using var logs = new CapturingLoggerProvider();
		var faults = 0L;
		using var listener = new System.Diagnostics.Metrics.MeterListener();
		listener.InstrumentPublished = (instrument, l) =>
		{
			if (instrument.Name == "excalibur.saga.timeout_scope_faults") { l.EnableMeasurementEvents(instrument); }
		};
		listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref faults, value));
		listener.Start();
		var claimer = NewProvider("claimer-tenant", 120, logs).GetRequiredService<ISagaTimeoutStore>();

		var first = await claimer.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None).ConfigureAwait(false);

		first.ShouldHaveSingleItem().Timeout.TimeoutId.ShouldBe(healthy.TimeoutId,
			"the healthy scope's due timer must be claimed in the same poll that skipped the failing scope");
		logs.Entries.ShouldContain(e => e.EventId.Id == 121211 && e.Level == LogLevel.Warning && e.Message.Contains("poison-tenant"),
			"a skipped scope must be reported, naming the scope an operator has to repair");
		Interlocked.Read(ref faults).ShouldBeGreaterThan(0, "a skipped scope must be counted");
		var reportsAfterFirstPoll = logs.Entries.Count(e => e.EventId.Id == 121211);

		var next = DueTimeout() with { DueAt = DateTimeOffset.UtcNow.AddHours(-2) };
		await NewStore("healthy-tenant").ScheduleTimeoutAsync(next, CancellationToken.None).ConfigureAwait(false);
		var second = await claimer.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None).ConfigureAwait(false);
		second.ShouldHaveSingleItem().Timeout.TimeoutId.ShouldBe(next.TimeoutId,
			"the failing scope must not be nominated ahead of healthy work on every later poll");
		logs.Entries.Count(e => e.EventId.Id == 121211).ShouldBe(reportsAfterFirstPoll,
			"a failing scope backs off for a lease instead of being retried, and reported, on every poll");
	}

	// ------------------------------------------------------------------ lease and token

	/// <summary>
	/// A renewed claim's lease restarts on the store clock: after the original lease has run out a second
	/// processor still cannot claim the timeout, and it can once the renewed lease runs out too.
	/// </summary>
	[Fact]
	public async Task RestartTheLeaseOnTheStoreClock_WhenTheCurrentClaimIsRenewed()
	{
		var store = NewStore(leaseSeconds: 2);
		await store.ScheduleTimeoutAsync(DueTimeout(), CancellationToken.None).ConfigureAwait(false);
		var claim = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, CancellationToken.None).ConfigureAwait(false)).ShouldHaveSingleItem();
		var renewal = (ISagaTimeoutClaimRenewal)store.GetService(typeof(ISagaTimeoutClaimRenewal))!;

		await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
		(await renewal.TryRenewClaimAsync(claim, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();
		await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
		(await NewStore(leaseSeconds: 2).ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeEmpty("three seconds after the claim, the renewed lease (restarted at 1.5s) has not run out");

		ClaimedSagaTimeout? reclaimed = null;
		using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		while (reclaimed is null)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(200), budget.Token).ConfigureAwait(false); // delay-ok: waits for a real lease on the store clock
			reclaimed = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, budget.Token).ConfigureAwait(false)).SingleOrDefault();
		}
		(await renewal.TryRenewClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeFalse("the original claim was superseded by the re-claim and must not be renewable");
		(await store.MarkDeliveredAsync(reclaimed, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
	}

	/// <summary>
	/// Retirement is conditional on the claim token: once a lease has been taken over, the stalled holder's
	/// retirement is refused and the live claimant's is not.
	/// </summary>
	[Fact]
	public async Task RefuseAStaleHoldersRetirement_AfterItsLeaseWasTakenOver()
	{
		var store = NewStore(leaseSeconds: 1);
		await store.ScheduleTimeoutAsync(DueTimeout(), CancellationToken.None).ConfigureAwait(false);
		var stale = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, CancellationToken.None).ConfigureAwait(false)).ShouldHaveSingleItem();
		var live = await WaitForReclaimAsync(store).ConfigureAwait(false);
		live.ClaimToken.ShouldNotBe(stale.ClaimToken, "a re-claim carries a fresh token");

		(await store.MarkDeliveredAsync(stale, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(SagaTimeoutRetirementOutcome.Superseded, "a holder whose lease was taken over must not retire the live claim");
		(await store.MarkDeliveredAsync(live, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
		(await store.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
	}

	/// <summary>A scheduled timeout is visible to, and claimable by, a store in a fresh process.</summary>
	[Fact]
	public async Task KeepScheduledTimeoutsAcrossAFreshProcess_WithTheirPayload()
	{
		var timeout = DueTimeout();
		await NewStore().ScheduleTimeoutAsync(timeout, CancellationToken.None).ConfigureAwait(false);
		var fresh = NewStore();
		var claim = (await fresh.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 10, CancellationToken.None).ConfigureAwait(false)).ShouldHaveSingleItem();
		claim.Timeout.TimeoutId.ShouldBe(timeout.TimeoutId);
		claim.Timeout.TimeoutData.ShouldBe(timeout.TimeoutData);
		claim.Timeout.DueAt.ShouldBe(timeout.DueAt);
		claim.Timeout.TenantId.ShouldBe("hold-tenant");
		(await fresh.MarkDeliveredAsync(claim, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
	}

	// ------------------------------------------------------------------ failure holds

	[Theory]
	[InlineData(MessageFailureKind.Permanent)]
	[InlineData(MessageFailureKind.Poison)]
	[InlineData(MessageFailureKind.Unknown)]
	public async Task HoldTheOriginalFailure_AndQueryItsDetachedPayloadFromAnIndependentStore(MessageFailureKind kind)
	{
		var token = CancellationToken.None;
		var store = NewStore(); var facet = Facet(store);
		var timeout = FailureTimeout();
		await store.ScheduleTimeoutAsync(timeout, token);
		var claim = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 10, token)).ShouldHaveSingleItem();
		var held = RequireHeld(await facet.TryHoldFailureAsync(new SagaTimeoutFailureObservation(claim, kind, "actual classified fault"), claim, Guid.NewGuid(), token));
		(await store.MarkDeliveredAsync(claim, token)).ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
		var independent = NewStore();
		(await independent.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 10, token)).ShouldBeEmpty("a held timeout is not redelivered");
		var saved = (await Facet(independent).GetHeldFailuresAsync("hold-tenant", null, 10, null, token)).Items.ShouldHaveSingleItem();
		saved.Timeout.TimeoutId.ShouldBe(timeout.TimeoutId); saved.Timeout.DueAt.ShouldBe(timeout.DueAt);
		saved.Timeout.TimeoutData.ShouldBe(timeout.TimeoutData); saved.Kind.ShouldBe(kind);
		saved.Timeout.TimeoutData![0] = 99;
		(await Facet(independent).GetHeldFailuresAsync("hold-tenant", null, 10, null, token)).Items[0].Timeout.TimeoutData.ShouldBe(timeout.TimeoutData);
		(await independent.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).ShouldHaveSingleItem().TimeoutId.ShouldBe(timeout.TimeoutId);
		var healthy = FailureTimeout(); await independent.ScheduleTimeoutAsync(healthy, token);
		var live = (await independent.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 10, token)).ShouldHaveSingleItem("liveness: a hold blocks only its own timeout");
		live.Timeout.TimeoutId.ShouldBe(healthy.TimeoutId);
		(await independent.MarkDeliveredAsync(live, token)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
		held.State.ShouldBe(SagaTimeoutHoldState.Held);
	}

	[Fact]
	public async Task ReconcileAHold_AndObserveAnotherOperationWithoutClaimingItsCommit()
	{
		var token = CancellationToken.None;
		var store = NewStore(); var facet = Facet(store);
		await store.ScheduleTimeoutAsync(FailureTimeout(), token);
		var claim = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var observation = new SagaTimeoutFailureObservation(claim, MessageFailureKind.Unknown, "original");
		var operation = Guid.NewGuid();
		var held = RequireHeld(await facet.TryHoldFailureAsync(observation, claim, operation, token));
		RequireHeld(await facet.TryHoldFailureAsync(observation, claim, operation, token)).Token.Value.ShouldBe(held.Token.Value);
		RequireHeld(await facet.TryHoldFailureAsync(observation, claim, Guid.NewGuid(), token)).Token.Value.ShouldBe(held.Token.Value);
		(await facet.TryHoldFailureAsync(new(claim, MessageFailureKind.Unknown, "conflict"), claim, operation, token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.Rejected);
		(await facet.TryHoldFailureAsync(observation, claim with { ClaimToken = "not-the-recorded-operation" }, operation, token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.Rejected);
		(await facet.GetHeldFailuresAsync("hold-tenant", null, 10, null, token)).Items.Count.ShouldBe(1);
	}

	[Fact]
	public async Task ResumeACycleOnce_AndRejectTheOldObservationAfterReceiptTurnover()
	{
		var token = CancellationToken.None;
		var store = NewStore(); var facet = Facet(store);
		await store.ScheduleTimeoutAsync(FailureTimeout(), token);
		var first = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var original = new SagaTimeoutFailureObservation(first, MessageFailureKind.Unknown, "original"); var op = Guid.NewGuid();
		var held = RequireHeld(await facet.TryHoldFailureAsync(original, first, op, token)); var resume = Guid.NewGuid();
		(await Facet(NewStore()).TryResumeHeldFailureAsync(held.Token, resume, token)).ShouldNotBeNull().State.ShouldBe(SagaTimeoutHoldState.Resumed);
		var second = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem("liveness: a resumed timeout is claimable again");
		second.SourceEpoch.ShouldBe(first.SourceEpoch); second.DeliveryEpoch.ShouldNotBe(first.DeliveryEpoch);
		await facet.TryResumeHeldFailureAsync(held.Token, resume, token);
		var secondHeld = RequireHeld(await facet.TryHoldFailureAsync(new(second, MessageFailureKind.Unknown, "second"), second, Guid.NewGuid(), token));
		await facet.TryResumeHeldFailureAsync(secondHeld.Token, Guid.NewGuid(), token);
		var current = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		(await facet.TryHoldFailureAsync(original, first, op, token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.ObservationEnded);
		(await facet.TryHoldFailureAsync(original, current, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.ObservationEnded);
		(await facet.TryResumeHeldFailureAsync(held.Token, Guid.NewGuid(), token)).ShouldBeNull();
		(await store.MarkDeliveredAsync(current, token)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task NeverResurrectACanceledSourceOrAnIdenticalReplacement(bool cancelAll)
	{
		var token = CancellationToken.None;
		var store = NewStore(); var facet = Facet(store);
		var timeout = FailureTimeout(); await store.ScheduleTimeoutAsync(timeout, token);
		var first = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var observation = new SagaTimeoutFailureObservation(first, MessageFailureKind.Unknown, "original"); var op = Guid.NewGuid();
		var held = RequireHeld(await facet.TryHoldFailureAsync(observation, first, op, token));
		if (cancelAll) { await store.CancelAllTimeoutsAsync(timeout.SagaId, token); }
		else { await store.CancelTimeoutAsync(timeout.SagaId, timeout.TimeoutId, token); }
		(await facet.TryResumeHeldFailureAsync(held.Token, Guid.NewGuid(), token)).ShouldBeNull();
		var ended = await facet.TryHoldFailureAsync(observation, first, op, token);
		ended.Outcome.ShouldBe(SagaTimeoutHoldOutcome.ObservationEnded); ended.Receipt.ShouldBeNull();
		await store.ScheduleTimeoutAsync(timeout, token);
		var replacement = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		replacement.SourceEpoch.ShouldNotBe(first.SourceEpoch); replacement.Timeout.TimeoutData.ShouldBe(first.Timeout.TimeoutData);
		(await facet.TryHoldFailureAsync(observation, replacement, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.ObservationEnded);
		(await store.MarkDeliveredAsync(first, token)).ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
		(await store.MarkDeliveredAsync(replacement, token)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
	}

	[Fact]
	public async Task RefuseAWrongPartitionAddressOrLease_WithoutAFalseEndProof()
	{
		var token = CancellationToken.None;
		var store = NewStore(); var facet = Facet(store);
		await store.ScheduleTimeoutAsync(FailureTimeout(), token);
		var claim = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var observation = new SagaTimeoutFailureObservation(claim, MessageFailureKind.Unknown, "original");
		// A wrong partition address is expressed as a different tenant, not as a padded one: every door that
		// establishes a tenant now refuses a padded identifier, so a store can no longer be addressed at
		// "hold-tenant " at all. The refusal is bound by ATenantDoorRefusesAPaddedIdentifierShould, and the
		// property this line carries -- a store in another partition cannot hold this claim's failure -- is
		// unchanged and still reachable.
		(await Facet(NewStore(tenant: "other-tenant")).TryHoldFailureAsync(observation, claim, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.Rejected);
		var padded = claim with { Timeout = claim.Timeout with { TimeoutId = claim.Timeout.TimeoutId + " " } };
		(await facet.TryHoldFailureAsync(new(padded, MessageFailureKind.Unknown, "original"), padded, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.Rejected);
		var saga = claim with { Timeout = claim.Timeout with { SagaId = "another-saga" } };
		(await facet.TryHoldFailureAsync(new(saga, MessageFailureKind.Unknown, "original"), saga, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.Rejected);
		(await facet.TryHoldFailureAsync(observation, claim with { ClaimToken = "stale-token" }, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.RetryWithFreshClaim);
		RequireHeld(await facet.TryHoldFailureAsync(observation, claim, Guid.NewGuid(), token));
	}

	[Fact]
	public async Task PageHeldSourcesInTheExactPartitionAndFilter()
	{
		var token = CancellationToken.None;
		var store = NewStore(); var facet = Facet(store);
		foreach (var id in new[] { "hold-a", "hold-b", "hold-c" })
		{
			await store.ScheduleTimeoutAsync(FailureTimeout(id), token);
			var claim = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
			RequireHeld(await facet.TryHoldFailureAsync(new(claim, MessageFailureKind.Unknown, "page"), claim, Guid.NewGuid(), token));
		}
		var page = await facet.GetHeldFailuresAsync("hold-tenant", null, 2, null, token);
		page.Items.Select(item => item.Timeout.TimeoutId).ShouldBe(ExpectedFirstHeldPageIds);
		var next = await facet.GetHeldFailuresAsync("hold-tenant", null, 2, page.NextCursor.ShouldNotBeNull(), token);
		next.Items.ShouldHaveSingleItem().Timeout.TimeoutId.ShouldBe("hold-c"); next.NextCursor.ShouldBeNull();
		(await facet.GetHeldFailuresAsync("hold-tenant", "manual-failure", 10, null, token)).Items.Count.ShouldBe(3);
		(await Facet(NewStore("other-tenant")).GetHeldFailuresAsync("other-tenant", null, 10, null, token)).Items.ShouldBeEmpty();
		await Should.ThrowAsync<ArgumentException>(() => facet.GetHeldFailuresAsync("hold-tenant", "different-filter", 2, page.NextCursor, token).AsTask());
		await Should.ThrowAsync<InvalidOperationException>(() => facet.GetHeldFailuresAsync("hold-tenant ", null, 2, null, token).AsTask());
	}

	[Fact]
	public async Task RebindAFailureOnlyAfterARealFreshStoreEligibleClaim()
	{
		var token = CancellationToken.None;
		var store = NewStore(leaseSeconds: 1); var facet = Facet(store);
		await store.ScheduleTimeoutAsync(FailureTimeout(), token);
		var first = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var observation = new SagaTimeoutFailureObservation(first, MessageFailureKind.Unknown, "original");
		var next = await WaitForReclaimAsync(store);
		next.ClaimToken.ShouldNotBe(first.ClaimToken); next.SourceEpoch.ShouldBe(first.SourceEpoch); next.DeliveryEpoch.ShouldBe(first.DeliveryEpoch);
		(await facet.TryHoldFailureAsync(observation, first, Guid.NewGuid(), token)).Outcome.ShouldBe(SagaTimeoutHoldOutcome.RetryWithFreshClaim);
		RequireHeld(await facet.TryHoldFailureAsync(observation, next, Guid.NewGuid(), token));
	}

	[Fact]
	public async Task PreserveOwnedCancellationAuthorityAcrossHoldAndResumeRefusal()
	{
		var token = CancellationToken.None;
		using var harness = NewHarness("hold-tenant");
		var id = Guid.NewGuid().ToString(); await harness.HandleAsync(new(id, "one"), Guid.NewGuid().ToString("N"), token);
		var claim = (await harness.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var delivery = claim.OwnedDelivery.ShouldNotBeNull();
		var facet = Facet(harness.Timers);
		var held = RequireHeld(await facet.TryHoldFailureAsync(new(claim, MessageFailureKind.Unknown, "owned"), claim, Guid.NewGuid(), token));
		await harness.Timers.CancelAllTimeoutsAsync(id, token);
		(await facet.TryResumeHeldFailureAsync(held.Token, Guid.NewGuid(), token)).ShouldBeNull();
		(await harness.Receiver.IsTimeoutDeliveryCurrentAsync(delivery, token)).ShouldBeFalse();
		(await harness.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).ShouldBeEmpty();
	}

	// ------------------------------------------------------------------ timer recovery

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Recovery_PreservesOwnBatchOrderAndExactReplayWithoutRehandling(bool cancelAllFirst)
	{
		var token = CancellationToken.None;
		using var harness = NewHarness(TenantDefaults.DefaultTenantId);
		var message = new RecoveryEvent(Guid.NewGuid().ToString(), cancelAllFirst ? "cancel-all-schedule" : "schedule-cancel");
		var delivery = Guid.NewGuid().ToString("N");
		await harness.HandleAsync(message, delivery, token);
		var committed = (await harness.States.LoadAsync<DurableTimeoutConformanceState>(Guid.Parse(message.SagaId), token)).ShouldNotBeNull();
		var journal = harness.Tap.Journals.ShouldHaveSingleItem();
		var rows = await harness.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token);
		rows.Count.ShouldBe(cancelAllFirst ? 1 : 0);
		if (cancelAllFirst) { rows[0].TimeoutId.ShouldBe(committed.Ids.ShouldHaveSingleItem()); }
		var replay = await harness.Receiver.ApplyAsync(journal, token);
		replay.Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.AlreadyApplied);
		replay.IntentResults.Count.ShouldBe(2);
		await harness.HandleAsync(message, delivery, token); // New coordinator; same delivery.
		harness.Counter.Handlers.ShouldBe(1);
		harness.Tap.Journals.Count.ShouldBe(1);
		(await harness.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).Count.ShouldBe(cancelAllFirst ? 1 : 0);
		var rawReuse = new SagaTimeout(committed.Ids[0], message.SagaId, "raw", "raw", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
		await Should.ThrowAsync<InvalidOperationException>(() => harness.Timers.ScheduleTimeoutAsync(rawReuse, token));
	}

	[Fact]
	public async Task Recovery_ExternalCancelOneBeforeApplyRetainsTheOtherOriginalTimer()
	{
		var token = CancellationToken.None;
		using var harness = NewHarness(TenantDefaults.DefaultTenantId);
		var message = new RecoveryEvent(Guid.NewGuid().ToString(), "two");
		harness.Tap.BeforeApply = async journal =>
		{
			var saved = (await harness.States.LoadAsync<DurableTimeoutConformanceState>(journal.Scope.SagaId, token)).ShouldNotBeNull();
			saved.PendingTimerRecovery.ShouldNotBeNull().BatchId.ShouldBe(journal.BatchId);
			await harness.Timers.CancelTimeoutAsync(message.SagaId, saved.Ids[0], token);
		};
		await harness.HandleAsync(message, Guid.NewGuid().ToString("N"), token);
		var state = (await harness.States.LoadAsync<DurableTimeoutConformanceState>(Guid.Parse(message.SagaId), token)).ShouldNotBeNull();
		(await harness.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).ShouldHaveSingleItem().TimeoutId.ShouldBe(state.Ids[1]);
		var replay = await harness.Receiver.ApplyAsync(harness.Tap.Journals.ShouldHaveSingleItem(), token);
		replay.IntentResults[0].Outcome.ShouldBe(SagaTimerRecoveryIntentOutcome.Cancelled);
		replay.IntentResults[1].Outcome.ShouldBe(SagaTimerRecoveryIntentOutcome.Applied);
		harness.Counter.Handlers.ShouldBe(1);
	}

	[Fact]
	public async Task Recovery_RetirementRetainsAuthority_CancelInvalidatesQueuedDelivery_AndNewWorkRemainsLive()
	{
		var token = CancellationToken.None;
		using var harness = NewHarness(TenantDefaults.DefaultTenantId);
		var id = Guid.NewGuid().ToString();
		await harness.HandleAsync(new(id, "one"), Guid.NewGuid().ToString("N"), token);
		var original = harness.Tap.Journals.ShouldHaveSingleItem();
		var claim = (await harness.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 10, token)).ShouldHaveSingleItem();
		var origin = claim.OwnedDelivery.ShouldNotBeNull();
		(await harness.Timers.MarkDeliveredAsync(claim, token)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
		(await harness.Receiver.IsTimeoutDeliveryCurrentAsync(origin, token)).ShouldBeTrue();
		await harness.Timers.CancelAllTimeoutsAsync(id, token);
		(await harness.Receiver.IsTimeoutDeliveryCurrentAsync(origin, token)).ShouldBeFalse();
		(await harness.Receiver.ApplyAsync(original, token)).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.AlreadyApplied);
		(await harness.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).ShouldBeEmpty();
		await harness.HandleAsync(new(id, "one"), Guid.NewGuid().ToString("N"), token);
		harness.Counter.Handlers.ShouldBe(2);
		var healthy = (await harness.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 10, token)).ShouldHaveSingleItem();
		healthy.Timeout.TimeoutId.ShouldNotBe(claim.Timeout.TimeoutId);
		(await harness.Receiver.IsTimeoutDeliveryCurrentAsync(healthy.OwnedDelivery.ShouldNotBeNull(), token)).ShouldBeTrue();
	}

	[Fact]
	public async Task Recovery_RecreatedStateFencesTheOldJournalAndQueuedTimer()
	{
		var token = CancellationToken.None;
		using var harness = NewHarness(TenantDefaults.DefaultTenantId);
		var id = Guid.NewGuid().ToString();
		await harness.HandleAsync(new(id, "one"), Guid.NewGuid().ToString("N"), token);
		var original = harness.Tap.Journals.ShouldHaveSingleItem();
		var oldClaim = (await harness.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		var old = (await harness.States.LoadAsync<DurableTimeoutConformanceState>(Guid.Parse(id), token)).ShouldNotBeNull();
		old.Completed = true; old.CompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
		await harness.States.SaveAsync(old, token);
		// The purge is store-wide, so its count includes any completed state another arm left in the same table;
		// what this arm needs is that THIS state is gone.
		(await harness.States.PurgeCompletedBeforeAsync(DateTimeOffset.UtcNow, token)).ShouldBeGreaterThanOrEqualTo(1);
		(await harness.States.LoadAsync<DurableTimeoutConformanceState>(Guid.Parse(id), token)).ShouldBeNull();
		await harness.HandleAsync(new(id, "cancel-all-schedule"), Guid.NewGuid().ToString("N"), token);
		var recreated = (await harness.States.LoadAsync<DurableTimeoutConformanceState>(Guid.Parse(id), token)).ShouldNotBeNull();
		recreated.TimerRecoveryIncarnationId.ShouldNotBe(old.TimerRecoveryIncarnationId);
		(await harness.Receiver.ApplyAsync(original, token)).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Superseded);
		(await harness.Receiver.IsTimeoutDeliveryCurrentAsync(oldClaim.OwnedDelivery.ShouldNotBeNull(), token)).ShouldBeFalse();
		(await harness.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).ShouldHaveSingleItem().TimeoutId.ShouldBe(recreated.Ids[0]);
	}

	[Fact]
	public async Task Recovery_TheSameSagaInTwoTenantsKeepsCancellationAndAuthoritySeparate()
	{
		var token = CancellationToken.None;
		using var a = NewHarness("tenant-a"); using var b = NewHarness("tenant-b");
		var id = Guid.NewGuid().ToString();
		await a.HandleAsync(new(id, "one"), Guid.NewGuid().ToString("N"), token);
		await b.HandleAsync(new(id, "one"), Guid.NewGuid().ToString("N"), token);
		await a.Timers.CancelAllTimeoutsAsync(id, token);
		(await b.Timers.GetDueTimeoutsAsync(DateTimeOffset.MaxValue, token)).ShouldHaveSingleItem().TenantId.ShouldBe("tenant-b");
		var claim = (await b.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		(await b.Receiver.IsTimeoutDeliveryCurrentAsync(claim.OwnedDelivery.ShouldNotBeNull(), token)).ShouldBeTrue();
		await Should.ThrowAsync<InvalidOperationException>(async () => await a.Receiver.IsTimeoutDeliveryCurrentAsync(claim.OwnedDelivery.ShouldNotBeNull(), token));
	}

	[Fact]
	public async Task Recovery_ConcurrentFirstObserversEstablishOneRetainedDomain()
	{
		using var first = NewHarness(TenantDefaults.DefaultTenantId); using var second = NewHarness(TenantDefaults.DefaultTenantId);
		var domain = new SagaTimerRecoveryDomain(TenantDefaults.DefaultTenantId, Guid.NewGuid());
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		async Task<SagaTimerRecoveryFence> Observe(ISagaTimerRecoveryStore receiver)
		{
			await release.Task;
			return await receiver.ObserveFenceAsync(domain, CancellationToken.None);
		}
		var a = Observe(first.Receiver); var b = Observe(second.Receiver);
		release.SetResult();
		var fences = await Task.WhenAll(a, b);
		fences[0].Token.ShouldBe(fences[1].Token, "two first observers must agree on one retained receiver domain");
		fences[0].IncarnationId.ShouldBe(Guid.Empty);
		fences[0].Sequence.ShouldBe(0); fences[1].Sequence.ShouldBe(0);
		(await first.Receiver.ObserveFenceAsync(domain, CancellationToken.None)).Token.ShouldBe(fences[0].Token);
	}

	// ------------------------------------------------------------------ helpers

	private static async Task<ClaimedSagaTimeout> WaitForReclaimAsync(ISagaTimeoutStore store)
	{
		using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		while (true)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(100), budget.Token).ConfigureAwait(false); // delay-ok: waits for a real lease on the store clock
			if ((await store.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, budget.Token).ConfigureAwait(false)).SingleOrDefault() is { } next)
			{ return next; }
		}
	}

	private static ISagaTimeoutFailureStore Facet(ISagaTimeoutStore store) =>
		store.GetService(typeof(ISagaTimeoutFailureStore)) as ISagaTimeoutFailureStore
		?? throw new InvalidOperationException("The provider's timeout store lost its hold capability.");

	private static SagaTimeout DueTimeout() => new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "Saga", "Timeout", [4, 5, 6],
		DateTimeOffset.UtcNow.AddMinutes(-1).ToOffset(TimeSpan.FromHours(3)), DateTimeOffset.UtcNow.AddMinutes(-2));

	private static SagaTimeout FailureTimeout(string? id = null) => new(id ?? Guid.NewGuid().ToString("N"), "manual-failure", "Saga", "Timeout", [1, 2, 3],
		DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

	private static SagaTimeoutHoldReceipt RequireHeld(SagaTimeoutHoldAttempt attempt)
	{
		attempt.Outcome.ShouldBe(SagaTimeoutHoldOutcome.Held);
		return attempt.Receipt.ShouldNotBeNull();
	}

}

/// <summary>Saga state used by the durable timeout kit's recovery arms; public so every provider's serializer can round-trip it.</summary>
public sealed class DurableTimeoutConformanceState : SagaState
{
	/// <summary>Gets or sets the timeout identifiers the saga requested, in order.</summary>
	public List<string> Ids { get; set; } = [];
}
