---
title: Handler interfaces and provider builder extensions changed namespace
sidebar_label: Handler and builder namespaces
description: Handler interfaces moved from Excalibur.Dispatch.Delivery to Excalibur.Dispatch, and provider Use* extensions on framework builders moved to Microsoft.Extensions.DependencyInjection, so one using reaches each.
---

# Handler interfaces and provider builder extensions changed namespace

Two namespace moves, both so that the `using` you already have is the only one you need.

## Handler interfaces are in `Excalibur.Dispatch`

`IActionHandler<T>`, `IActionHandler<T, TResult>`, `IEventHandler<T>`, `IDocumentHandler<T>`,
`IStreamingDocumentHandler<TDocument, TOutput>`, `IStreamConsumerHandler<T>`,
`IStreamTransformHandler<TInput, TOutput>`, `IProgressDocumentHandler<T>` and `IInvocableHandler` moved
from `Excalibur.Dispatch.Delivery` to `Excalibur.Dispatch`, beside the message interfaces they handle.

**What to change:** if a file now fails to compile on one of these names, add `using Excalibur.Dispatch;`.
A file that already imports `Excalibur.Dispatch` compiles unchanged. `using Excalibur.Dispatch.Delivery;`
is still valid, because other types remain in that namespace, and is no longer needed for handlers.

```csharp
using Excalibur.Dispatch;

public sealed record PlaceOrder(string OrderId) : IDispatchAction;

public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
{
    public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
```

## Provider extensions on framework builders are in `Microsoft.Extensions.DependencyInjection`

Every extension method on a framework builder (`IEventSourcingBuilder`, `IOutboxBuilder`, `IInboxBuilder`,
`ISagaBuilder`, `ICdcBuilder`, `IMaterializedViewsBuilder`, `IPipelineBuilder`) is now declared in
`Microsoft.Extensions.DependencyInjection`, the namespace of the `services.Add...` call that hands you the
builder. Before, the provider calls such as `UsePostgres`, `UseSqlServer`, `UseCosmosDb`, `UseOracle`,
`UseMongoDB`, `UseRedis`, `UseInMemory`, `UseElasticSearch`, `UseOpenSearch` and `UseDefaults` lived in the
provider's own namespace, so they did not appear in IntelliSense until you found and added that `using`.

**What to change:** nothing for a call site that already imports `Microsoft.Extensions.DependencyInjection`.
Three namespaces held nothing else and no longer exist; delete these lines if you have them:

```csharp
using Excalibur.Saga.Oracle.DependencyInjection;
using Excalibur.Saga.Postgres.DependencyInjection;
using Excalibur.Saga.SqlServer.DependencyInjection;
```

A provider `using` such as `using Excalibur.EventSourcing.Postgres;` is still valid if you use other types
from it, and is no longer needed for the `Use*` call.
