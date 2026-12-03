# Excalibur.AuditLogging.Datadog

Datadog audit log exporter for the Dispatch compliance framework. Supports the Datadog Logs API for custom log ingestion.

## Installation

```bash
dotnet add package Excalibur.AuditLogging.Datadog
```

## Quick Start

```csharp
services.AddAuditLogging();
services.AddDatadogAuditExporter(datadog => datadog
    .ApiKey(configuration["Datadog:ApiKey"]!)
    .Site("datadoghq.com"));
```

Registering the exporter makes `IAuditLogExporter` resolvable; the framework does not call it. Audit events are written to `IAuditStore`, and none reaches Datadog until your code calls `ExportAsync` or `ExportBatchAsync` — typically from a job that reads the store from a cursor you persist.

## Documentation

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur repository. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.
