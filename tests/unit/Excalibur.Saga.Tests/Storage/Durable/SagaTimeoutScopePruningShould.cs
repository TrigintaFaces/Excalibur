// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.Storage.Durable;

namespace Excalibur.Saga.Tests.Storage.Durable;

/// <summary>
/// The scope document drops receiver authority the recovery fence dominates, and only that: every
/// delivery-current answer after pruning is the answer the unpruned document gave, so a cancelled timer is
/// never reported current and a retired timer still queued for its handler is never reported obsolete.
/// The full state space of the rule is checked by <c>spec/tla/SagaTimeoutScopePruning.tla</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Saga")]
public sealed class SagaTimeoutScopePruningShould
{
	private const string Tenant = "tenant";
	private const string StateType = "State";
	private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
	private readonly SagaTimeoutScopeEngine _engine = new("test", TimeSpan.FromMinutes(2));
	private readonly Guid _sagaId = Guid.NewGuid();
	private readonly SagaTimeoutScopeDocument _scope;

	public SagaTimeoutScopePruningShould() => _scope = SagaTimeoutScopeEngine.NewScope(Tenant, _sagaId.ToString("D"));

	private SagaTimeoutRecoveryDocument Recovery => _scope.Recovery!;

	[Fact]
	public void DropACancelledTimersAuthorityOnceALaterBatchApplies_AndStillReportItObsolete()
	{
		var incarnation = Guid.NewGuid();
		Apply(incarnation, 1, Schedule("t1"));
		_engine.Cancel(_scope, "t1");
		Apply(incarnation, 2, Schedule("t2"));

		Recovery.Known.ShouldNotContainKey("t1", "a cancelled timer from an earlier batch is dominated by the fence");
		Recovery.Cancellations.ShouldNotContainKey("t1", "its cancellation is below the floor and nothing retained depends on it");
		SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, Delivery("t1", incarnation, 1)).ShouldBeFalse(
			"a pruned cancelled timer must keep answering obsolete, never current and never 'authority missing'");
		SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, Delivery("t2", incarnation, 2)).ShouldBeTrue();
	}

	[Fact]
	public void KeepARetiredTimersAuthority_BecauseItsQueuedDeliveryIsStillCurrent()
	{
		var incarnation = Guid.NewGuid();
		Apply(incarnation, 1, Schedule("t1"));
		var claim = _engine.Claim(_scope, Now, Now, 1).ShouldHaveSingleItem();
		SagaTimeoutScopeEngine.Retire(_scope, claim).ShouldBeTrue();
		Apply(incarnation, 2, Schedule("t2"));

		Recovery.Known.ShouldContainKey("t1", "queue acceptance is not cancellation: a later handler still validates this delivery");
		SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, claim.OwnedDelivery!).ShouldBeTrue();
	}

	[Fact]
	public void KeepAPendingTimersAuthority_AndTheCancellationsAboveTheFloor()
	{
		var incarnation = Guid.NewGuid();
		Apply(incarnation, 1, Schedule("t1"));
		Apply(incarnation, 2, Schedule("t2"));
		_engine.Cancel(_scope, "t2");

		Recovery.Known.ShouldContainKey("t1", "a timer with a row is referenced by a live claim");
		Recovery.Known.ShouldContainKey("t2", "the current batch is never pruned");
		Recovery.Cancellations.ShouldContainKey("t2");
		SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, Delivery("t1", incarnation, 1)).ShouldBeTrue();
		SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, Delivery("t2", incarnation, 2)).ShouldBeFalse();
	}

	[Fact]
	public void StillRefuseAnUnknownIdentityOutsideThePrunedBatches()
	{
		var incarnation = Guid.NewGuid();
		Apply(incarnation, 1, Schedule("t1"));
		_engine.Cancel(_scope, "t1");
		Apply(incarnation, 2, Schedule("t2"));
		Recovery.PrunedThrough.ShouldBe(1);

		Should.Throw<InvalidOperationException>(() => SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, Delivery("never", incarnation, 2)),
			"an identity the receiver never pruned is missing authority, which is an error and not an obsolete delivery");
	}

	[Fact]
	public void RefuseAJournalThatObservedTheReceiverBeforeTheBatchItFollows_AndAdmitOneThatDidNot()
	{
		var incarnation = Guid.NewGuid();
		Apply(incarnation, 1, Schedule("t1"));
		_engine.Cancel(_scope, "t1");
		Apply(incarnation, 2, Schedule("t2"));
		var floor = Recovery.ObservedRevision;

		Should.Throw<InvalidDataException>(() => Apply(incarnation, 3, Schedule("t3"), observedRevision: floor - 1));
		Apply(incarnation, 3, Schedule("t3"), observedRevision: floor).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Applied);
	}

	[Fact]
	public void RetainOnlyTheTokensTheReplacedIncarnationCanPresent_AndTheSupersededIncarnationsAnswer()
	{
		var first = Guid.NewGuid();
		var openingJournal = Journal(first, 1, Schedule("a"), Recovery.Revision);
		_engine.Apply(_scope, openingJournal, Tenant, out _).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Applied);
		var firstToken = Recovery.Token;
		var firstJournal = Journal(first, 2, Schedule("late"), Recovery.Revision);
		var claim = _engine.Claim(_scope, Now, Now, 1).ShouldHaveSingleItem();
		SagaTimeoutScopeEngine.Retire(_scope, claim).ShouldBeTrue();

		var second = Guid.NewGuid();
		Apply(second, 1, Schedule("b"));
		Recovery.Known.ShouldNotContainKey("a", "a superseded incarnation's timer with no row is dominated by the new fence");
		SagaTimeoutScopeEngine.IsDeliveryCurrent(_scope, claim.OwnedDelivery!).ShouldBeFalse(
			"a delivery of the incarnation the fence replaced is positively superseded");
		_engine.Apply(_scope, firstJournal, Tenant, out _).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Superseded,
			"the replaced incarnation's token is retained, so its stale journal is told it is superseded");
		_engine.Apply(_scope, openingJournal, Tenant, out _).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Superseded,
			"the replaced incarnation's FIRST journal presents the token from before its own rotation, which is retained too");

		Apply(Guid.NewGuid(), 1, Schedule("c"));
		Recovery.RetiredTokens.Count.ShouldBe(2);
		Recovery.RetiredTokens.ShouldContain(firstToken, "a journal of the incarnation just replaced still presents it");
		_engine.Apply(_scope, firstJournal, Tenant, out _).Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Superseded);
		Should.Throw<InvalidOperationException>(() => _engine.Apply(_scope, openingJournal, Tenant, out _),
			"a token no journal of the last replaced incarnation can present is no longer retained; it is refused, never applied");
	}

	private SagaTimerRecoveryApplyResult Apply(Guid incarnation, long sequence, SagaTimerIntent intent, long? observedRevision = null)
	{
		var journal = Journal(incarnation, sequence, intent, observedRevision ?? Recovery.Revision);
		var result = _engine.Apply(_scope, journal, Tenant, out _);
		result.Outcome.ShouldBe(SagaTimerRecoveryApplyOutcome.Applied);
		return result;
	}

	private SagaTimerRecoveryJournal Journal(Guid incarnation, long sequence, SagaTimerIntent intent, long observedRevision) =>
		new(new SagaScopeIdentity(Tenant, StateType, _sagaId), incarnation, sequence, Guid.NewGuid(), Recovery.Token,
			observedRevision, 1, SagaTimerRecoveryCodec.Encode([intent]));

	private SagaTimerIntent Schedule(string id) => new(SagaTimerAction.Schedule, id,
		new SagaTimeout(id, _sagaId.ToString("D"), "Saga", "Timeout", [1], Now.AddMinutes(-1), Now.AddMinutes(-2)));

	private SagaTimeoutDeliveryIdentity Delivery(string id, Guid incarnation, long generation) =>
		new(new SagaScopeIdentity(Tenant, StateType, _sagaId), id, incarnation, generation);
}
