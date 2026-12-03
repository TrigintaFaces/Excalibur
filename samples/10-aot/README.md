# 10 - Native AOT

Demonstrates Native AOT compilation with Excalibur.Dispatch using source generators for zero-reflection handler resolution, JSON serialization, and result creation.

## Projects

| Project | Description |
|---------|-------------|
| [HelloAot](HelloAot/) | **Start here.** One event, one handler, published as Native AOT with the generated registration: the smallest thing you can publish and run |
| [Excalibur.Dispatch.Aot.Sample](Excalibur.Dispatch.Aot.Sample/) | Full AOT sample with `PublishAot=true`, source-generated handlers, and `JsonSerializerContext` |
| [Excalibur.Dispatch.Scheduling.Aot.Sample](Excalibur.Dispatch.Scheduling.Aot.Sample/) | Public scheduled action and document delivery with source-generated metadata, tenant and correlation preservation, and NativeAOT runtime checks |

## What You'll Learn

- Configuring `PublishAot=true` and `TrimMode=full`
- Using `[AutoRegister]` for compile-time handler discovery
- Creating `JsonSerializerContext` for AOT-safe serialization
- Verifying zero IL2xxx/IL3xxx warnings

## Prerequisites

- .NET 10.0 SDK (or latest)
- `Excalibur.Dispatch.SourceGenerators` package referenced

## Quick Start

```bash
cd Excalibur.Dispatch.Aot.Sample
dotnet publish -c Release
./bin/Release/net10.0/publish/Excalibur.Dispatch.Aot.Sample
```

## Related Docs

- [Native AOT Guide](../../docs-site/docs/advanced/native-aot.md)
- [AOT Compatibility Matrix](../../docs-site/docs/advanced/aot-compatibility.md)
- [Source Generators](../../docs-site/docs/advanced/source-generators.md)
