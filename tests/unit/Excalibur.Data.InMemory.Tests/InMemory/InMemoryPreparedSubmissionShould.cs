// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.InMemory.Tests.InMemory;

[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
[Trait("Pattern", "Transaction")]
public sealed class InMemoryPreparedSubmissionShould
{
    [Fact]
    public async Task FreezeCallerObjectsAndReturnIndependentDrainSnapshots()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var message = Message();
        message.ScheduledAt = clock.Now.AddMinutes(10);
        var header = new PreparedHeader { Value = "original" };
        message.Headers["nested"] = header;
        message.IsMultiTransport = true;
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "original-transport"));
        var handle = await Prepare(store, message, clock.Now.AddHours(1));
        var canonical = handle.GetCanonicalWireBytes();
        header.Value = "changed";
        message.Payload[0] = 9;
        message.TransportDeliveries.Single().TransportName = "changed";
        handle.GetCanonicalWireBytes()[0] ^= 1;
        handle.GetCanonicalWireBytes().ShouldBe(canonical);
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        var first = (await store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.MaxValue, 10, CancellationToken.None)).Single();
        first.Payload.ShouldBe(new byte[] { 1, 2 });
        ((JsonElement)first.Headers["nested"]).GetProperty("value").GetString().ShouldBe("original");
        first.TransportDeliveries.Single().TransportName.ShouldBe("original-transport");
        first.Payload[0] = 8;
        first.Headers["nested"] = "drain mutation";
        first.TransportDeliveries.Single().TransportName = "drain mutation";
        var second = (await store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.MaxValue, 10, CancellationToken.None)).Single();
        second.Payload.ShouldBe(new byte[] { 1, 2 });
        ((JsonElement)second.Headers["nested"]).GetProperty("value").GetString().ShouldBe("original");
        second.TransportDeliveries.Single().TransportName.ShouldBe("original-transport");
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
    }

    [Fact]
    public async Task BoundReceiptsSeparatelyAndRetainEvidenceAfterPayloadCleanup()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock, maxMessages: 1, maxReceipts: 1);
        var first = await Prepare(store, Message(), clock.Now.AddHours(1));
        (await first.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (await first.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
        await store.MarkSentAsync(first.MessageId, CancellationToken.None);
        (await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.MaxValue, 10, CancellationToken.None)).ShouldBe(1);
        (await first.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
        var second = await Prepare(store, Message(), clock.Now.AddHours(3));
        await Should.ThrowAsync<InvalidOperationException>(() => second.StageAsync(CancellationToken.None).AsTask());
        (await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).StagedMessageCount.ShouldBe(0);
        clock.Now += TimeSpan.FromHours(2);
        (await first.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
        (await second.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (await first.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AdmissionExpired);
    }

    [Fact]
    public async Task RollBackProvisionalReceiptWhenMessageCapacityRefusesInsertion()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock, maxMessages: 1);
        var legacy = Message();
        await store.StageMessageAsync(legacy, CancellationToken.None);
        var prepared = await Prepare(store, Message(), clock.Now.AddHours(1));
        await Should.ThrowAsync<InvalidOperationException>(() => prepared.StageAsync(CancellationToken.None).AsTask());
        await store.MarkSentAsync(legacy.Id, CancellationToken.None);
        await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.MaxValue, 10, CancellationToken.None);
        (await prepared.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (await prepared.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveExactUtf16DestinationIdentity(bool transport)
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var message = Message();
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "transport"));
        if (transport) { message.TransportDeliveries.Single().Destination = "\uD800"; }
        else { message.Destination = "\uD800"; }
        var first = await Prepare(store, message, clock.Now.AddHours(1));
        if (transport) { message.TransportDeliveries.Single().Destination = "\uD801"; }
        else { message.Destination = "\uD801"; }
        var second = await Prepare(store, message, clock.Now.AddHours(1));
        first.GetCanonicalWireBytes().SequenceEqual(second.GetCanonicalWireBytes()).ShouldBeFalse();
        (await first.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (await second.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Conflict);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefuseCrossTenantOrLegacyRowAsEquivalentAcceptance(bool legacy)
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var message = Message();
        if (legacy) { await store.StageMessageAsync(message, CancellationToken.None); }
        else
        {
            var original = await Prepare(store, message, clock.Now.AddHours(1));
            (await original.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
            message.TenantId = "Tenant";
        }
        var other = await Prepare(store, message, clock.Now.AddHours(1));
        (await other.StageAsync(CancellationToken.None)).ShouldBe(
            legacy ? OutboxStageResult.Conflict : OutboxStageResult.IdentityNotAvailable);
    }

    [Fact]
    public async Task PublishExactlyOneConcurrentPreparedSubmission()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var message = Message();
        var handles = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Prepare(store, message, clock.Now.AddHours(1))));
        var results = await Task.WhenAll(handles.Select(handle => Task.Run(async () => await handle.StageAsync(CancellationToken.None))));
        results.Count(result => result == OutboxStageResult.Staged).ShouldBe(1);
        results.Count(result => result == OutboxStageResult.AlreadyStaged).ShouldBe(31);
        (await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).StagedMessageCount.ShouldBe(1);
    }

    [Fact]
    public async Task RefuseAdmissionWhenAReentrantClockDisposesTheStore()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var prepared = await Prepare(store, Message(), clock.Now.AddHours(1));
        clock.OnRead = store.Dispose;
        await Should.ThrowAsync<ObjectDisposedException>(() => prepared.StageAsync(CancellationToken.None).AsTask());
        clock.OnRead = null;
        await Should.ThrowAsync<ObjectDisposedException>(() => prepared.StageAsync(CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task BindCanonicalIdentityToTheOwningStoreInstance()
    {
        var clock = new SubmissionClock();
        using var first = Store(clock);
        using var second = Store(clock);
        var message = Message();
        var left = await Prepare(first, message, clock.Now.AddHours(1));
        var right = await Prepare(second, message, clock.Now.AddHours(1));
        left.GetCanonicalWireBytes().SequenceEqual(right.GetCanonicalWireBytes()).ShouldBeFalse();
        (await left.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (await right.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExposePreparationThroughPublicGeneratedMetadataRegistration(bool builderRegistration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new OutboxMetadataSerialization(options => new PreparedHeaderJson(options)));
        if (builderRegistration)
        {
            var builder = A.Fake<IOutboxBuilder>();
            A.CallTo(() => builder.Services).Returns(services);
            builder.UseInMemory();
        }
        else { services.AddInMemoryOutboxStore(); }
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredKeyedService<IOutboxStore>("inmemory");
        var handle = await Prepare(store, Message(), DateTimeOffset.UtcNow.AddHours(1));
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (handle is IPreparedTransactionalOutboxWrite).ShouldBeFalse();
        using var legacy = new InMemoryOutboxStore(Options.Create(new InMemoryOutboxOptions()), NullLogger<InMemoryOutboxStore>.Instance);
        ((IOutboxStore)legacy).GetService(typeof(IOutboxPreparer)).ShouldBeNull();
    }

    [Fact]
    public async Task NeverResurrectExpiredAdmissionAfterTheClockMovesBackwards()
    {
        var clock = new SubmissionClock();
        var initial = clock.Now;
        using var store = Store(clock);
        var handle = await Prepare(store, Message(), initial.AddHours(1));
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        await store.MarkSentAsync(handle.MessageId, CancellationToken.None);
        clock.Now = initial.AddHours(2);
        await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.MaxValue, 10, CancellationToken.None);
        clock.Now = initial;
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AdmissionExpired);
        (await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).StagedMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task ReconcileAdmissionFromAReentrantClock()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var handle = await Prepare(store, Message(), clock.Now.AddHours(1));
        ValueTask<OutboxStageResult> nested = default;
        var invoked = false;
        clock.OnRead = () =>
        {
            clock.OnRead = null;
            nested = handle.StageAsync(CancellationToken.None);
            invoked = true;
        };
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
        invoked.ShouldBeTrue();
        (await nested).ShouldBe(OutboxStageResult.Staged);
        (await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).StagedMessageCount.ShouldBe(1);
    }

    [Fact]
    public async Task ObserveCancellationFromAReentrantClockBeforePublication()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        using var cancellation = new CancellationTokenSource();
        var handle = await Prepare(store, Message(), clock.Now.AddHours(1));
        clock.OnRead = cancellation.Cancel;
        await Should.ThrowAsync<OperationCanceledException>(() => handle.StageAsync(cancellation.Token).AsTask());
        clock.OnRead = null;
        (await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).StagedMessageCount.ShouldBe(0);
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
    }

    [Fact]
    public async Task RejectForeignTransportOwnershipBeforeCreatingAnyEvidence()
    {
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var message = Message();
        message.IsMultiTransport = true;
        message.TransportDeliveries.Add(new OutboundMessageTransport("another-message", "transport"));
        await Should.ThrowAsync<ArgumentException>(() => Prepare(store, message, clock.Now.AddHours(1)));
        (await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).StagedMessageCount.ShouldBe(0);
        message.TransportDeliveries.Single().MessageId = message.Id;
        var handle = await Prepare(store, message, clock.Now.AddHours(1));
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RejectAnUnboundedOrNegativeReceiptLimit(int limit)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInMemoryOutboxStore(options => options.MaxPreparedSubmissions = limit);
        using var provider = services.BuildServiceProvider();
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOutboxStore>());
    }

    [Theory]
    [InlineData("tenant ")]
    [InlineData(" tenant")]
    [InlineData("tenant\t")]
    public async Task RefuseToPrepareAMessageWhoseTenantIsPadded(string padded)
    {
        // Preparation is an admission path of its own: a padded tenant identifier is refused, not trimmed.
        var clock = new SubmissionClock();
        using var store = Store(clock);
        var message = Message();
        message.TenantId = padded;

        _ = await Should.ThrowAsync<ArgumentException>(() => Prepare(store, message, clock.Now.AddHours(1)));

        // LIVENESS: the same store still prepares an ordinary message.
        (await Prepare(store, Message(), clock.Now.AddHours(1))).ShouldNotBeNull();
    }

    private static InMemoryOutboxStore Store(SubmissionClock clock, int maxMessages = 100, int maxReceipts = 100) =>
        new(Options.Create(new InMemoryOutboxOptions { MaxMessages = maxMessages, MaxPreparedSubmissions = maxReceipts }),
            NullLogger<InMemoryOutboxStore>.Instance, clock, new OutboxMetadataSerialization(options => new PreparedHeaderJson(options)));

    private static OutboundMessage Message() => new("type", [1, 2], "destination") { TenantId = "tenant" };
    private static Task<IPreparedOutboxStage> Prepare(IOutboxStore store, OutboundMessage message, DateTimeOffset expires) =>
        ((IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!).PrepareMessageAsync(message, expires, CancellationToken.None).AsTask();

    private sealed class SubmissionClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        internal Action? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow() { OnRead?.Invoke(); return Now; }
    }
}

internal sealed class PreparedHeader
{
    public string Value { get; set; } = string.Empty;
}

[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(PreparedHeader))]
internal sealed partial class PreparedHeaderJson : JsonSerializerContext;
