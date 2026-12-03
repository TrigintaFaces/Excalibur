// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Serialization;
using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Examples.AggregateHandlers;

public static partial class Program
{
    public static ServiceProvider CreateProvider(Action<IEventSourcingBuilder>? configureStore = null,
        Action<IServiceCollection>? configureServices = null,
        Func<Order, RenameOrder, CancellationToken, Task>? decide = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAotEventSerializer(OrderJson.Default);
        services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            if (configureStore is null) { es.UseInMemory(); }
            else { configureStore(es); }
            es.RegisterEventTypes<OrderRenamed>();
            es.RegisterEventTypes<CustomerNamed>();
            es.AddSubscriptions();
            es.AddRepository<Order, Guid>(id => new Order(id));
        }));
        services.AddAggregateHandlerWithResult<Order, Guid, RenameOrder>(
            command => command.OrderId,
            decide ?? ((order, command, _) =>
            {
                order.Rename(command.Name);
                return Task.CompletedTask;
            }));
        services.AddSingleton<IHandlerInvoker, HandlerInvokerAot>();
        services.AddDispatch(_ => { });
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static async Task Main()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("First name");
        await repository.SaveAsync(order, CancellationToken.None);
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var response = await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
            new RenameOrder(order.Id, "New name"), new MessageContext(), CancellationToken.None);
        var unchanged = await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
            new RenameOrder(order.Id, "New name"), new MessageContext(), CancellationToken.None);
        var loaded = await repository.GetByIdAsync(order.Id, CancellationToken.None);
        if (!response.Succeeded || response.ReturnValue.CommittedVersion != 2
            || response.ReturnValue.SessionToken != 2 || loaded?.Name != "New name"
            || !unchanged.Succeeded || unchanged.ReturnValue.SessionToken is not null)
        {
            throw new InvalidOperationException("Commit evidence or no-write behavior did not match persisted events.");
        }
        try
        {
            await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
                new RenameOrder(Guid.NewGuid(), "Missing"), new MessageContext(), CancellationToken.None);
            throw new InvalidOperationException("A missing aggregate must not be created by the decision handler.");
        }
        catch (ResourceNotFoundException) { Console.WriteLine("Missing aggregate correctly rejected."); }
        Console.WriteLine($"Committed version {response.ReturnValue.CommittedVersion}; session token {response.ReturnValue.SessionToken}.");
        await VerifyPreparedRecoveryAsync();
        await VerifyLiveSubscriptionAsync();
        await EncryptedSubscription.VerifyAsync();
        await DiagnosticFailures.VerifyDiagnosticFailuresAsync();
        await ShardMapIdentity.VerifyAsync();
        Console.WriteLine("PASS typed aggregate dispatch, persisted replay, no-write result and missing-aggregate behavior.");
    }
}

public sealed record RenameOrder(Guid OrderId, string Name) : IDispatchAction<SaveResult>;

[MessageName("AggregateSample.OrderRenamed")]
public sealed record OrderRenamed(string Name) : DomainEvent, IIntegrationEvent;

[MessageName("Order")]
public sealed class Order(Guid id) : AggregateRoot<Guid>(id)
{
    public string Name { get; private set; } = string.Empty;
    public void Rename(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!string.Equals(Name, name, StringComparison.Ordinal))
        {
            RaiseEvent(new OrderRenamed(name) { Metadata = new Dictionary<string, object>() });
        }
    }

    protected override bool ApplyEventInternal(IDomainEvent @event)
    {
        if (@event is not OrderRenamed renamed) { return false; }
        Name = renamed.Name;
        return true;
    }
}

[JsonSerializable(typeof(OrderRenamed))]
[JsonSerializable(typeof(CustomerNamed))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(string))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public sealed partial class OrderJson : JsonSerializerContext;
