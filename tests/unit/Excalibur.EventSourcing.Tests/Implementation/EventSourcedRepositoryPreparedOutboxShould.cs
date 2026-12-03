// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Implementation;
using Microsoft.Extensions.Options;
using Aggregate = Excalibur.EventSourcing.Tests.Implementation.EventSourcedRepositoryErasedRepublicationShould.ErasureOutboxAggregate;

namespace Excalibur.EventSourcing.Tests.Implementation;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Transaction")]
public sealed class EventSourcedRepositoryPreparedOutboxShould
{
    [Fact]
    public async Task PrepareTheEntireBatchBeforeAppendingAnything()
    {
        var harness = new Harness();
        harness.OnPrepare = message => { if (message.Id == "two") { throw new FormatException("Unencodable second message"); } };
        var aggregate = NewAggregate();
        await Should.ThrowAsync<FormatException>(() => harness.Repository.SaveAsync(aggregate, CancellationToken.None));
        harness.Appends.ShouldBe(0);
        harness.Handles.ShouldAllBe(handle => handle.Calls == 0);
        aggregate.GetUncommittedEvents().Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RefuseMissingCapabilityOrProvenanceBeforeAppend(bool capability, bool tenant)
    {
        var harness = new Harness(capability, tenant);
        var refusal = await Should.ThrowAsync<InvalidOperationException>(() => harness.Repository.SaveAsync(NewAggregate(), CancellationToken.None));
        harness.Appends.ShouldBe(0);
        harness.Handles.ShouldBeEmpty();
        if (!capability)
        {
            // The refusal has to be actionable: it names the capability the store lacks and says nothing was saved.
            refusal.Message.ShouldContain(nameof(IOutboxPreparer));
            refusal.Message.ShouldContain("Nothing was saved");
        }
    }

    [Fact]
    public async Task RetainAcceptedPrefixAndOriginalSessionTokenAcrossPartialRecoveryAfterExpiry()
    {
        var harness = new Harness();
        harness.Outcome = handle => handle.MessageId == "one" ? OutboxStageResult.Staged : OutboxStageResult.Unknown;
        var aggregate = NewAggregate();
        await Should.ThrowAsync<InvalidOperationException>(() => harness.Repository.SaveAsync(aggregate, CancellationToken.None));
        harness.Appends.ShouldBe(1);
        aggregate.GetUncommittedEvents().Count.ShouldBe(2);
        harness.Clock.Now += TimeSpan.FromDays(2);
        harness.Outcome = handle => handle.MessageId == "one" ? OutboxStageResult.AdmissionExpired : OutboxStageResult.AlreadyStaged;
        var result = await harness.Repository.SaveAsync(aggregate, CancellationToken.None);
        result.SessionToken.ShouldBe(42);
        harness.Appends.ShouldBe(1);
        harness.Handles.Count.ShouldBe(2);
        harness.Handles[0].Calls.ShouldBe(1);
        harness.Handles[1].Calls.ShouldBe(2);
        aggregate.GetUncommittedEvents().ShouldBeEmpty();
    }

    [Fact]
    public async Task NeverUseAppendToReconcileAnUnknownOperationAfterItsAdmissionDeadline()
    {
        var harness = new Harness();
        harness.AppendResult = AppendResult.CreateUnknown("Commit acknowledgement lost");
        var aggregate = NewAggregate();
        await Should.ThrowAsync<AppendOutcomeUnknownException>(() => harness.Repository.SaveAsync(aggregate, CancellationToken.None));
        harness.Clock.Now += TimeSpan.FromDays(2);
        harness.AppendResult = AppendResult.CreateSuccess(2, 41, 42);
        await Should.ThrowAsync<AppendOutcomeUnknownException>(() => harness.Repository.SaveAsync(aggregate, CancellationToken.None));
        harness.Appends.ShouldBe(1);
        harness.Clock.Now -= TimeSpan.FromDays(3);
        await Should.ThrowAsync<AppendOutcomeUnknownException>(() => harness.Repository.SaveAsync(aggregate, CancellationToken.None));
        harness.Appends.ShouldBe(1, "An observed expiry refusal must survive a backward repository clock jump.");
        harness.Handles.Count.ShouldBe(2);
        harness.Handles.ShouldAllBe(handle => handle.Calls == 0);
        var replacement = new Aggregate("stream");
        replacement.DoWork("replacement", "different");
        await Should.ThrowAsync<InvalidOperationException>(() => harness.Repository.SaveAsync(replacement, CancellationToken.None));
        harness.Appends.ShouldBe(1);
    }

    [Fact]
    public async Task RefuseAnAdmissionWindowConsumedByPreparationBeforeAppend()
    {
        var harness = new Harness();
        harness.OnPrepare = _ => harness.Clock.Now += TimeSpan.FromDays(2);
        await Should.ThrowAsync<InvalidOperationException>(() => harness.Repository.SaveAsync(NewAggregate(), CancellationToken.None));
        harness.Appends.ShouldBe(0);
        harness.Handles.ShouldAllBe(handle => handle.Calls == 0);
    }

    [Theory]
    [InlineData(OutboxStageResult.Unknown)]
    [InlineData(OutboxStageResult.Conflict)]
    [InlineData(OutboxStageResult.AdmissionExpired)]
    public async Task RetainPendingEventsForEveryUnacceptedOutcome(OutboxStageResult outcome)
    {
        var harness = new Harness { Outcome = _ => outcome };
        var aggregate = NewAggregate();
        await Should.ThrowAsync<InvalidOperationException>(() => harness.Repository.SaveAsync(aggregate, CancellationToken.None));
        aggregate.GetUncommittedEvents().Count.ShouldBe(2);
        harness.Outcome = _ => OutboxStageResult.AlreadyStaged;
        (await harness.Repository.SaveAsync(aggregate, CancellationToken.None)).SessionToken.ShouldBe(42);
        harness.Appends.ShouldBe(1);
        harness.Handles.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CaptureTenantBeforeCapabilityDiscoveryCanChangeIt()
    {
        var tenant = "tenant-a";
        var context = A.Fake<ITenantContext>();
        A.CallTo(() => context.TenantId).ReturnsLazily(() => tenant);
        var store = A.Fake<IEventStore>();
        var outbox = A.Fake<IOutboxStore>();
        A.CallTo(() => outbox.GetService(typeof(IOutboxPreparer))).ReturnsLazily(() =>
        {
            tenant = "tenant-b";
            return A.Fake<IOutboxPreparer>();
        });
        var repository = new EventSourcedRepository<Aggregate>(store, A.Fake<IEventSerializer>(), id => new Aggregate(id),
            Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
            outboxStore: outbox, outboxPayloadSerializer: A.Fake<IPayloadSerializer>(), tenantContext: context);
        await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(NewAggregate(), CancellationToken.None));
        A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("id")]
    [InlineData("tenant")]
    [InlineData("deadline")]
    public async Task RejectDifferentPreparedIdentityBeforeAppend(string changed)
    {
        var harness = new Harness();
        harness.OnPrepare = message =>
        {
            if (changed == "id") { message.Id = "different"; }
            if (changed == "tenant") { message.TenantId = "different"; }
        };
        if (changed == "deadline") { harness.DeadlineAdjustment = TimeSpan.FromTicks(1); }
        await Should.ThrowAsync<InvalidOperationException>(() => harness.Repository.SaveAsync(NewAggregate(), CancellationToken.None));
        harness.Appends.ShouldBe(0);
        harness.Handles.ShouldAllBe(handle => handle.Calls == 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RefuseNonpositiveAdmissionWindows(int seconds)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new EventSourcedRepository<Aggregate>(
            A.Fake<IEventStore>(), A.Fake<IEventSerializer>(), id => new Aggregate(id),
            Options.Create(new EventSourcedRepositoryOptions { OutboxAdmissionWindow = TimeSpan.FromSeconds(seconds) }), tenantContext: TestTenantContext.SingleTenantDefault));
    }

    private static Aggregate NewAggregate()
    {
        var aggregate = new Aggregate("stream");
        aggregate.DoWork("first", "one");
        aggregate.DoWork("second", "two");
        return aggregate;
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handle(string id, string? tenant, DateTimeOffset deadline, Harness owner) : IPreparedOutboxStage
    {
        public string MessageId { get; } = id;
        public string? TenantId { get; } = tenant;
        public DateTimeOffset AdmissionExpiresAt { get; } = deadline;
        internal int Calls { get; private set; }
        public byte[] GetCanonicalWireBytes() => [1];
        public ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromResult(owner.Outcome(this));
        }
    }

    private sealed class Harness
    {
        internal Clock Clock { get; } = new();
        internal int Appends { get; private set; }
        internal List<Handle> Handles { get; } = [];
        internal Action<OutboundMessage>? OnPrepare { get; set; }
        internal TimeSpan DeadlineAdjustment { get; set; }
        internal Func<Handle, OutboxStageResult> Outcome { get; set; } = _ => OutboxStageResult.Staged;
        internal AppendResult AppendResult { get; set; } = AppendResult.CreateSuccess(2, 41, 42);
        internal EventSourcedRepository<Aggregate> Repository { get; }

        internal Harness(bool capability = true, bool tenant = true)
        {
            var store = A.Fake<IEventStore>();
            A.CallTo(() => store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
                .ReturnsLazily(() => { Appends++; return ValueTask.FromResult(AppendResult); });
            var outbox = A.Fake<IOutboxStore>();
            A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
                .Throws(new InvalidOperationException("Mutable staging must never be used by recovery."));
            if (capability)
            {
                var preparer = A.Fake<IOutboxPreparer>();
                A.CallTo(() => outbox.GetService(typeof(IOutboxPreparer))).Returns(preparer);
                A.CallTo(() => preparer.PrepareMessageAsync(A<OutboundMessage>._, A<DateTimeOffset>._, A<CancellationToken>._))
                    .ReturnsLazily((OutboundMessage message, DateTimeOffset deadline, CancellationToken _) =>
                    {
                        OnPrepare?.Invoke(message);
                        var handle = new Handle(message.Id, message.TenantId, deadline + DeadlineAdjustment, this);
                        Handles.Add(handle);
                        return ValueTask.FromResult<IPreparedOutboxStage>(handle);
                    });
            }
            Repository = new(store, A.Fake<IEventSerializer>(), id => new Aggregate(id),
                Options.Create(new EventSourcedRepositoryOptions { OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent }),
                outboxStore: outbox, outboxPayloadSerializer: A.Fake<IPayloadSerializer>(), timeProvider: Clock,
                tenantContext: tenant ? TestTenantContext.SingleTenantDefault : null);
        }
    }
}
