# Excalibur.Security.SqlServer

A SQL Server store for message-signing replay protection. A signed message accepted by one instance is refused
as a replay by every other instance connected to the same database, for the whole replay window.

## Installation

```bash
dotnet add package Excalibur.Security.SqlServer
```

Apply `scripts/001_CreateSignatureReplaySchema.sql` (shipped in the package) to the database once.

## Quick Start

```csharp
services.AddMessageSigning(o => o.DefaultKeyId = "service-signing-key");
services.AddSqlServerSignatureReplayStore(o => o.ConnectionString = configuration.GetConnectionString("Replay")!);
```

## Guarantee

Each claim, completion and release is one transaction, and every expiry is written and compared with the
server's clock (`SYSUTCDATETIME()`). A committed record is durable before it is acknowledged, so it survives a
restart; across a failover it survives when the database replicates synchronously. Handlers must still be
idempotent: a handler that outlives the claim lease, or a crash between its side effect and the consumed mark,
runs the message again.

## Documentation

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.
