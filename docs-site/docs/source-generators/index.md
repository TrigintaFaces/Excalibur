---
sidebar_position: 12
title: Source Generators
description: AOT-compatible source generators for Dispatch
---

# Source Generators

Dispatch includes Roslyn source generators that support ahead-of-time (AOT) compilation. They analyze your code at compile time and produce explicit registrations and compiled adapters, replacing runtime assembly discovery for the covered types. Annotated metadata inspection can still occur during registration and handler activation. Verify your selected composition by publishing and running the native application.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch
  dotnet add package Excalibur.Dispatch  # includes the source generators
  ```
- Familiarity with [handlers](../handlers.md) and [dependency injection](../core-concepts/dependency-injection.md)

## Key Features

- **Compile-time service discovery** - No runtime assembly scanning
- **Full AOT support** - Compatible with .NET Native AOT publishing
- **Trimming safe** - Works with IL trimming without losing types
- **Opt-in design** - Only marked types are auto-registered

## Quick Start

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Microsoft.Extensions.DependencyInjection;

// Mark services for auto-registration
[AutoRegister]
public sealed class OrderHandler : IActionHandler<CreateOrderCommand>
{
    public ValueTask HandleAsync(
        CreateOrderCommand action,
        IMessageContext context,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

// In Program.cs
builder.Services.AddGeneratedServices();
```

## Documentation

| Topic | Description |
|-------|-------------|
| [Getting Started](getting-started.md) | Quick start guide with examples |
| [Architecture](../advanced/source-generators.md) | Deep dive into all generators |

## Available Generators

| Generator | Status | Purpose |
|-----------|--------|---------|
| `ServiceRegistrationSourceGenerator` | **Active** | Auto-registers `[AutoRegister]` types |
| `HandlerRegistrySourceGenerator` | Active | Handler discovery at compile time |
| `HandlerInvokerSourceGenerator` | Active | Zero-reflection handler invocation |
| `JsonSerializationSourceGenerator` | Active | AOT-compatible JSON serialization |
| And 6 more... | Active | See [full list](../advanced/source-generators.md) |

## Installation

```bash
dotnet add package Excalibur.Dispatch
```

The `[AutoRegister]` attribute is provided by `Excalibur.Dispatch.Abstractions`.

## See Also

- [Getting Started with Source Generators](./getting-started.md) — Quick start guide with detailed examples for each generator
- [Source Generators Deep Dive](../advanced/source-generators.md) — Architecture and internals of all available source generators
- [Native AOT Support](../advanced/native-aot.md) — Publishing Dispatch applications with Native AOT using source generators
