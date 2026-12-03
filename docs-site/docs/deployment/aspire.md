---
sidebar_position: 5
title: .NET Aspire
description: Add Excalibur telemetry and health checks to an Aspire application's service defaults
---

# .NET Aspire

The `Excalibur.Dispatch.Aspire` package adds Excalibur Dispatch to the service defaults of a .NET Aspire
application. One call puts every Excalibur activity source and meter on OpenTelemetry, so the Aspire
dashboard shows Dispatch, transport, outbox and event store traces and metrics, and registers the
transport health check. It is shaped like a first-party Aspire client integration and uses
no reflection, so the service still publishes as Native AOT.

## Installation

In each service project the AppHost runs:

```bash
dotnet add package Excalibur.Dispatch.Aspire
```

## Setup

```csharp
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateSlimBuilder(args);

builder.AddServiceDefaults();          // your Aspire ServiceDefaults project: OTLP exporter, /health, /alive
builder.AddDispatchServiceDefaults();  // Excalibur sources, meters and the transport health check

builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());

var app = builder.Build();
app.MapDefaultEndpoints();
app.Run();
```

`AddDispatchServiceDefaults` does not register Dispatch itself, and it adds no exporter: Aspire's service
defaults add the OTLP exporter the dashboard reads, and this adds the Excalibur sources and meters to the
same providers.

## What it registers

| | registered | switch |
|---|---|---|
| tracing | `AddSource("Excalibur.*")` | `DisableTracing` |
| metrics | `AddMeter("Excalibur.*")` | `DisableMetrics` |
| health | `transports` (every registered transport; healthy when none is registered), tagged `ready` | `DisableHealthChecks` |

Every activity source and meter Excalibur ships is named under `Excalibur.`, including the per-transport
sources named after each transport, so a package you add later is collected without changing this call.

The health check carries the `ready` tag and not `live`. Aspire's `/health` endpoint reports it; its
`/alive` endpoint, which only runs checks tagged `live`, does not, so a broker outage does not get a
process restarted.

Persistence health checks live in their own packages. Add the ones you use:

```csharp
builder.Services.AddHealthChecks()
    .AddOutboxHealthCheck()
    .AddEventSourcingHealthChecks();
```

## Configuration

The switches bind from the `Aspire:Excalibur:Dispatch` section, and the optional delegate runs after it,
so code wins over configuration:

```json
{
  "Aspire": {
    "Excalibur": {
      "Dispatch": {
        "DisableHealthChecks": false,
        "DisableTracing": false,
        "DisableMetrics": false
      }
    }
  }
}
```

```csharp
builder.AddDispatchServiceDefaults(settings => settings.DisableMetrics = true);
```

## Connection strings

An AppHost reference — `builder.AddDotnetProject("orders", "../Orders/Orders.csproj").WithReference(db)` —
gives the service `ConnectionStrings:<resource name>`. Pass it to the provider you use, either with
`builder.Configuration.GetConnectionString("db")` or, where the provider's builder has one, with
`ConnectionStringName("db")`.

## AppHost

The [Aspire AppHost sample](https://github.com/TrigintaFaces/Excalibur/tree/main/samples/03-cloud-native/AspireAppHost)
runs the [gRPC endpoints sample](./grpc-endpoints.md) under Aspire:

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.AddDotnetProject("orders", "../GrpcEndpoints/GrpcEndpoints.csproj")
    .WithArgs("serve");
builder.Build().Run();
```

## See also

- [Observability](../observability/index.md)
- [gRPC endpoints](./grpc-endpoints.md)
