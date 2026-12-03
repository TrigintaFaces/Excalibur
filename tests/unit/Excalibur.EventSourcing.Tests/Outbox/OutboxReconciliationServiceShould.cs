// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Outbox;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Outbox;

/// <summary>
/// The outbox reconciler stages integration messages an append committed and a save never staged.
/// </summary>
/// <remarks>
/// <para>
/// Each arm below binds one property of <c>spec/tla/OutboxAppendStageReconcile.tla</c>, and the
/// mutation that reddens it is named in the arm. These are not stylistic choices: the model's holding
/// arm fails if any of them is dropped, and the checkpoint property was found as a DEFECT in the first
/// draft of this design rather than chosen.
/// </para>
/// <para>
/// MEASURED SCOPE. These arms drive one page through fakes. They establish what the reconciler DOES
/// with each store answer -- which positions it advances to, and which deadline it presents. They do
/// NOT establish that a real outbox store returns those answers for those inputs; that is the store's
/// own conformance, covered against real SQL Server elsewhere. Nor do they exercise the roster binding
/// or lease renewal.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxReconciliationServiceShould
{
	private static readonly Guid Binding = Guid.NewGuid();
	private const string Subscription = "outbox-reconciler";
	private const string Key = "owed-integration-messages";

	[MessageName("Test.Recon.Owed")]
	internal sealed record OwedEvent : DomainEvent, IIntegrationEvent;

	[MessageName("Test.Recon.Internal")]
	internal sealed record InternalOnlyEvent : DomainEvent;

	[MessageName("ReconAggregate")]
	internal sealed class ReconAggregate : AggregateRoot
	{
		public ReconAggregate() { }
		public ReconAggregate(string id) : base(id) { }
		protected override bool ApplyEventInternal(IDomainEvent @event) => true;
	}

	/// <summary>
	/// A Conflict answer is ACCEPTED, so the checkpoint passes the event rather than halting on it.
	/// </summary>
	/// <remarks>
	/// The receipt and the message row are inserted in ONE conditional write, so a receipt existing
	/// means this message was accepted. Treating Conflict as a failure would halt the reconciler
	/// permanently on a message that is already staged -- and because it never advances, it would never
	/// reach the genuinely owed messages behind it.
	/// MUTANT: drop Conflict from the accept set in StageIfOwedAsync. The advance below stops happening.
	/// </remarks>
	[Fact]
	public async Task TreatAConflictAsAcceptedAndPassTheEvent()
	{
		var harness = new Harness();
		harness.Page(1, new OwedEvent());
		harness.StageReturns(OutboxStageResult.Conflict);

		var progressed = await harness.Service.ReconcileOnePageAsync(Binding, CancellationToken.None);

		progressed.ShouldBeTrue("a Conflict is an accepted submission, so the pass made progress");
		harness.AdvancedTo.ShouldBe(1L, "the checkpoint must pass an event whose message is already staged");
	}

	/// <summary>
	/// The checkpoint advances to the last ACCEPTED event and stops at the first refusal.
	/// </summary>
	/// <remarks>
	/// THE MODEL FOUND THIS AS A DEFECT, not as a preference. Advancing past a refused event drops the
	/// obligation silently -- the one outcome this service exists to prevent. The inverse, having no
	/// checkpoint at all, lets receipt cleanup delete the receipt and the reconciler then restages,
	/// producing TWO message rows for one event.
	/// MUTANT: treat AdmissionExpired as accepted. The advance becomes 3 and this arm reddens.
	/// </remarks>
	[Fact]
	public async Task AdvanceOnlyToTheLastAcceptedEventWhenOneIsRefused()
	{
		var harness = new Harness();
		harness.Page(1, new OwedEvent());
		harness.AddToPage(2, new OwedEvent());
		harness.AddToPage(3, new OwedEvent());
		harness.StageReturnsInOrder(
			OutboxStageResult.Staged,
			OutboxStageResult.Staged,
			OutboxStageResult.AdmissionExpired);

		_ = await harness.Service.ReconcileOnePageAsync(Binding, CancellationToken.None);

		harness.AdvancedTo.ShouldBe(2L,
			"the checkpoint must stop below the refused event so its obligation is retried, never above it");
	}

	/// <summary>
	/// The admission deadline comes from the reconciler's own clock, never from the event.
	/// </summary>
	/// <remarks>
	/// An event-derived deadline can already be expired by the time the reconciler reaches the event,
	/// and then every retry recomputes the same expired value and is refused forever -- the model's
	/// _O_StaleDeadline arm violates liveness for exactly this. A fresh deadline is always admissible.
	/// MUTANT: pass the event's OccurredAt plus the window instead of the clock's. The assertion below
	/// then sees a deadline far in the past.
	/// </remarks>
	[Fact]
	public async Task PresentADeadlineFromItsOwnClockRatherThanFromTheEvent()
	{
		var harness = new Harness();
		var stale = new OwedEvent { OccurredAt = harness.Now.AddDays(-30) };
		harness.Page(1, stale);
		harness.StageReturns(OutboxStageResult.Staged);

		_ = await harness.Service.ReconcileOnePageAsync(Binding, CancellationToken.None);

		// Non-null first: a null deadline means nothing was ever prepared, which would make the
		// comparison below pass over a reconciler that staged nothing at all.
		var presented = harness.PresentedDeadline.ShouldNotBeNull("the event owes a message, so a submission must have been prepared");
		presented.ShouldBe(harness.Now + harness.Window,
			"the deadline must be the reconciler's clock plus its window, so the submission is admissible");
		presented.ShouldBeGreaterThan(harness.Now,
			"a deadline at or below the clock is refused as expired, permanently");
	}

	/// <summary>
	/// An event that owes nothing is passed, so the reconciler does not stall on it.
	/// </summary>
	/// <remarks>
	/// LIVENESS. Every arm above is satisfied by a reconciler that refuses to advance at all, and a
	/// reconciler stuck on the first non-integration event in the stream never reaches any owed message
	/// behind it -- which is indistinguishable, from the outside, from having no reconciler.
	/// </remarks>
	[Fact]
	public async Task PassAnEventThatOwesNothingAndStageNothingForIt()
	{
		var harness = new Harness();
		harness.Page(1, new InternalOnlyEvent());
		harness.AddToPage(2, new OwedEvent());
		harness.StageReturns(OutboxStageResult.Staged);

		_ = await harness.Service.ReconcileOnePageAsync(Binding, CancellationToken.None);

		harness.StageCalls.ShouldBe(1, "only the integration event owes a message");
		harness.AdvancedTo.ShouldBe(2L, "the non-integration event must not hold the checkpoint");
	}

	private sealed class Harness
	{
		private readonly List<PositionedEvent> _page = [];
		private readonly Queue<OutboxStageResult> _results = new();
		private OutboxStageResult _fixed = OutboxStageResult.Staged;

		internal DateTimeOffset Now { get; } = DateTimeOffset.Parse("2026-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
		internal TimeSpan Window { get; } = TimeSpan.FromHours(1);
		internal long? AdvancedTo { get; private set; }
		internal DateTimeOffset? PresentedDeadline { get; private set; }
		internal int StageCalls { get; private set; }
		internal OutboxReconciliationService Service { get; }

		// Keyed by declared event name so a multi-event page resolves each position to its own event.
		// WITHOUT THIS THE ARMS WOULD BE VACUOUS: StoredEventResolver.Resolve calls ResolveType then
		// DeserializeEvent, and a bare fake returns null -- every event would then look like one that
		// owes nothing, the checkpoint would advance for that reason, and three of the four arms would
		// pass while never reaching the staging path they exist to measure.
		private readonly Dictionary<string, IDomainEvent> _byName = new(StringComparer.Ordinal);

		internal Harness()
		{
			var clock = A.Fake<TimeProvider>();
			_ = A.CallTo(() => clock.GetUtcNow()).Returns(Now);

			var eventSerializer = A.Fake<IEventSerializer>();
			_ = A.CallTo(() => eventSerializer.ResolveType(A<string>._))
				.ReturnsLazily(call => _byName[(string)call.Arguments[0]!].GetType());
			_ = A.CallTo(() => eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._))
				.ReturnsLazily(call => _byName.Values.First(e => e.GetType() == (Type)call.Arguments[1]!));

			var query = A.Fake<IGlobalStreamQuery>();
			_ = A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
				.ReturnsLazily(() => new ValueTask<IReadOnlyList<PositionedEvent>>(_page));

			var checkpoints = A.Fake<ISubscriptionCheckpointStore>();
			_ = A.CallTo(() => checkpoints.GetCheckpointAsync(Subscription, Key, A<CancellationToken>._))
				.Returns(Task.FromResult<long?>(0L));
			_ = A.CallTo(() => checkpoints.AdvanceCheckpointAsync(
					Subscription, Key, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
				.ReturnsLazily(call =>
				{
					AdvancedTo = (long)call.Arguments[4]!;
					return Task.FromResult(CheckpointAdvanceOutcome.Advanced);
				});

			var prepared = A.Fake<IPreparedOutboxStage>();
			_ = A.CallTo(() => prepared.StageAsync(A<CancellationToken>._))
				.ReturnsLazily(() =>
				{
					StageCalls++;
					return new ValueTask<OutboxStageResult>(_results.Count > 0 ? _results.Dequeue() : _fixed);
				});

			var preparer = A.Fake<IOutboxPreparer>();
			_ = A.CallTo(() => preparer.PrepareMessageAsync(A<OutboundMessage>._, A<DateTimeOffset>._, A<CancellationToken>._))
				.ReturnsLazily(call =>
				{
					PresentedDeadline = (DateTimeOffset)call.Arguments[1]!;
					return new ValueTask<IPreparedOutboxStage>(prepared);
				});

			// The preparer is a store CAPABILITY, not a DI service, so the fake store offers it the same
			// way a real one does. Faking the preparer directly would have tested a wiring that does not
			// exist.
			var outboxStore = A.Fake<IOutboxStore>();
			_ = A.CallTo(() => outboxStore.GetService(typeof(IOutboxPreparer))).Returns(preparer);

			Service = new OutboxReconciliationService(
				query,
				outboxStore,
				checkpoints,
				eventSerializer,
				A.Fake<Excalibur.Dispatch.Serialization.IPayloadSerializer>(),
				new ServiceCollection().BuildServiceProvider(),
				Options.Create(new OutboxReconciliationOptions { AdmissionWindow = Window }),
				clock,
				NullLogger<OutboxReconciliationService>.Instance);
		}

		internal void Page(long position, IDomainEvent @event)
		{
			_page.Clear();
			AddToPage(position, @event);
		}

		internal void AddToPage(long position, IDomainEvent @event)
		{
			_byName[MessageNameHelper.GetName(@event.GetType())] = @event;
			_page.Add(new PositionedEvent(position, StoredFor(@event, position)));
		}

		internal void StageReturns(OutboxStageResult result) => _fixed = result;

		internal void StageReturnsInOrder(params OutboxStageResult[] results)
		{
			foreach (var r in results) { _results.Enqueue(r); }
		}

		// Data must be non-empty: StoredEventPayload.Require rejects an absent payload, so an empty array
		// would make resolution fail for a reason unrelated to anything these arms are about.
		private static StoredEvent StoredFor(IDomainEvent @event, long position) =>
			new(@event.EventId, "agg-1", "ReconAggregate", MessageNameHelper.GetName(@event.GetType()),
				[1], null, position, @event.OccurredAt)
			{ GlobalPosition = position };
	}
}
