# Excalibur.Dispatch.Aspire

.NET Aspire service defaults for Excalibur Dispatch. One call adds every Excalibur activity source and
meter to OpenTelemetry, and registers the transport health check, in the shape of a
first-party Aspire client integration. It uses no reflection, so it publishes trimmed and as Native AOT.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Aspire
```

## Usage

In a service that an Aspire AppHost runs, after the template's `AddServiceDefaults()`:

```csharp
var builder = WebApplication.CreateSlimBuilder(args);
builder.AddServiceDefaults();          // the Aspire ServiceDefaults project: OTLP exporter, /health, /alive
builder.AddDispatchServiceDefaults();  // Excalibur sources, meters and the transport health check

builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
```

What it registers:

| | registered | turn off with |
|---|---|---|
| tracing | `AddSource("Excalibur.*")` | `DisableTracing` |
| metrics | `AddMeter("Excalibur.*")` | `DisableMetrics` |
| health | `AddTransportHealthChecks()`, tagged `ready` | `DisableHealthChecks` |

The switches bind from `Aspire:Excalibur:Dispatch` in configuration, and the optional delegate runs
after configuration, so code wins.

It adds no exporter (Aspire's service defaults add the OTLP exporter the dashboard reads), and it does
not register persistence health checks: add those from their packages, for example
`AddOutboxHealthCheck()` or `AddEventSourcingHealthChecks()`.

### Connection strings

An AppHost `WithReference(resource)` gives the service `ConnectionStrings:<name>`. Pass it to the
provider you use, for example `builder.Configuration.GetConnectionString("orders")`, or use a
provider's `ConnectionStringName("orders")` builder method where it has one.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
