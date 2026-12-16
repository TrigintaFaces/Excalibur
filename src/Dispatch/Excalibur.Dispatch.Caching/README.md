# Excalibur.Dispatch.Caching

Caching middleware and extensions for the Excalibur framework.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Caching
```

## Features

- Query result caching
- Distributed cache support
- Cache invalidation patterns
- Memory and Redis cache providers

## Configuration

There are two overloads, and which one you call decides whether a distributed cache is wired.

**In-process cache only** — the options overload configures the cache but registers no distributed
provider, so `CacheMode.Memory` is the mode it can actually serve:

```csharp
using Excalibur.Dispatch.Caching;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddDispatchCaching(options =>
{
    options.Enabled = true;
    options.CacheMode = CacheMode.Memory;
    options.Behavior.DefaultExpiration = TimeSpan.FromMinutes(5);
});
```

**Distributed cache** — the configuration overload reads the cache section and registers the
distributed provider for you, so this is the one to call when you want Redis:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var services = builder.Services;
services.AddDispatchCaching(builder.Configuration);
```

Setting `CacheMode.Distributed` through the options overload without separately registering a
distributed provider yourself does not give you one. Startup validation now refuses enabled
`Distributed` or `Hybrid` caching without an `IDistributedCache`; register the provider, use the
configuration overload, or select `CacheMode.Memory`.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
