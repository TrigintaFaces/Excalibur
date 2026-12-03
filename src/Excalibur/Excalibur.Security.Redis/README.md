# Excalibur.Security.Redis

A Redis store for message-signing replay protection. With it, a signed message accepted by one instance is
refused as a replay by every other instance connected to the same Redis server, for the whole replay window.

## Installation

```bash
dotnet add package Excalibur.Security.Redis
```

## Quick Start

```csharp
services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
services.AddMessageSigning(o => o.DefaultKeyId = "service-signing-key");
services.AddRedisSignatureReplayStore();
```

## Guarantee

Each claim, completion and release is one Lua script, and every expiry runs on Redis's own clock. Redis
replicates asynchronously, so the guarantee is **best effort across a failover**: a failover can lose a claim
or a consumed mark the old primary had acknowledged, and a replay of that message can then be accepted.

## Documentation

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.
