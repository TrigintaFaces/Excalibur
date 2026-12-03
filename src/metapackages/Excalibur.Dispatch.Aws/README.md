# Excalibur.Dispatch.Aws

Experience metapackage bundling Excalibur.Dispatch with AWS SQS transport. Provides a single `AddDispatchAws()` call for the common AWS messaging scenario.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Aws
```

## Quick Start

```csharp
// The first lambda configures the SQS transport. An optional second configures the dispatch
// pipeline: AddDispatchAws(sqs => ..., dispatch => ...).
services.AddDispatchAws(sqs => sqs.UseRegion("us-east-1"));
```

## What's Included

This metapackage bundles:

- `Excalibur.Dispatch` - Core messaging framework
- `Excalibur.Dispatch.Transport.AwsSqs` - AWS SQS transport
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
