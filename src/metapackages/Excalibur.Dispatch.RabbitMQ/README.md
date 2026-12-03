# Excalibur.Dispatch.RabbitMQ

Experience metapackage bundling Excalibur.Dispatch with RabbitMQ transport. Provides a single `AddDispatchRabbitMQ()` call for the common RabbitMQ messaging scenario.

## Installation

```bash
dotnet add package Excalibur.Dispatch.RabbitMQ
```

## Quick Start

```csharp
// The first lambda configures the RabbitMQ transport. An optional second configures the dispatch
// pipeline: AddDispatchRabbitMQ(rabbit => ..., dispatch => ...).
services.AddDispatchRabbitMQ(rabbit => rabbit.HostName("localhost"));
```

## What's Included

This metapackage bundles:

- `Excalibur.Dispatch` - Core messaging framework
- `Excalibur.Dispatch.Transport.RabbitMQ` - RabbitMQ transport
- Resilience middleware (retry, circuit breaker)
- Observability middleware (metrics, tracing)

## Documentation

See the [Excalibur documentation](https://github.com/TrigintaFaces/Excalibur) for full details.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
