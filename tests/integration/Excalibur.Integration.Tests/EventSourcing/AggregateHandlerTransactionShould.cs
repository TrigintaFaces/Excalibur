// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Implementation;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.Examples.AggregateHandlers;
using Excalibur.Integration.Tests.Data.Outbox;
using Excalibur.Integration.Tests.EventSourcing.SqlServer;
using Excalibur.Outbox;
using Excalibur.Outbox.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Excalibur.Integration.Tests.EventSourcing;

[Collection(SqlServerOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Transaction")]
[Trait("Database", "SqlServer")]
public sealed class AggregateHandlerTransactionShould(SqlServerOutboxStoreContainerFixture fixture)
{
    private const string Tenant = "aggregate-handler-tenant";

    [Fact]
    public async Task RejectACompetingSaveBeforeSqlAppendUntilOutboxStagingResolves()
    {
        await PrepareAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var factories = 0;
        await using var provider = BuildProvider(new Probe(), () =>
        {
            if (Interlocked.Increment(ref factories) == 2)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) { throw new TimeoutException("Staging gate was not released."); }
            }
            return fixture.CreateConnection();
        }, eventuallyConsistent: true);
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var original = new Order(Guid.NewGuid());
        original.Rename("Original");
        StampTenant(original);
        var saving = Task.Run(() => repository.SaveAsync(original, CancellationToken.None));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var competing = new Order(original.Id);
            competing.Rename("Competing");
            StampTenant(competing);
            await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(competing, CancellationToken.None));
            var pending = await ReadStateAsync(original.Id);
            pending.Events.ShouldBe(1);
            pending.Outbox.ShouldBe(0);
            factories.ShouldBe(2);
            release.Set();
            await saving;
            var next = await repository.GetByIdAsync(original.Id, CancellationToken.None);
            next.ShouldNotBeNull().Rename("Next operation");
            StampTenant(next);
            await repository.SaveAsync(next, CancellationToken.None);
            var completed = await ReadStateAsync(original.Id);
            completed.Events.ShouldBe(2);
            completed.Outbox.ShouldBe(2);
            factories.ShouldBe(4);
        }
        finally
        {
            release.Set();
            await saving;
        }
    }

    [Fact]
    public async Task PreserveTheCommittedOperationWhenTheRealOutboxConnectionFactoryFails()
    {
        await PrepareAsync();
        var refuseConnection = true;
        var connections = 0;
        var failure = new InvalidOperationException("The outbox connection is temporarily unavailable.");
        await using var provider = BuildProvider(new Probe(), () => ++connections > 1 && refuseConnection ? throw failure : fixture.CreateConnection(),
            eventuallyConsistent: true);
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("Pending publication");
        StampTenant(order);

        var exception = await Record.ExceptionAsync(() => repository.SaveAsync(order, CancellationToken.None));
        var beforeRetry = await ReadStateAsync(order.Id);
        beforeRetry.Events.ShouldBe(1);
        beforeRetry.Outbox.ShouldBe(0);
        exception.ShouldBeSameAs(failure);
        order.GetUncommittedEvents().Count.ShouldBe(1);

        refuseConnection = false;
        var recovered = await repository.SaveAsync(order, CancellationToken.None);
        recovered.SessionToken.ShouldBe(beforeRetry.Position);
        order.GetUncommittedEvents().ShouldBeEmpty();
        var afterRetry = await ReadStateAsync(order.Id);
        afterRetry.Events.ShouldBe(1);
        afterRetry.Outbox.ShouldBe(1);
        afterRetry.Position.ShouldBe(beforeRetry.Position);
        afterRetry.WrongTenant.ShouldBe(0);
    }

    [Fact]
    public async Task RefuseToAcceptARealDuplicateKeyAsProofOfEquivalentStaging()
    {
        await PrepareAsync();
        await using var provider = BuildProvider(new Probe(), eventuallyConsistent: true);
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("Pending publication");
        StampTenant(order);
        var eventId = order.GetUncommittedEvents().Single().EventId;
        var collision = new OutboundMessage("Unrelated.Message", [9, 8, 7], "unrelated-destination")
        {
            Id = eventId,
            TenantId = Tenant,
            Headers = new Dictionary<string, object> { [OutboxHeaderNames.AggregateId] = order.Id.ToString() },
        };
        await provider.GetRequiredService<SqlServerOutboxStore>().StageMessageAsync(collision, CancellationToken.None);

        long? committedPosition = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(order, CancellationToken.None));
            order.GetUncommittedEvents().Count.ShouldBe(1);
            var state = await ReadStateAsync(order.Id);
            state.Events.ShouldBe(1);
            state.Outbox.ShouldBe(1);
            state.WrongTenant.ShouldBe(0);
            committedPosition ??= state.Position;
            state.Position.ShouldBe(committedPosition.Value);
        }

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT Payload FROM dbo.OutboxMessages WHERE Id=@id AND TenantId=@tenant", connection);
        command.Parameters.AddWithValue("@id", eventId);
        command.Parameters.AddWithValue("@tenant", Tenant);
        ((byte[])(await command.ExecuteScalarAsync())!).ShouldBe(collision.Payload);
    }

    [Fact]
    public async Task RecoverPartialStagingUsingTheOriginalHandlesAndCommitToken()
    {
        await PrepareAsync();
        var connections = 0;
        var failure = new InvalidOperationException("Second stage connection failed.");
        var probe = new Probe();
        await using var provider = BuildProvider(probe,
            () => ++connections == 4 ? throw failure : fixture.CreateConnection(), eventuallyConsistent: true);
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("First event");
        order.Rename("Second event");
        StampTenant(order);
        var eventIds = order.GetUncommittedEvents().Select(e => e.EventId).ToArray();
        eventIds.Length.ShouldBe(2);

        (await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(order, CancellationToken.None)))
            .ShouldBeSameAs(failure);
        var partial = await ReadStateAsync(order.Id);
        partial.Events.ShouldBe(2);
        partial.Outbox.ShouldBe(1);
        connections.ShouldBe(4);
        order.GetUncommittedEvents().Count.ShouldBe(2);

        var recovered = await repository.SaveAsync(order, CancellationToken.None);
        recovered.SessionToken.ShouldBe(partial.Position);
        connections.ShouldBe(5, "retry skips the accepted first handle and executes only the second");
        order.GetUncommittedEvents().ShouldBeEmpty();
        var completed = await ReadStateAsync(order.Id);
        completed.Events.ShouldBe(2);
        completed.Position.ShouldBe(partial.Position);
        completed.Outbox.ShouldBe(2);
        completed.WrongTenant.ShouldBe(0);
        await DrainAsync(provider);
        probe.Delivered.Order(StringComparer.Ordinal).ShouldBe(eventIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReconcileARealOutboxCommitWhoseAcknowledgementWasLost()
    {
        await PrepareAsync();
        var injections = 0;
        using var observer = new Data.Inbox.CommerceOrderSubmissionShould.CommitDiagnostics(() =>
        {
            injections++;
            throw new IOException("Injected after the real outbox commit.");
        });
        var connections = 0;
        await using var provider = BuildProvider(new Probe(), () =>
        {
            var connection = fixture.CreateConnection();
            if (++connections == 2) { observer.Bind(connection); } // First connection only freezes provider ownership.
            return connection;
        }, eventuallyConsistent: true);
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("Commit acknowledgement lost");
        StampTenant(order);
        await Should.ThrowAsync<InvalidOperationException>(() => repository.SaveAsync(order, CancellationToken.None));
        observer.AssertCompleted(failed: false);
        injections.ShouldBe(1);
        var committed = await ReadStateAsync(order.Id);
        committed.Events.ShouldBe(1);
        committed.Outbox.ShouldBe(1);
        order.GetUncommittedEvents().Count.ShouldBe(1);
        var recovered = await repository.SaveAsync(order, CancellationToken.None);
        recovered.SessionToken.ShouldBe(committed.Position);
        order.GetUncommittedEvents().ShouldBeEmpty();
        (await ReadStateAsync(order.Id)).ShouldBe(committed);
        connections.ShouldBe(3, "recovery executes the retained handle without preparing or appending again");
    }

    [Fact]
    public async Task ReturnTheCommitReceiptAndPublishOnlyTheDurablyStagedEvent()
    {
        await PrepareAsync();
        var probe = new Probe();
        await using var provider = BuildProvider(probe);
        var id = await SeedAsync(provider);
        await DrainAsync(provider);
        probe.Delivered.Clear();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var response = await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
            new RenameOrder(id, "Committed"), new MessageContext(), CancellationToken.None);
        response.Succeeded.ShouldBeTrue();
        var state = await ReadStateAsync(id);
        response.ReturnValue.CommittedVersion.ShouldBe(state.Events);
        response.ReturnValue.SessionToken.ShouldBe(state.Position);
        state.Events.ShouldBe(2);
        state.Outbox.ShouldBe(2);
        state.WrongTenant.ShouldBe(0);
        probe.StageCalls.ShouldBe(2);
        probe.NormalStages.ShouldBe(0);
        probe.Delivered.ShouldBeEmpty("publication must remain separate from commit");
        await using (var fresh = BuildProvider(new Probe()))
        using (var freshScope = fresh.CreateScope())
        {
            var loaded = await freshScope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>()
                .GetByIdAsync(id, CancellationToken.None);
            loaded.ShouldNotBeNull().Name.ShouldBe("Committed");
        }
        var noWrite = await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
            new RenameOrder(id, "Committed"), new MessageContext(), CancellationToken.None);
        noWrite.Succeeded.ShouldBeTrue();
        noWrite.ReturnValue.SessionToken.ShouldBeNull();
        (await ReadStateAsync(id)).ShouldBe(state);
        probe.StageCalls.ShouldBe(2);
        await DrainAsync(provider);
        probe.Delivered.ShouldHaveSingleItem().ShouldBe(probe.LastStagedId);
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT Status FROM dbo.OutboxMessages WHERE Id=@id", connection);
        command.Parameters.AddWithValue("@id", probe.LastStagedId);
        Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture).ShouldBe(2);
    }

    [Fact]
    public async Task RollBackRealOutboxStagingWhenTheWriterThrowsBeforeEventInsertion()
    {
        await PrepareAsync();
        var probe = new Probe();
        await using var provider = BuildProvider(probe);
        var id = await SeedAsync(provider);
        await DrainAsync(provider);
        probe.Delivered.Clear();
        var before = await ReadStateAsync(id);
        probe.FailAfterStage = true;
        using var scope = provider.CreateScope();
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await scope.ServiceProvider.GetRequiredService<IDispatcher>().DispatchAsync<RenameOrder, SaveResult>(
                new RenameOrder(id, "Rolled back"), new MessageContext(), CancellationToken.None));
        probe.StageCalls.ShouldBe(2, "the failing decision must reach the real transactional writer");
        probe.NormalStages.ShouldBe(0);
        (await ReadStateAsync(id)).ShouldBe(before);
        await DrainAsync(provider);
        probe.Delivered.ShouldBeEmpty();
    }

    private async Task PrepareAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Real SQL transaction coverage cannot be skipped.");
        await fixture.EnsureInitializedAsync();
        await fixture.CleanupTableAsync();
        await ShippedEventStoreSchema.EnsureCreatedAsync(fixture.ConnectionString, CancellationToken.None);
        MessageTypeRegistry.RegisterType<OrderRenamed>();
    }

    private ServiceProvider BuildProvider(Probe probe, Func<SqlConnection>? outboxConnectionFactory = null,
        bool eventuallyConsistent = false) => Excalibur.Examples.AggregateHandlers.Program.CreateProvider(
        es => es.UseSqlServer(sql => sql.ConnectionString(fixture.ConnectionString)),
        services =>
        {
            var tenant = A.Fake<ITenantContext>();
            A.CallTo(() => tenant.TenantId).Returns(Tenant);
            A.CallTo(() => tenant.HasTenant).Returns(true);
            services.Replace(ServiceDescriptor.Singleton(tenant));
            services.Configure<TenantContextOptions>(options => options.RequireTenant = true);
            services.Configure<EventSourcedRepositoryOptions>(options => options.OutboxStagingStrategy = eventuallyConsistent
                ? OutboxStagingStrategy.EventuallyConsistent : OutboxStagingStrategy.Transactional);
            var metadata = new OutboxMetadataSerialization(options => new OrderJson(options));
            void ConfigureOutbox(SqlServerOutboxOptions options)
            {
                options.ConnectionString = fixture.ConnectionString;
                options.Tables.SchemaName = fixture.SchemaName;
                options.Tables.OutboxTableName = fixture.OutboxTableName;
                options.Tables.TransportsTableName = fixture.TransportsTableName;
            }
            if (outboxConnectionFactory is null) { services.AddSqlServerOutboxStore(metadata, ConfigureOutbox); }
            else { services.AddSqlServerOutboxStore(_ => outboxConnectionFactory, metadata, ConfigureOutbox); }
            services.Replace(ServiceDescriptor.Singleton<ITransactionalOutboxWriter>(sp =>
                new ObservedWriter(sp.GetRequiredService<SqlServerOutboxStore>(), probe)));
            if (!eventuallyConsistent)
            {
                services.Replace(ServiceDescriptor.Singleton<IOutboxStore>(sp =>
                {
                    var normal = A.Fake<IOutboxStore>(options => options.Wrapping(sp.GetRequiredService<SqlServerOutboxStore>()));
                    A.CallTo(() => normal.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
                        .Invokes(() => probe.NormalStages++)
                        .Throws(new InvalidOperationException("The repository must use transactional staging."));
                    return normal;
                }));
                // Cover the exact keyed service resolved by repository registration.
                services.AddKeyedSingleton<IOutboxStore>("default", (sp, _) => sp.GetRequiredService<IOutboxStore>());
            }
            services.AddPluggableSerializer(SerializerIds.SystemTextJson,
                SystemTextJsonSerializer.Create(OrderJson.Default), setAsCurrent: true);
            var bus = A.Fake<IMessageBusAdapter>();
            A.CallTo(() => bus.PublishAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
                .ReturnsLazily((IDispatchMessage message, IMessageContext context, CancellationToken _) =>
                {
                    message.ShouldBeOfType<OrderRenamed>().EventId.ShouldBe(context.MessageId);
                    probe.Delivered.Add(context.MessageId);
                    return Task.FromResult<IMessageResult>(MessageResult.Success());
                });
            services.AddSingleton(bus);
            services.AddSingleton<IOutboxPublisher>(sp => new Excalibur.Dispatch.Outbox.MessageBusOutboxPublisher(
                sp.GetRequiredService<SqlServerOutboxStore>(), sp.GetRequiredService<IPayloadSerializer>(), bus,
                sp, sp.GetRequiredService<ILogger<Excalibur.Dispatch.Outbox.MessageBusOutboxPublisher>>()));
        },
        (order, command, _) =>
        {
            order.Rename(command.Name);
            StampTenant(order);
            return Task.CompletedTask;
        });

    private static void StampTenant(Order order)
    {
        foreach (var domainEvent in order.GetUncommittedEvents())
        {
            domainEvent.Metadata.ShouldNotBeNull()[OutboxHeaderNames.TenantId] = Tenant;
        }
    }

    private static async Task<Guid> SeedAsync(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var order = new Order(Guid.NewGuid());
        order.Rename("Seed");
        StampTenant(order);
        await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>().SaveAsync(order, CancellationToken.None);
        return order.Id;
    }

    private static async Task DrainAsync(ServiceProvider provider)
    {
        var result = await provider.GetRequiredService<IOutboxPublisher>().PublishPendingMessagesAsync(CancellationToken.None);
        result.IsSuccess.ShouldBeTrue();
        result.FailureCount.ShouldBe(0);
    }

    private async Task<State> ReadStateAsync(Guid id)
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*), COALESCE(MAX(Position),0) FROM dbo.EventStoreEvents WHERE AggregateId=@id AND TenantId=@tenant;
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN TenantId=@tenant THEN 0 ELSE 1 END),0)
            FROM dbo.OutboxMessages WHERE JSON_VALUE(Headers,'$."aggregate-id"')=@id;
            """, connection);
        command.Parameters.AddWithValue("@id", id.ToString());
        command.Parameters.AddWithValue("@tenant", Tenant);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        var events = reader.GetInt32(0);
        var position = reader.GetInt64(1);
        (await reader.NextResultAsync()).ShouldBeTrue();
        (await reader.ReadAsync()).ShouldBeTrue();
        return new State(events, position, reader.GetInt32(0), reader.GetInt32(1));
    }

    private sealed record State(int Events, long Position, int Outbox, int WrongTenant);

    private sealed class Probe
    {
        public int StageCalls;
        public int NormalStages;
        public bool FailAfterStage;
        public string LastStagedId = string.Empty;
        public ConcurrentBag<string> Delivered { get; } = [];
    }

    private sealed class ObservedWriter(ITransactionalOutboxWriter inner, Probe probe) : ITransactionalOutboxWriter
    {
        public async ValueTask StageMessageAsync(OutboundMessage message, IDbTransaction transaction, CancellationToken cancellationToken)
        {
            transaction.ShouldBeOfType<SqlTransaction>().Connection.ShouldNotBeNull().State.ShouldBe(ConnectionState.Open);
            await inner.StageMessageAsync(message, transaction, cancellationToken);
            Interlocked.Increment(ref probe.StageCalls);
            probe.LastStagedId = message.Id;
            if (probe.FailAfterStage) { throw new InvalidOperationException("Failure after real transactional outbox insertion."); }
        }
    }
}
