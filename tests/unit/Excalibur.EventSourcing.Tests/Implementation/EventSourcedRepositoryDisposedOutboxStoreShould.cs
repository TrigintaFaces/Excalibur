// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA1506 // Excessive class coupling -- repository wiring needs many DI collaborators by design

using Excalibur.Dispatch;

using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Implementation;

using FakeItEasy;

using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

using IEventStore = Excalibur.EventSourcing.IEventStore;
using AppendResult = Excalibur.EventSourcing.AppendResult;

namespace Excalibur.EventSourcing.Tests.Implementation;

/// <summary>
/// Outbox failures must preserve the pending aggregate operation. An exception type or
/// duplicate-looking message does not establish that the complete envelope was staged.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Repository")]
public sealed class EventSourcedRepositoryDisposedOutboxStoreShould
{
	[MessageName("Test.Es.DisposedOutboxIntegrationEvent")]
	internal sealed record OutboxIntegrationEvent : DomainEvent, IIntegrationEvent
	{
		public string Payload { get; init; } = string.Empty;
	}

	[MessageName("OutboxAggregate")]
	internal sealed class OutboxAggregate : AggregateRoot
	{
		public OutboxAggregate() { }
		public OutboxAggregate(string id) : base(id) { }

		public void DoWork(string payload)
		{
			RaiseEvent(new OutboxIntegrationEvent { Payload = payload });
		}

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			// No state mutation needed for this lock.
					return true;
		}
	}

	private static IEventStore FakeEventStoreThatAppendsSuccessfully()
	{
		var eventStore = A.Fake<IEventStore>();
		_ = A.CallTo(() => eventStore.AppendAsync(
				A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.Returns(AppendResult.CreateSuccess(1, 0, 0));
		return eventStore;
	}

	// ===== Fact 1: a disposed/faulted outbox store's exception PROPAGATES (RED pre-fix) =====

	[Fact]
	public async Task PropagateObjectDisposedExceptionFromStagingInsteadOfSwallowingIt()
	{
		// Arrange
		var aggregate = new OutboxAggregate("agg-disposed-outbox");
		aggregate.DoWork("order-placed");
		aggregate.GetUncommittedEvents().Count.ShouldBe(1, "one integration event should be uncommitted");

		var eventStore = FakeEventStoreThatAppendsSuccessfully();

		// A disposed outbox store throws ObjectDisposedException (: InvalidOperationException) from
		// StageMessageAsync — exactly what the real InMemoryOutboxStore does via ObjectDisposedException.ThrowIf.
		var outboxStore = A.Fake<IOutboxStore>();
		_ = A.CallTo(() => outboxStore.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Throws(new ObjectDisposedException(nameof(IOutboxStore)));

		var repository = new EventSourcedRepository<OutboxAggregate>(
			eventStore,
			A.Fake<IEventSerializer>(),
			id => new OutboxAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outboxStore),
			outboxPayloadSerializer: A.Fake<Excalibur.Dispatch.Serialization.IPayloadSerializer>(), tenantContext: TestTenantContext.SingleTenantDefault);

		// Act + Assert — the disposed/faulted store must surface, NOT be silently swallowed as a dup-id no-op.
		_ = await Should.ThrowAsync<ObjectDisposedException>(
			() => repository.SaveAsync(aggregate, CancellationToken.None)).ConfigureAwait(false);

		// The store was actually reached (the failure is on the staging path, not earlier).
		A.CallTo(() => outboxStore.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData("Connection factory is unavailable.")]
	[InlineData("Message with ID 'dup' already exists in the outbox.")]
	public async Task PreserveThePendingOperationWhenStagingThrowsInvalidOperation(string message)
	{
		var aggregate = new OutboxAggregate("agg-stage-failure");
		aggregate.DoWork("order-placed");
		var eventStore = FakeEventStoreThatAppendsSuccessfully();
		var failure = new InvalidOperationException(message);
		var outboxStore = A.Fake<IOutboxStore>();
		_ = A.CallTo(() => outboxStore.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Throws(failure);
		var repository = new EventSourcedRepository<OutboxAggregate>(
			eventStore,
			A.Fake<IEventSerializer>(),
			id => new OutboxAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outboxStore),
			outboxPayloadSerializer: A.Fake<Excalibur.Dispatch.Serialization.IPayloadSerializer>(),
			tenantContext: TestTenantContext.SingleTenantDefault);

		// Repeated failures, including a duplicate-looking exception, must stay visible.
		for (var attempt = 0; attempt < 2; attempt++)
		{
			(await Should.ThrowAsync<InvalidOperationException>(
				() => repository.SaveAsync(aggregate, CancellationToken.None))).ShouldBeSameAs(failure);
			aggregate.GetUncommittedEvents().Count.ShouldBe(1);
		}

		A.CallTo(() => eventStore.AppendAsync(
			A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => outboxStore.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.MustHaveHappenedTwiceExactly();
	}
}
