# Excalibur.Dispatch.CloudEvents

CloudEvents (CNCF) encoding for Excalibur.Dispatch.

A message published through a transport can carry its payload and its lineage as a conformant
[CloudEvent](https://cloudevents.io/), so a system that was not built with this framework can read it.
This package holds that encoding: the envelope converter, the receive middleware, the schema registry,
and the source-generated JSON metadata that makes the path publishable ahead of time.

It is a separate package so that a consumer using `Excalibur.Dispatch` only as an in-process mediator
carries no CloudEvents dependency — neither in deployed size nor in the startup cost of rooted
serialization metadata, which an edge instance pays on every scale-out.

## Install

```bash
dotnet add package Excalibur.Dispatch.CloudEvents
```

## Use

CloudEvents is enabled in one call, on the transport you publish through:

```csharp
using Excalibur.Dispatch.CloudEvents;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddDispatch(dispatch => dispatch.AddCloudEvents(options =>
{
    options.DefaultSource = new Uri("https://orders.example.com");
    options.Mode = CloudEventMode.Structured;
}));
services.AddKafkaTransport(kafka => kafka.BootstrapServers("localhost:9092").RequireTls(false));
services.AddCloudEventsForKafka();
```

To wire the encoding without a transport — for an in-process pipeline, or a transport whose
registration you build yourself — call `AddCloudEvents` and add the middleware:

```csharp
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddDispatch(dispatch => dispatch.AddCloudEvents(options =>
    options.DefaultSource = new Uri("https://orders.example.com")));
```

## Attribute names

The CNCF attribute names and bindings are the interoperability contract, so this package writes them
exactly as the specification defines them. Attributes this framework owns — correlation, causation,
tenant, user, retry count, message type — are written with the configured `DispatchExtensionPrefix`;
`traceparent` is written unprefixed, as the CloudEvents distributed-tracing extension requires.

## Trimming and Native AOT

Payload serialization is decided once, at registration. Pass a source-generated
`JsonSerializerContext` to `AddCloudEvents` and the publish path needs no runtime code generation:

```csharp
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Serialization;

public static class OrderCloudEvents
{
    public static void Configure(IServiceCollection services, JsonSerializerContext context)
    {
        services.AddDispatch(dispatch => dispatch.AddCloudEvents(context, options =>
            options.DefaultSource = new Uri("https://orders.example.com")));
    }
}
```

The reflection-based overload is annotated, so a trimmed build tells you when you have chosen it.

## Documentation

- [CloudEvents guide](https://excalibur-framework.dev/docs/transport/cloud-events)
- The guarantees this encoding carries — which attributes round-trip, what is restored on receive, and
  which transports are measured — are stated in the transport abstractions' `ARCHITECTURE.md`, where
  the receive path that enforces them lives.

## License

Dual-licensed. See the repository root for details.
