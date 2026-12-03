// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0
using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Implementation;
using Excalibur.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Examples.AggregateHandlers;

public static partial class Program
{
    private static async Task VerifyPreparedRecoveryAsync()
    {
        await using var provider = CreateProvider(configureServices: ConfigurePreparedRecovery);
        var repository = provider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("First prepared event");
        order.Rename("Second prepared event");
        var identities = order.GetUncommittedEvents().Select(domainEvent => domainEvent.EventId).ToArray();
        try
        {
            await repository.SaveAsync(order, CancellationToken.None);
            throw new InvalidOperationException("The injected unknown outcome must remain visible.");
        }
        catch (InvalidOperationException) when (order.GetUncommittedEvents().Count == 2)
        {
            // Preserve this repository, aggregate, tenant and operation. Do not create fresh event IDs.
        }
        var persisted = await repository.GetByIdAsync(order.Id, CancellationToken.None);
        if (persisted?.Version != 2) { throw new InvalidOperationException("The events must already be committed before recovery."); }
        var outbox = provider.GetRequiredService<IOutboxStore>();
        var admin = (IOutboxStoreAdmin)outbox.GetService(typeof(IOutboxStoreAdmin))!;
        if ((await admin.GetAllTenantsStatisticsAsync(CancellationToken.None)).TotalMessageCount != 1)
        {
            throw new InvalidOperationException("Fault injection must withhold the acknowledgement after exactly one real acceptance.");
        }
        var recovered = await repository.SaveAsync(order, CancellationToken.None);
        if (recovered.CommittedVersion != 2 || recovered.SessionToken != 2 || order.GetUncommittedEvents().Count != 0)
        {
            throw new InvalidOperationException("Recovery lost original commit evidence.");
        }
        await VerifyPreparedRowsAsync(outbox, identities);
        Console.WriteLine("PASS prepared aggregate recovery after accepted outbox acknowledgement loss; original session token retained.");
    }

    private static async Task VerifyPreparedRowsAsync(IOutboxStore outbox, string[] identities)
    {
        var admin = (IOutboxStoreAdmin)outbox.GetService(typeof(IOutboxStoreAdmin))!;
        if ((await admin.GetAllTenantsStatisticsAsync(CancellationToken.None)).TotalMessageCount != identities.Length)
        {
            throw new InvalidOperationException("Recovery duplicated or omitted a prepared submission.");
        }
        var completion = (IClaimScopedOutboxStore)outbox.GetService(typeof(IClaimScopedOutboxStore))!;
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var _ in identities)
        {
            var rows = (await outbox.GetUnsentMessagesAsync(1, CancellationToken.None)).ToArray();
            if (rows.Length != 1 || !observed.Add(rows[0].Id))
            {
                throw new InvalidOperationException("The local verification sink must observe each ordered message once.");
            }
            // Local verification sink only: completing this claim permits the next stream message.
            var outcome = await completion.MarkSentAsync(rows[0].Id, rows[0].DispatcherId!, CancellationToken.None);
            if (outcome != OutboxCompletionOutcome.Applied) { throw new InvalidOperationException("The acquired claim could not be completed."); }
        }
        if (!observed.SetEquals(identities)) { throw new InvalidOperationException("Recovery changed the original event identities."); }
    }

    private static void ConfigurePreparedRecovery(IServiceCollection services)
    {
        services.AddSingleton(new OutboxMetadataSerialization(options => new OrderJson(options)));
        services.AddInMemoryOutboxStore();
        services.AddKeyedSingleton<IOutboxStore>("default", (sp, _) =>
            new WithheldAcknowledgementStore(sp.GetRequiredKeyedService<IOutboxStore>("inmemory")));
        services.AddPluggableSerializer(SerializerIds.SystemTextJson,
            SystemTextJsonSerializer.Create(OrderJson.Default), setAsCurrent: true);
        services.Configure<EventSourcedRepositoryOptions>(options =>
        {
            options.OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent;
            options.OutboxAdmissionWindow = TimeSpan.FromHours(24);
        });
    }

    // Fault injection only: the real in-memory handle accepts first, then its response is withheld once.
    // This demonstrates process-local recovery, not durable producer recovery after process termination.
    private sealed class WithheldAcknowledgementStore(IOutboxStore inner) : OutboxStoreDecorator(inner), IOutboxPreparer
    {
        private int _withhold = 1;
        public override object? GetService(Type serviceType) => serviceType == typeof(IOutboxPreparer) ? this : base.GetService(serviceType);
        public async ValueTask<IPreparedOutboxStage> PrepareMessageAsync(OutboundMessage message, DateTimeOffset admissionExpiresAt, CancellationToken cancellationToken)
        {
            var preparer = (IOutboxPreparer)Inner.GetService(typeof(IOutboxPreparer))!;
            return new Attempt(await preparer.PrepareMessageAsync(message, admissionExpiresAt, cancellationToken), this);
        }
        private sealed class Attempt(IPreparedOutboxStage inner, WithheldAcknowledgementStore owner) : IPreparedOutboxStage
        {
            public string MessageId => inner.MessageId;
            public string? TenantId => inner.TenantId;
            public DateTimeOffset AdmissionExpiresAt => inner.AdmissionExpiresAt;
            public byte[] GetCanonicalWireBytes() => inner.GetCanonicalWireBytes();
            public async ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken)
            {
                var result = await inner.StageAsync(cancellationToken);
                return result == OutboxStageResult.Staged && Interlocked.Exchange(ref owner._withhold, 0) == 1
                    ? OutboxStageResult.Unknown : result;
            }
        }
    }
}
