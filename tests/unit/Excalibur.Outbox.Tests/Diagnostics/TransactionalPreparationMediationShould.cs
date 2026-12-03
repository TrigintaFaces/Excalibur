// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Outbox.Diagnostics;

namespace Excalibur.Outbox.Tests.Diagnostics;

[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
[Trait("Pattern", "Decorator")]
public sealed class TransactionalPreparationMediationShould
{
    [Theory]
    [InlineData(OutboxStageResult.Unknown)]
    [InlineData(OutboxStageResult.Staged)]
    [InlineData(OutboxStageResult.AlreadyStaged)]
    [InlineData(OutboxStageResult.Conflict)]
    [InlineData(OutboxStageResult.AdmissionExpired)]
    public async Task PreserveOrdinaryOutcomeWhenAMetricListenerThrows(OutboxStageResult outcome)
    {
        var inner = A.Fake<IOutboxStore>();
        var preparer = A.Fake<IOutboxPreparer>();
        var write = A.Fake<IPreparedOutboxStage>();
        var message = new OutboundMessage("type", [1, 2], "destination");
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5);
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        A.CallTo(() => inner.GetService(typeof(IOutboxPreparer))).Returns(preparer);
        A.CallTo(() => preparer.PrepareMessageAsync(message, expiry, token)).ReturnsLazily(() => ValueTask.FromResult(write));
        A.CallTo(() => write.MessageId).Returns("original");
        A.CallTo(() => write.TenantId).Returns("tenant ");
        A.CallTo(() => write.AdmissionExpiresAt).Returns(expiry);
        A.CallTo(() => write.GetCanonicalWireBytes()).ReturnsLazily(() => new byte[] { 8, 9 });
        A.CallTo(() => write.StageAsync(token)).ReturnsLazily(() => ValueTask.FromResult(outcome));
        using var decorated = new TelemetryOutboxStoreDecorator(inner);
        var mediated = await ((IOutboxPreparer)decorated.GetService(typeof(IOutboxPreparer))!)
            .PrepareMessageAsync(message, expiry, token);
        mediated.ShouldNotBeSameAs(write);
        (mediated is IPreparedTransactionalOutboxWrite).ShouldBeFalse();
        mediated.MessageId.ShouldBe("original");
        mediated.TenantId.ShouldBe("tenant ");
        mediated.AdmissionExpiresAt.ShouldBe(expiry);
        mediated.GetCanonicalWireBytes().ShouldBe(new byte[] { 8, 9 });
        using var activity = new Activity("ordinary-mediation-test").Start();
        var failures = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == TelemetryOutboxStoreDecorator.MeterName)
            {
                owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (ReferenceEquals(Activity.Current, activity))
            {
                failures++;
                throw new InvalidOperationException("consumer metric failure");
            }
        });
        listener.Start();

        (await mediated.StageAsync(token)).ShouldBe(outcome);
        failures.ShouldBe(1);
        A.CallTo(() => write.StageAsync(token)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(OutboxStageResult.Unknown, 0)]
    [InlineData(OutboxStageResult.Staged, 1)]
    [InlineData(OutboxStageResult.AlreadyStaged, 0)]
    [InlineData(OutboxStageResult.Conflict, 0)]
    [InlineData(OutboxStageResult.AdmissionExpired, 0)]
    public async Task CountOnlyNewlyStagedMessages(OutboxStageResult outcome, long expectedMessages)
    {
        var inner = A.Fake<IOutboxStore>();
        var preparer = A.Fake<IOutboxPreparer>();
        var write = A.Fake<IPreparedOutboxStage>();
        A.CallTo(() => inner.GetService(typeof(IOutboxPreparer))).Returns(preparer);
        A.CallTo(() => preparer.PrepareMessageAsync(A<OutboundMessage>._, A<DateTimeOffset>._, A<CancellationToken>._))
            .ReturnsLazily(() => ValueTask.FromResult(write));
        A.CallTo(() => write.StageAsync(CancellationToken.None)).ReturnsLazily(() => ValueTask.FromResult(outcome));
        using var decorated = new TelemetryOutboxStoreDecorator(inner);
        using var activity = new Activity("ordinary-metrics-test").Start();
        long operations = 0, messages = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == TelemetryOutboxStoreDecorator.MeterName) { owner.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!ReferenceEquals(Activity.Current, activity)) { return; }
            tags.ToArray().ShouldContain(new KeyValuePair<string, object?>("operation", "prepared_stage"));
            if (instrument.Name == "excalibur.outbox.store.operations") { operations += value; }
            if (instrument.Name == "excalibur.outbox.store.messages") { messages += value; }
        });
        listener.Start();
        var prepared = await ((IOutboxPreparer)decorated.GetService(typeof(IOutboxPreparer))!)
            .PrepareMessageAsync(new OutboundMessage("type", [1], "destination"), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        (await prepared.StageAsync(CancellationToken.None)).ShouldBe(outcome);
        operations.ShouldBe(1);
        messages.ShouldBe(expectedMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveAnOrdinaryProviderException(bool cancelled)
    {
        var inner = A.Fake<IOutboxStore>();
        var preparer = A.Fake<IOutboxPreparer>();
        var write = A.Fake<IPreparedOutboxStage>();
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Exception failure = cancelled ? new OperationCanceledException(token) : new IOException("provider failure");
        A.CallTo(() => inner.GetService(typeof(IOutboxPreparer))).Returns(preparer);
        A.CallTo(() => preparer.PrepareMessageAsync(A<OutboundMessage>._, A<DateTimeOffset>._, token))
            .ReturnsLazily(() => ValueTask.FromResult(write));
        A.CallTo(() => write.StageAsync(token)).ReturnsLazily(() => ValueTask.FromException<OutboxStageResult>(failure));
        using var decorated = new TelemetryOutboxStoreDecorator(inner);
        var prepared = await ((IOutboxPreparer)decorated.GetService(typeof(IOutboxPreparer))!)
            .PrepareMessageAsync(new OutboundMessage("type", [1], "destination"), DateTimeOffset.UtcNow.AddHours(1), token);
        (await Record.ExceptionAsync(() => prepared.StageAsync(token).AsTask())).ShouldBeSameAs(failure);
    }

    [Fact]
    public void WithholdOrdinaryPreparationWhenTheInnerFacetIsAbsent()
    {
        var inner = A.Fake<IOutboxStore>();
        A.CallTo(() => inner.GetService(typeof(IOutboxPreparer))).Returns(null);
        using var decorated = new TelemetryOutboxStoreDecorator(inner);
        decorated.GetService(typeof(IOutboxPreparer)).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediatePreparationAndStageOnTheOriginalTransaction(bool transformed)
    {
        var inner = A.Fake<IOutboxStore>();
        var preparer = A.Fake<ITransactionalOutboxPreparer>();
        var transformPreparer = A.Fake<ITransactionalOutboxPayloadTransformPreparer>();
        var write = A.Fake<IPreparedTransactionalOutboxWrite>();
        using var transaction = A.Fake<IDbTransaction>();
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var message = new OutboundMessage("type", [1, 2], "destination");
        Func<ReadOnlyMemory<byte>, string?, CancellationToken, ValueTask<byte[]>> transform =
            static (payload, _, _) => ValueTask.FromResult(payload.ToArray());
        A.CallTo(() => inner.GetService(typeof(ITransactionalOutboxPreparer))).Returns(preparer);
        A.CallTo(() => inner.GetService(typeof(ITransactionalOutboxPayloadTransformPreparer))).Returns(transformPreparer);
        A.CallTo(() => preparer.PrepareMessageAsync(message, token))
            .ReturnsLazily(() => ValueTask.FromResult(write));
        A.CallTo(() => transformPreparer.PrepareMessageWithPayloadTransformAsync(message, transform, token))
            .ReturnsLazily(() => ValueTask.FromResult(write));
        A.CallTo(() => write.MessageId).Returns("original-row");
        A.CallTo(() => write.TenantId).Returns("tenant ");
        A.CallTo(() => write.GetCanonicalWireBytes()).ReturnsLazily(() => new byte[] { 7, 8 });
        A.CallTo(() => write.StageAsync(transaction, token)).ReturnsLazily(() => ValueTask.CompletedTask);
        using var decorated = new TelemetryOutboxStoreDecorator(inner);

        var mediated = transformed
            ? await ((ITransactionalOutboxPayloadTransformPreparer)decorated.GetService(typeof(ITransactionalOutboxPayloadTransformPreparer))!)
                .PrepareMessageWithPayloadTransformAsync(message, transform, token)
            : await ((ITransactionalOutboxPreparer)decorated.GetService(typeof(ITransactionalOutboxPreparer))!)
                .PrepareMessageAsync(message, token);

        mediated.ShouldNotBeSameAs(write);
        mediated.MessageId.ShouldBe("original-row");
        mediated.TenantId.ShouldBe("tenant ");
        mediated.GetCanonicalWireBytes().ShouldBe(new byte[] { 7, 8 });
        A.CallTo(() => write.StageAsync(A<IDbTransaction>._, A<CancellationToken>._)).MustNotHaveHappened();
        await mediated.StageAsync(transaction, token);
        A.CallTo(() => write.StageAsync(transaction, token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => transaction.Commit()).MustNotHaveHappened();
        A.CallTo(() => transaction.Rollback()).MustNotHaveHappened();
        if (transformed)
        {
            A.CallTo(() => transformPreparer.PrepareMessageWithPayloadTransformAsync(message, transform, token)).MustHaveHappenedOnceExactly();
            A.CallTo(() => preparer.PrepareMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
        else
        {
            A.CallTo(() => preparer.PrepareMessageAsync(message, token)).MustHaveHappenedOnceExactly();
            A.CallTo(() => transformPreparer.PrepareMessageWithPayloadTransformAsync(A<OutboundMessage>._,
                A<Func<ReadOnlyMemory<byte>, string?, CancellationToken, ValueTask<byte[]>>>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithholdPreparationWhenTheInnerFacetIsAbsent(bool transformed)
    {
        var inner = A.Fake<IOutboxStore>();
        var capability = transformed ? typeof(ITransactionalOutboxPayloadTransformPreparer) : typeof(ITransactionalOutboxPreparer);
        A.CallTo(() => inner.GetService(capability)).Returns(null);
        using var decorated = new TelemetryOutboxStoreDecorator(inner);
        decorated.GetService(capability).ShouldBeNull();
    }
}
