using System.Text.Json.Serialization;

using Company.DispatchMinimalApi.Actions;
using Company.DispatchMinimalApi.Infrastructure;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Hosting.AspNetCore;
#if (IncludeGrpc)
using Excalibur.Dispatch.Hosting.Grpc;
#endif
using Excalibur.Dispatch.Observability.Metrics;

using Microsoft.AspNetCore.Mvc;

// Published as Native AOT (see the project file). The slim builder and the source-generated JSON
// context below are what keep the request path free of reflection.
var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));
builder.Services.AddDispatchExceptionHandler();

builder.Services.AddSingleton<InMemoryOrderStore>();

builder.Services.AddDispatch(dispatch =>
{
    // One call for Native AOT: the source generator registers every handler by name, and events are
    // serialized through the generated context below, because there is no reflection-based serializer.
    dispatch.UseSourceGeneration(AppJsonSerializerContext.Default);
    dispatch.UseValidation().WithDataAnnotationsValidation();
#if (UseKafka)
    dispatch.UseKafka(kafka =>
    {
        kafka.BootstrapServers(builder.Configuration["Kafka:BootstrapServers"] ?? "localhost:9092");
    });
#elif (UseRabbitMQ)
    dispatch.UseRabbitMQ(rmq =>
    {
        rmq.ConnectionString(builder.Configuration["RabbitMQ:ConnectionString"]
            ?? throw new InvalidOperationException("RabbitMQ:ConnectionString is required."));
    });
#elif (UseAzureServiceBus)
    dispatch.UseAzureServiceBus(asb =>
    {
        asb.ConnectionString(builder.Configuration["AzureServiceBus:ConnectionString"]
            ?? throw new InvalidOperationException("AzureServiceBus:ConnectionString is required."));
        asb.ConfigureOptions(options => options.Sender.DefaultEntityName = builder.Configuration["AzureServiceBus:EntityName"] ?? "orders");
    });
#elif (UseAwsSqs)
    dispatch.UseAwsSqs(sqs =>
    {
        sqs.UseRegion(builder.Configuration["AWS:Region"] ?? "us-east-1");
    });
#elif (UseGooglePubSub)
    dispatch.UseGooglePubSub(pubsub =>
    {
        pubsub.ProjectId(builder.Configuration["GooglePubSub:ProjectId"] ?? "my-project");
    });
#endif
});

#if (IncludeGrpc)
// gRPC methods are bound with no reflection, so the Native AOT publish below still holds.
builder.Services.AddDispatchGrpc();

#endif
// OpenTelemetry: one call registers all Dispatch meters + activity sources
builder.Services.AddOpenTelemetry()
    .AddDispatchInstrumentation();

var app = builder.Build();

// Dispatch maps exceptions to ProblemDetails and protects private details in production.
app.UseExceptionHandler();

app.UseHttpsRedirection();

// The action is bound from the request body, dispatched, and its result is turned into the
// correct HTTP response: validation failure -> 400 ProblemDetails, authorization failure -> 403,
// success -> 200. Map* lambdas are compiled by ASP.NET Core's request delegate generator, which is
// what makes them ahead-of-time safe.
app.MapPost("/api/orders", async (CreateOrderAction action, IDispatcher dispatcher, CancellationToken cancellationToken) =>
{
    var result = await dispatcher.DispatchAsync<CreateOrderAction, CreateOrderResult>(action, cancellationToken).ConfigureAwait(false);
    return result.ToHttpResult();
});

// 404-on-not-found is a query concern the generic result mapping does not model.
app.MapGet("/api/orders/{id:guid}", async (Guid id, IDispatcher dispatcher, CancellationToken cancellationToken) =>
{
    var result = await dispatcher.DispatchAsync<GetOrderAction, OrderResult?>(new GetOrderAction(id), cancellationToken).ConfigureAwait(false);
    if (!result.Succeeded)
    {
        return result.ToHttpResult();
    }

    return result.ReturnValue is not null ? Results.Ok(result.ReturnValue) : Results.NotFound();
});

#if (IncludeGrpc)
// The same action as a gRPC method. JSON on the wire through the generated context above; a client
// generated from a .proto would use protobuf marshallers instead. gRPC runs over the HTTPS endpoint (HTTP/2).
app.MapDispatchGrpcService("orders.v1.Orders", orders => orders
    .MapUnary<CreateOrderAction, CreateOrderResult>("Create",
        DispatchGrpcMarshallers.Json(AppJsonSerializerContext.Default.CreateOrderAction),
        DispatchGrpcMarshallers.Json(AppJsonSerializerContext.Default.CreateOrderResult)));

#endif
app.Run();

/// <summary>
/// Source-generated JSON metadata for every type the endpoints read or write.
/// </summary>
[JsonSerializable(typeof(CreateOrderAction))]
[JsonSerializable(typeof(CreateOrderResult))]
[JsonSerializable(typeof(OrderResult))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
internal sealed partial class AppJsonSerializerContext : JsonSerializerContext;
