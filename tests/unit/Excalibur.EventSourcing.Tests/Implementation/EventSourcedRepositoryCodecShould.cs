// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Implementation;
using FakeItEasy;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;
using Aggregate = Excalibur.EventSourcing.Tests.Implementation.EventSourcedRepositoryOutboxSerializerShould.OutboxSerializerAggregate;
using RetryAggregate = Excalibur.EventSourcing.Tests.Implementation.EventSourcedRepositoryErasedRepublicationShould.ErasureOutboxAggregate;
using RetryEvent = Excalibur.EventSourcing.Tests.Implementation.EventSourcedRepositoryErasedRepublicationShould.ErasureRepublicationIntegrationEvent;

namespace Excalibur.EventSourcing.Tests.Implementation;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Serialization")]
public sealed class EventSourcedRepositoryCodecShould
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveAnUncertainReservationAcrossCancellationAndARejectedRetry(bool conflict)
	{
		var store = A.Fake<IEventStore>();
		var calls = 0;
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily(() => new ValueTask<AppendResult>(++calls switch
			{
				1 => AppendResult.CreateUnknown("Lost acknowledgement"),
				2 => conflict ? AppendResult.CreateConcurrencyConflict(-1, 0) : AppendResult.CreateFailure("This retry was rejected"),
				_ => AppendResult.CreateAlreadyCommitted(1, 10, 10),
			}));
		var codec = A.Fake<IPayloadSerializer>();
		var outbox = A.Fake<IOutboxStore>();
		var repository = CreateRecoveryRepository(store, outbox, codec);
		var original = new RetryAggregate("uncertain");
		original.DoWork("first", "event-original");
		await Should.ThrowAsync<AppendOutcomeUnknownException>(() => repository.SaveAsync(original, CancellationToken.None));
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		await Should.ThrowAsync<OperationCanceledException>(() => repository.SaveAsync(original, cancellation.Token));
		await Should.ThrowAsync<AppendOutcomeUnknownException>(() => repository.SaveAsync(original, CancellationToken.None));
		var different = new RetryAggregate("uncertain");
		different.DoWork("different", "event-different");
		await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(different, CancellationToken.None));
		calls.ShouldBe(2);
		var recovered = await repository.SaveAsync(original, CancellationToken.None);
		recovered.SessionToken.ShouldBe(10);
		calls.ShouldBe(3);
		A.CallTo(() => codec.SerializeObject(A<object>._, A<Type>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task ReserveBoundedCapacityBeforeAppendAndReuseAReleasedSlot()
	{
		var store = A.Fake<IEventStore>();
		var appends = 0;
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily(() => { Interlocked.Increment(ref appends); return new ValueTask<AppendResult>(AppendResult.CreateSuccess(1, 1, 1)); });
		var failStage = true;
		var outbox = A.Fake<IOutboxStore>();
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes(() => { if (failStage) { throw new TimeoutException("Retain capacity"); } });
		var repository = CreateRecoveryRepository(store, outbox, A.Fake<IPayloadSerializer>());
		var aggregates = Enumerable.Range(0, 1040).Select(i =>
		{
			var aggregate = new RetryAggregate("capacity-" + i);
			aggregate.DoWork("value", "event-" + i);
			return aggregate;
		}).ToArray();
		var failures = await Task.WhenAll(aggregates.Select(aggregate => Task.Run(async () =>
			await Record.ExceptionAsync(() => repository.SaveAsync(aggregate, CancellationToken.None)))));
		failures.Count(e => e is TimeoutException).ShouldBe(1024);
		failures.Count(e => e is InvalidOperationException).ShouldBe(16);
		appends.ShouldBe(1024, "capacity rejection must happen before append");
		failStage = false;
		var retained = Array.FindIndex(failures, e => e is TimeoutException);
		await repository.SaveAsync(aggregates[retained], CancellationToken.None);
		appends.ShouldBe(1024, "retained operation skips its already confirmed append");
		var refused = Array.FindIndex(failures, e => e is InvalidOperationException);
		await repository.SaveAsync(aggregates[refused], CancellationToken.None);
		appends.ShouldBe(1025, "successful recovery releases capacity");
	}

	[Theory]
	[InlineData("codec")]
	[InlineData("cancel")]
	[InlineData("rejected")]
	public async Task ReleaseANeverCommittedReservationForAnotherOperation(string failureMode)
	{
		var store = A.Fake<IEventStore>();
		var appends = 0;
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily(() => new ValueTask<AppendResult>(++appends == 1 && failureMode == "rejected"
				? AppendResult.CreateFailure("No write") : AppendResult.CreateSuccess(1, 1, 1)));
		var codec = A.Fake<IPayloadSerializer>();
		var codecCalls = 0;
		A.CallTo(() => codec.SerializeObject(A<object>._, A<Type>._))
			.ReturnsLazily(() => ++codecCalls == 1 && failureMode == "codec" ? throw new InvalidOperationException("No payload") : new byte[] { 1 });
		var repository = CreateRecoveryRepository(store, A.Fake<IOutboxStore>(), codec);
		var original = new RetryAggregate("fresh-failure");
		original.DoWork("first", "event-first");
		using var cancellation = new CancellationTokenSource();
		if (failureMode == "cancel") { cancellation.Cancel(); }
		(await Record.ExceptionAsync(() => repository.SaveAsync(original, cancellation.Token))).ShouldNotBeNull();
		var replacement = new RetryAggregate("fresh-failure");
		replacement.DoWork("replacement", "event-replacement");
		await repository.SaveAsync(replacement, CancellationToken.None);
		replacement.GetUncommittedEvents().ShouldBeEmpty();
		appends.ShouldBe(failureMode == "rejected" ? 2 : 1);
	}

	[Fact]
	public async Task QuarantineChangedIdentityUntilTheOriginalAppendIsReconciled()
	{
		var tenant = "owner";
		var context = A.Fake<ITenantContext>();
		A.CallTo(() => context.TenantId).ReturnsLazily(() => tenant);
		var appends = 0;
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				if (++appends == 1) { tenant = "changed"; }
				return new ValueTask<AppendResult>(AppendResult.CreateAlreadyCommitted(1, 7, 7));
			});
		var codec = A.Fake<IPayloadSerializer>();
		var outbox = A.Fake<IOutboxStore>();
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(), id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: codec, tenantContext: context);
		var original = new RetryAggregate("quarantine");
		original.DoWork("first", "event-first");
		await Should.ThrowAsync<AppendOutcomeUnknownException>(() => repository.SaveAsync(original, CancellationToken.None));
		tenant = "owner";
		var replacement = new RetryAggregate("quarantine");
		replacement.DoWork("replacement", "event-replacement");
		await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(replacement, CancellationToken.None));
		appends.ShouldBe(1);
		(await repository.SaveAsync(original, CancellationToken.None)).SessionToken.ShouldBe(7);
		appends.ShouldBe(2, "quarantine must revoke cached append-skip authority");
		A.CallTo(() => codec.SerializeObject(A<object>._, A<Type>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	private static EventSourcedRepository<RetryAggregate> CreateRecoveryRepository(
		IEventStore store, IOutboxStore outbox, IPayloadSerializer codec) => new(
		store, A.Fake<IEventSerializer>(), id => new RetryAggregate(id),
		Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
		outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: codec, tenantContext: TestTenantContext.SingleTenantDefault);

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task DetectAnEventIdentityMutatedByACallback(bool duringAppend)
	{
		var domainEvent = new MutableIdentityEvent { EventId = "original-id" };
		var aggregate = new MutableIdentityAggregate("mutable-event");
		aggregate.Add(domainEvent);
		var codec = A.Fake<IPayloadSerializer>();
		A.CallTo(() => codec.SerializeObject(A<object>._, A<Type>._)).ReturnsLazily(() =>
		{
			if (!duringAppend) { domainEvent.EventId = "changed-id"; }
			return new byte[] { 1, 2 };
		});
		var store = A.Fake<IEventStore>();
		var appends = 0;
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).ReturnsLazily(() =>
			{
				appends++;
				if (duringAppend) { domainEvent.EventId = "changed-id"; }
				return new ValueTask<AppendResult>(AppendResult.CreateSuccess(1, 5, 5));
			});
		var outbox = A.Fake<IOutboxStore>();
		var repository = new EventSourcedRepository<MutableIdentityAggregate>(store, A.Fake<IEventSerializer>(),
			id => new MutableIdentityAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: codec, tenantContext: TestTenantContext.SingleTenantDefault);

		var exception = await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
		(exception is AppendOutcomeUnknownException).ShouldBe(duringAppend);
		appends.ShouldBe(duringAppend ? 1 : 0);
		aggregate.GetUncommittedEvents().Count.ShouldBe(1);
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[MessageName("Tests.MutableSaveIdentity")]
	private sealed class MutableIdentityEvent : IDomainEvent, IIntegrationEvent
	{
		public string EventId { get; set; } = string.Empty;
		public string AggregateId => "mutable-event";
		public long Version => 0;
		public DateTimeOffset OccurredAt => DateTimeOffset.UnixEpoch;
		public IDictionary<string, object>? Metadata => null;
	}

	[StreamName("MutableIdentityAggregate")]
	private sealed class MutableIdentityAggregate(string id) : Excalibur.Domain.Model.AggregateRoot(id)
	{
		public void Add(IDomainEvent domainEvent) => RaiseEvent(domainEvent);
		protected override bool ApplyEventInternal(IDomainEvent domainEvent) => true;
	}

	[Fact]
	public async Task RefuseANewerOperationUntilThePendingStageCompletes()
	{
		var enteredFirstStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var releaseFirstStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var store = A.Fake<IEventStore>();
		var appends = 0;
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).ReturnsLazily(
			(string streamId, string _, IEnumerable<EventData> _, long expectedVersion, CancellationToken _) =>
			{
				expectedVersion.ShouldBe(streamId == "other-stream" ? -1 : appends == 0 ? -1 : 0);
				appends++;
				return new ValueTask<AppendResult>(AppendResult.CreateSuccess(1, appends, appends));
			});
		var outbox = A.Fake<IOutboxStore>();
		var secondAttempts = 0;
		async ValueTask StageAsync(OutboundMessage message, CancellationToken token)
		{
			if (message.Id == "event-first")
			{
				enteredFirstStage.TrySetResult();
				await releaseFirstStage.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
			}
			else if (message.Id == "event-second" && ++secondAttempts == 1)
			{
				throw new TimeoutException("The newer committed operation still needs staging.");
			}
		}

		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.ReturnsLazily((OutboundMessage message, CancellationToken token) => StageAsync(message, token));
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(),
			id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: A.Fake<IPayloadSerializer>(), tenantContext: TestTenantContext.SingleTenantDefault);
		var first = new RetryAggregate("same-stream");
		first.DoWork("A", "event-first");
		var firstSave = repository.SaveAsync(first, CancellationToken.None);
		try
		{
			await enteredFirstStage.Task.WaitAsync(TimeSpan.FromSeconds(10));
			var second = new RetryAggregate("same-stream");
			// The first append is committed while its outbox write remains suspended.
			second.DoWork("A", "event-first");
			second.MarkEventsAsCommitted();
			second.DoWork("B", "event-second");
			await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(second, CancellationToken.None));
			await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(first, CancellationToken.None));
			appends.ShouldBe(1);
			secondAttempts.ShouldBe(0);
			var other = new RetryAggregate("other-stream");
			other.DoWork("unrelated", "event-other");
			await repository.SaveAsync(other, CancellationToken.None);
			other.GetUncommittedEvents().ShouldBeEmpty();
			appends.ShouldBe(2, "unrelated streams must progress while the original is suspended");
			releaseFirstStage.TrySetResult();
			await firstSave;

			await Should.ThrowAsync<TimeoutException>(() => repository.SaveAsync(second, CancellationToken.None));
			var recovered = await repository.SaveAsync(second, CancellationToken.None);
			recovered.SessionToken.ShouldBe(3);
			appends.ShouldBe(3);
			secondAttempts.ShouldBe(2);
		}
		finally
		{
			releaseFirstStage.TrySetResult();
			await firstSave;
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ClassifyAThrowingIdentityGetterAfterCommitAsUnknown(bool cancellation)
	{
		var committed = false;
		var context = A.Fake<ITenantContext>();
		Exception failure = cancellation ? new OperationCanceledException() : new IOException("Tenant lookup failed.");
		A.CallTo(() => context.TenantId).ReturnsLazily(() => committed ? throw failure : "owner");
		var aggregate = new RetryAggregate("throwing-getter");
		aggregate.DoWork("original", "event-original");
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).ReturnsLazily(() =>
			{
				committed = true;
				return new ValueTask<AppendResult>(AppendResult.CreateSuccess(1, 5, 5));
			});
		var outbox = A.Fake<IOutboxStore>();
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(),
			id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: A.Fake<IPayloadSerializer>(), tenantContext: context);

		var exception = await Should.ThrowAsync<AppendOutcomeUnknownException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
		exception.InnerException.ShouldBeSameAs(failure);
		aggregate.GetUncommittedEvents().Count.ShouldBe(1);
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task CheckIdentityBetweenIndividualOutboxWrites()
	{
		var tenant = "owner";
		var context = A.Fake<ITenantContext>();
		A.CallTo(() => context.TenantId).ReturnsLazily(() => tenant);
		var aggregate = new RetryAggregate("between-writes");
		aggregate.DoWork("first", "event-first");
		aggregate.DoWork("second", "event-second");
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).Returns(AppendResult.CreateSuccess(2, 5, 6));
		var outbox = A.Fake<IOutboxStore>();
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes(() => tenant = "different-owner");
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(),
			id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: A.Fake<IPayloadSerializer>(), tenantContext: context);

		await Should.ThrowAsync<AppendOutcomeUnknownException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		aggregate.GetUncommittedEvents().Count.ShouldBe(2);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task RefuseEffectsWhenTheCapturedOperationChanges(bool duringAppend, bool changeTenant)
	{
		var tenant = "owner";
		var context = A.Fake<ITenantContext>();
		A.CallTo(() => context.TenantId).ReturnsLazily(() => tenant);
		var aggregate = new RetryAggregate("identity-change");
		aggregate.DoWork("original", "event-original");
		void ChangeIdentity()
		{
			if (changeTenant)
			{
				tenant = "different-owner";
			}
			else
			{
				aggregate.DoWork("added-during-save", "event-extra");
			}
		}

		var codec = A.Fake<IPayloadSerializer>();
		A.CallTo(() => codec.SerializeObject(A<object>._, A<Type>._)).ReturnsLazily(() =>
		{
			if (!duringAppend) { ChangeIdentity(); }
			return new byte[] { 1, 2 };
		});
		var store = A.Fake<IEventStore>();
		var appends = 0;
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).ReturnsLazily(() =>
			{
				appends++;
				if (duringAppend) { ChangeIdentity(); }
				return new ValueTask<AppendResult>(AppendResult.CreateSuccess(1, 5, 5));
			});
		var outbox = A.Fake<IOutboxStore>();
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(),
			id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: codec, tenantContext: context);

		if (duringAppend)
		{
			await Should.ThrowAsync<AppendOutcomeUnknownException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
		}
		else
		{
			var exception = await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
			exception.ShouldNotBeOfType<AppendOutcomeUnknownException>();
		}

		appends.ShouldBe(duringAppend ? 1 : 0);
		aggregate.GetUncommittedEvents().Count.ShouldBe(changeTenant ? 1 : 2);
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Theory]
	[InlineData("tenant-a", "tenant-b")]
	[InlineData("T", "t")]
	[InlineData("__untenanted__", "__Untenanted__")]
	public async Task KeepIdenticalPendingOperationsSeparateAcrossTenantScopes(string firstTenant, string secondTenant)
	{
		var activeTenant = firstTenant;
		var context = A.Fake<ITenantContext>();
		A.CallTo(() => context.TenantId).ReturnsLazily(() => activeTenant);
		var codec = A.Fake<IPayloadSerializer>();
		A.CallTo(() => codec.SerializeObject(A<object>._, typeof(RetryEvent)))
			.ReturnsLazily((object value, Type _) => System.Text.Encoding.UTF8.GetBytes(((RetryEvent)value).Payload));
		var store = A.Fake<IEventStore>();
		var appends = new List<string>();
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				appends.Add(activeTenant);
				return new ValueTask<AppendResult>(AppendResult.CreateSuccess(1, appends.Count, appends.Count));
			});
		var outbox = A.Fake<IOutboxStore>();
		var staged = new List<string>();
		var attempts = 0;
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes((OutboundMessage message, CancellationToken _) =>
			{
				if (++attempts == 1)
				{
					throw new TimeoutException("Keep tenant A's committed operation pending.");
				}

				staged.Add(System.Text.Encoding.UTF8.GetString(message.Payload));
			});
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(),
			id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox, tenantPartitioned: true), outboxPayloadSerializer: codec, tenantContext: context);
		var first = new RetryAggregate("same-stream");
		first.DoWork("A", "same-event-id");
		await Should.ThrowAsync<TimeoutException>(() => repository.SaveAsync(first, CancellationToken.None));

		activeTenant = secondTenant;
		var second = new RetryAggregate("same-stream");
		second.DoWork("B", "same-event-id");
		var secondResult = await repository.SaveAsync(second, CancellationToken.None);
		secondResult.SessionToken.ShouldBe(2);
		staged.Count.ShouldBe(1);
		staged[0].ShouldBe("B");

		activeTenant = firstTenant;
		var recovered = await repository.SaveAsync(first, CancellationToken.None);
		recovered.SessionToken.ShouldBe(1);
		staged.Count.ShouldBe(2);
		staged[0].ShouldBe("B");
		staged[1].ShouldBe("A");
		appends.ShouldBe(new[] { firstTenant, secondTenant });
	}

	[Fact]
	public async Task RefuseAppendWhenNoTenantContextWasSupplied()
	{
		// The no-context state is now a COMPILE ERROR: tenantContext is a required, non-nullable
		// constructor parameter, so an ordinary caller cannot reach this guard at all. The arm keeps
		// its value by passing null! deliberately -- a caller who defeats nullability still must not
		// get a silent untenanted append, and that is what this still proves.
var aggregate = new RetryAggregate("no-context");
		aggregate.DoWork("value", "same-event-id");
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._))
			.Returns(AppendResult.CreateSuccess(1, 4, 4)).Once()
			.Then.Returns(AppendResult.CreateConcurrencyConflict(0, 1));
		var outbox = A.Fake<IOutboxStore>();
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Throws(new TimeoutException()).Once();
		var repository = new EventSourcedRepository<RetryAggregate>(store, A.Fake<IEventSerializer>(),
			id => new RetryAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: A.Fake<IPayloadSerializer>(), tenantContext: null!);

		await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
		await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(aggregate, CancellationToken.None));
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseAllWritesWhenAnIntegrationPayloadCannotBePrepared(bool failSecondPayload)
	{
		var aggregate = new Aggregate("codec-failure");
		aggregate.DoWork("first");
		aggregate.DoWork("second");
		var store = A.Fake<IEventStore>();
		var outbox = A.Fake<IOutboxStore>();
		IPayloadSerializer? codec = null;
		var calls = 0;
		if (failSecondPayload)
		{
			codec = A.Fake<IPayloadSerializer>();
			A.CallTo(() => codec.SerializeObject(A<object>._, A<Type>._))
				.ReturnsLazily(() => ++calls == 1 ? new byte[] { 1, 2 } : throw new InvalidOperationException("Second payload failed."));
		}

		var repository = new EventSourcedRepository<Aggregate>(store, A.Fake<IEventSerializer>(),
			id => new Aggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: PreparedOutboxTestBoundary.Wrap(outbox), outboxPayloadSerializer: codec, tenantContext: TestTenantContext.SingleTenantDefault);

		await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(aggregate, CancellationToken.None));

		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
		aggregate.GetUncommittedEvents().Count.ShouldBe(2);
		calls.ShouldBe(failSecondPayload ? 2 : 0);
	}

	[Fact]
	public async Task AllowANoOpSaveWithoutAMessagingCodec()
	{
		var store = A.Fake<IEventStore>();
		var repository = new EventSourcedRepository<Aggregate>(store, A.Fake<IEventSerializer>(),
			id => new Aggregate(id),
			Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
			outboxStore: A.Fake<IOutboxStore>(), tenantContext: TestTenantContext.SingleTenantDefault);

		var result = await repository.SaveAsync(new Aggregate("no-op"), CancellationToken.None);

		result.SessionToken.ShouldBeNull();
		A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
			A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
	}
}
