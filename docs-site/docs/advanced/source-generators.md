---
sidebar_position: 4
title: Source Generators
description: AOT-compatible source generators for Dispatch
---

# Source Generators

Dispatch includes Roslyn source generators that enable ahead-of-time (AOT) compilation and Native AOT support by generating explicit code at compile time instead of using runtime reflection.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Familiarity with [dependency injection](../core-concepts/dependency-injection.md) and [actions and handlers](../core-concepts/actions-and-handlers.md)

## Overview

### What Are Source Generators?

Source generators analyze code during compilation and emit additional C# source. They provide
generated alternatives for supported shapes; application compatibility and performance still require verification:

- **NativeAOT paths** - Publish and execute the configured application
- **Trimming metadata** - Verify required members survive the selected paths
- **Startup candidates** - Measure generated discovery and activation against the workload
- **Debuggable** - Generated code is visible and can be inspected

### Why Dispatch Uses Source Generators

| Benefit | Description |
|---------|-------------|
| **Generated dispatch paths** | Supported registrations and invokers are emitted at compile time |
| **Generated handler activation** | Typed property setters avoid runtime expression compilation on supported paths; measure total activation |
| **Call-site forwarding** | Supported calls preserve the selected dispatcher overload |
| **AOT deployment** | Native executables without JIT compilation |

### Generator Inventory

The principal generators bundled in the `Excalibur.Dispatch` package are:

| Generator | Purpose | Output File |
|-----------|---------|-------------|
| [`HandlerRegistrySourceGenerator`](#handlerregistrysourcegenerator) | Discovers handlers; registers their typed invokers; generates `AddDiscoveredHandlers()` | `GeneratedHandlerRegistrationExtensions.g.cs`, `GeneratedHandlerActivatorRegistrations.g.cs`, `PrecompiledDirectActionDispatch.g.cs` |
| [`DispatchActionExtensionGenerator`](#dispatchactionextensiongenerator) | Typed dispatch with `TResponse` inference | `TypedDispatchExtensions.g.cs` |
| [`HandlerInvokerSourceGenerator`](#handlerinvokersourcegenerator) | AOT-compatible handler/message invoker registrations | `HandlerInvokerRegistry.g.cs` |
| [`MessageTypeSourceGenerator`](#messagetypesourcegenerator) | Preserves discovered message types from trimming | `GeneratedMessageTypeRegistrations.g.cs` |
| [`MiddlewareDecompositionAnalyzer`](#middlewaredecompositionanalyzer) | Middleware analysis | `MiddlewareDecomposition.g.cs` |
| [`JsonSerializationSourceGenerator`](#jsonserializationsourcegenerator) | Message type metadata for AOT serialization | `DiscoveredMessageTypeRegistry.g.cs`, `DiscoveredMessageTypeMetadata.g.cs` |
| [`MessageResultExtractorGenerator`](#messageresultextractorgenerator) | AOT result factory (no reflection) | `ResultFactoryRegistry.g.cs` |
| [`ServiceRegistrationSourceGenerator`](#serviceregistrationsourcegenerator) | DI service registration | `GeneratedServiceCollectionExtensions.g.cs` |

The package ships further generators that this page does not walk through individually — cache-info
extraction, middleware invoker interception, projection tag resolution, event-store type mapping, fluent
and ahead-of-time validation, saga registration and metadata, and pipeline determinism analysis. For the
complete generator-to-output-file inventory, see
[Viewing Generated Code](viewing-generated-code.md#file-naming-conventions).

## Installation

```bash
dotnet add package Excalibur.Dispatch
```

The generators run automatically during compilation - no additional configuration required.

---

## Handler Generators

### HandlerRegistrySourceGenerator

Discovers supported accessible handler implementations at compile time and generates registration code,
including closed record classes and inherited handler interfaces.

**Discovers:**
- `IActionHandler<TMessage>` implementations
- `IActionHandler<TMessage, TResponse>` implementations
- `IEventHandler<TEvent>` implementations
- `IDocumentHandler<TDocument>` implementations

**Generated Output:**

```csharp
// PrecompiledDirectActionDispatch.g.cs (module initializer excerpt)
PrecompiledDirectDispatchRegistry.RegisterActionHandler<global::MyApp.CreateOrderCommand, global::MyApp.CreateOrderHandler>();
PrecompiledDirectDispatchRegistry.RegisterActionHandler<global::MyApp.GetOrderQuery, global::MyApp.GetOrderHandler, global::MyApp.OrderDto>();
PrecompiledDirectDispatchRegistry.RegisterEventHandler<global::MyApp.OrderCreated, global::MyApp.SendConfirmation>();
```

Each call publishes a complete invocation record for a (message, handler) pair, including the declared
result contract and an optional closed typed plan. Managed and Native AOT execution use the same record.
Equivalent generated repeats are idempotent; explicit manual registration remains authoritative.

The generator also emits a `GeneratedHandlerRegistrationExtensions` class with an `AddDiscoveredHandlers()` extension method on `IDispatchBuilder`. This is the **preferred AOT-safe registration path** — zero reflection, zero assembly scanning:

```csharp
services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
```

`AddDiscoveredHandlers()` replaces the reflection-based `AddHandlersFromAssembly()` for AOT scenarios.
Assembly scanning remains available for managed DI registration; the selected handlers still need
compiled invocation metadata. See [Native AOT](./native-aot.md) for details.

`AddDiscoveredHandlers()` is generated `internal` in each assembly that declares handlers, because a generated public member would change that assembly's public API without its author declaring it. When handlers live in a library, expose your own registration from that library and call the generated method inside it:

```csharp
public static class OrderingRegistration
{
    public static IDispatchBuilder AddOrderingHandlers(this IDispatchBuilder dispatch) => dispatch.AddDiscoveredHandlers();
}
```

Each supported, unambiguous handler pair also receives its compiled invocation at module load,
independent of DI registration, so the dispatcher uses the same plan under JIT and Native AOT.
Messages may be declared in a third assembly that does not reference the generator.

**Diagnostics:** `HND001` reports discovery count. `HND002` reports omitted ambiguous invocation pairs;
`HND003` reports an omitted response-less action handler whose message declares a response. Both omission
diagnostics explain the explicit invocation/DI composition remedy. Missing plans fail framework preflight.

---

### DispatchActionExtensionGenerator

Generates typed extension methods for `IDispatcher` dispatch operations, enabling `TResponse` type inference without explicit type arguments.

For each concrete type implementing `IDispatchAction<TResponse>`, the generator emits extension methods with the concrete message type as the parameter. C# overload resolution prefers these generated overloads because the concrete parameter type is more specific than `IDispatchAction<TResponse>`.

**Generated Output:**

```csharp
// TypedDispatchExtensions.g.cs
// The class name carries the assembly name, so two assemblies generating these
// extensions cannot collide. The class is internal: it is generated into your own
// assembly for your own call sites, and does not widen your public API surface.
internal static class TypedDispatchExtensions_MyAssembly
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ValueTask<MessageResult<OrderDto>> DispatchAsync(
        this IDispatcher dispatcher,
        GetOrderQuery message,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        return dispatcher.DispatchAsync<GetOrderQuery, OrderDto>(message, context, cancellationToken);
    }
}
```

**Benefits:**
- No explicit `<TMessage, TResponse>` type arguments needed at call sites
- Full compile-time type safety for response types
- Thin forwarding methods; actual inlining and overhead depend on the compiled call path

---

### HandlerInvokerSourceGenerator

Emits complete generated-origin registrations through `PrecompiledDirectDispatchRegistry` bridges.
Registrations are keyed by the handler and declared message contract, so one handler can implement
multiple message contracts, including explicit interface implementations. Ambiguous generated contracts
sharing the same pair are omitted from module initialization with a diagnostic naming the contracts.
Explicitly register the chosen invocation and its closed DI contract. Automatic discovery retains its
existing descriptor-selection policy; preflight validates the surviving entry against the invocation
record. Publishing a different response contract for an existing invocation pair fails before precedence.
Equivalent repeats do not replace manual registrations.

Register pairs during composition. Local dispatch uses the selected handler-registry contract. Direct
`HandlerInvoker`/`HandlerInvokerAot` calls use exact handler identity, then the exact message contract or a
unique most-specific assignable contract; incomparable choices are errors. Neither invoker constructs
code at runtime. Inaccessible/file-local and open
generic handler shapes cannot be emitted from a separate generated file. Make handler and message
types accessible or register an explicit accessible invoker; a successful build alone does not prove
that every runtime pair has a registration.

Framework action/event interfaces generate `ValueTask`/`ValueTask<T>` adapters and document interfaces
generate `Task` adapters. Explicit `HandlerInvokerRegistry.RegisterInvoker` also supports `Task<T>`;
the generator does not discover arbitrary task-returning methods. Regenerate consumers when updating
the framework: older generated calls through the manual API retain manual-origin precedence.

---

### MessageTypeSourceGenerator

Discovers eligible message types and emits a module initializer with a static initialization path.
The generated static constructor iterates the preserved type array and calls `PreserveType`, which
accesses constructors, properties and fields. This is runtime initialization, not an empty compile-time
operation. Verify the required members in the published application; `typeof` references alone do
not establish preservation of every member.

**Generated Output:**

```csharp
// GeneratedMessageTypeRegistrations.g.cs
namespace Excalibur.Dispatch.Generated;

internal static class GeneratedMessageTypeRegistrations
{
    // Simplified excerpt; inspect emitted annotations and preservation code in the generated file.
    private static readonly Type[] PreservedMessageTypes = [
        typeof(MyApp.Orders.GetOrderQuery),
        typeof(MyApp.Orders.PlaceOrderCommand),
    ];

    static GeneratedMessageTypeRegistrations()
    {
        foreach (var type in PreservedMessageTypes)
        {
            PreserveType(type);
        }
    }

    private static void PreserveType(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type type)
    {
        _ = type.GetConstructors();
        _ = type.GetProperties();
        _ = type.GetFields();
    }

    [ModuleInitializer]
    public static void Initialize() { } // Static initialization runs before this method.
}
```

**Use Cases:**
- Keep message types reachable in trimmed and Native AOT builds
- Preserve the members a serializer reaches reflectively

To *query* handler registrations at runtime, resolve `IHandlerRegistry` from the service provider and use
`TryGetHandler(Type messageType, out IHandlerRegistryEntry entry)` or `GetAll()`. The registry is the
supported public surface for introspection; the metadata class emitted by
[`HandlerRegistrySourceGenerator`](#handlerregistrysourcegenerator) is an internal implementation detail
that populates it and is not callable from consumer code.

```csharp
var registry = serviceProvider.GetRequiredService<IHandlerRegistry>();

if (registry.TryGetHandler(typeof(GetOrderQuery), out var entry))
{
    Console.WriteLine(entry.HandlerType);
}

foreach (var registration in registry.GetAll())
{
    Console.WriteLine(registration.MessageType);
}
```

---

## Pipeline Generators

### MiddlewareDecompositionAnalyzer

Analyzes middleware implementations to determine if they can be decomposed into Before/After phases for static inlining.

**Analyzes:**
- Statement position relative to `next()` call
- State variables crossing the `next()` boundary
- Control flow patterns (try/catch/finally, using)

**Generated Output:**

```csharp
// MiddlewareDecomposition.g.cs
file static class MiddlewareDecompositionMetadata
{
    private static readonly FrozenDictionary<Type, DecompositionInfo> _decompositions;

    public static bool IsDecomposable<TMiddleware>();
    public static bool IsDecomposable(Type middlewareType);
    public static DecompositionInfo? GetInfo(Type middlewareType);

    public static int TotalCount => 5;
    public static int DecomposableCount => 3;
}

file readonly record struct DecompositionInfo(
    bool IsDecomposable,
    bool HasBeforePhase,
    bool HasAfterPhase,
    bool HasTryCatch,
    bool HasFinally,
    bool HasUsing,
    bool CanShortCircuit,
    int StateVariableCount,
    string? NonDecomposableReason);
```

**Non-Decomposable Patterns:**
- Multiple `next()` calls (retry patterns)
- `next()` inside loops
- `next()` inside runtime-dependent conditionals
- Missing `next()` call

---

## Serialization Generators

### JsonSerializationSourceGenerator

Generates a type inventory for eligible discovered `IDispatchMessage` types. Supply their JSON
serialization contracts in an application `JsonSerializerContext`; the inventory is not those contracts.

**Discovers:**
- All concrete (non-abstract, non-generic, public) types implementing `IDispatchMessage`

**Generated Output:**

```csharp
// DiscoveredMessageTypeMetadata.g.cs
internal static class DiscoveredMessageTypeMetadata
{
    /// <summary>
    /// Gets all discovered concrete message types (compile-time).
    /// </summary>
    public static IReadOnlyList<Type> MessageTypes { get; } = ImmutableArray.Create(new Type[]
    {
        typeof(CreateOrderCommand),
        typeof(GetOrderQuery),
        typeof(OrderCreatedEvent),
    });

    /// <summary>
    /// Checks whether a given type is a discovered message type.
    /// </summary>
    public static bool IsMessageType(Type type)
    {
        return type switch
        {
            Type t when t == typeof(CreateOrderCommand) => true,
            Type t when t == typeof(GetOrderQuery) => true,
            Type t when t == typeof(OrderCreatedEvent) => true,
            _ => false
        };
    }
}
```

Use the inventory to identify application types needing explicit `[JsonSerializable]` declarations.
Configure the serializer to use the resulting application `JsonSerializerContext`.

**Type Filtering:** Abstract types, open generic types, and non-public/nested types are automatically excluded.

**Diagnostic:** `JSON001` - Reports discovered message type count during compilation.

---

### MessageResultExtractorGenerator

Generates closed result-factory registrations for discovered response types. The generated module initializer calls `ResultFactoryRegistry.RegisterFactory<TResult>()`, so result creation does not require runtime generic factory construction.

**Discovers:**
- Closed response types from `IDispatchAction<TResult>` implementations
- Return types from `IActionHandler<TAction, TResult>` implementations

**Generated Output:**

```csharp
using System.Runtime.CompilerServices;
using Excalibur.Dispatch.Delivery.Handlers;

// ResultFactoryRegistry.g.cs (representative output)
internal static class GeneratedResultFactoryRegistrations
{
    [ModuleInitializer]
    public static void Initialize()
    {
        ResultFactoryRegistry.RegisterFactory<Guid>();
        ResultFactoryRegistry.RegisterFactory<OrderDto>();
    }
}

public sealed record OrderDto(Guid Id);
```

This result-only registry supplies declared-response factories for custom and remote execution paths. Local handler execution uses the result contract in the invocation record captured before handler effects. Neither path discovers a factory from the returned object's runtime type.

---

## DI Registration Generator

### ServiceRegistrationSourceGenerator

Generates DI registration code for types marked with `[AutoRegister]` attribute.

**Quick Start:**

```csharp
using Excalibur.Dispatch;

// Mark services for auto-registration
[AutoRegister]
public sealed class OrderHandler : IActionHandler<CreateOrderCommand>
{
    // IActionHandler<T> returns ValueTask; the framework handles result wrapping.
    public ValueTask HandleAsync(CreateOrderCommand message, IMessageContext context, CancellationToken ct)
        => ValueTask.CompletedTask;
}

public sealed record CreateOrderCommand(Guid Id) : IDispatchAction;
```

Call `builder.Services.AddGeneratedServices()` in the application startup code to use the generated registration.

**The `[AutoRegister]` Attribute:**

```csharp
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AutoRegisterAttribute : Attribute
{
    public ServiceLifetime Lifetime { get; set; } = ServiceLifetime.Scoped;
    public bool AsSelf { get; set; } = true;
    public bool AsInterfaces { get; set; } = true;
}
```

**Usage Examples:**

```csharp
// Default: Scoped, registered as self AND all interfaces
[AutoRegister]
public class MyService : IFirst, ISecond { }
// Generates:
//   services.AddScoped<MyService>();
//   services.AddScoped<IFirst, MyService>();
//   services.AddScoped<ISecond, MyService>();

// Singleton lifetime
[AutoRegister(Lifetime = ServiceLifetime.Singleton)]
public class CacheService : ICacheService { }

// Interfaces only (no concrete type registration)
[AutoRegister(AsSelf = false)]
public class MultiImpl : IReader, IWriter { }
```

**Generated Output:**

```csharp
// GeneratedServiceCollectionExtensions.g.cs
namespace Microsoft.Extensions.DependencyInjection;

internal static class GeneratedServiceCollectionExtensions
{
    public static IServiceCollection AddGeneratedServices(this IServiceCollection services)
    {
        services.AddScoped<global::MyApp.MyService>();
        services.AddScoped<global::MyApp.IFirst, global::MyApp.MyService>();
        services.AddScoped<global::MyApp.ISecond, global::MyApp.MyService>();
        return services;
    }

    public static int GeneratedServiceCount => 1;
}
```

**Interface Discovery:** Uses `AllInterfaces` (not just `Interfaces`) to discover handler interfaces from base types. A handler inheriting from `BaseHandler<T>` that implements `IActionHandler<T>` will have the interface registration generated automatically. System namespaces (`System`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Hosting`) are excluded from interface discovery.

**Diagnostics:**
- `SRG001` - Reports discovered services during compilation
- `SRG002` - Warning when `[AutoRegister(AsInterfaces=true)]` is used but no discoverable interfaces are found

---

## Viewing Generated Code

See [Viewing Generated Code](./viewing-generated-code.md) for IDE-specific instructions.

**Quick MSBuild Configuration:**

```xml
<PropertyGroup>
    <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
    <CompilerGeneratedFilesOutputPath>$(BaseIntermediateOutputPath)\GeneratedFiles</CompilerGeneratedFilesOutputPath>
</PropertyGroup>
```

Generated files appear in `obj/GeneratedFiles/Excalibur.Dispatch.SourceGenerators/`.

---

## Integration Testing with CSharpGeneratorDriver

The scoped integration tests below use `CSharpGeneratorDriver` to compile source and inspect
generated output. They do not establish coverage of every generator or application shape.

### Test Pattern

```csharp
[Fact]
public void HandlerRegistry_EmitsNoRegistryOrMetadataClassThatNothingCalls()
{
    const string source = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Excalibur.Dispatch;

        namespace TestApp
        {
            public class CreateOrderCommand : IDispatchAction<Guid> { }
            public sealed class CreateOrderHandler : IActionHandler<CreateOrderCommand, Guid>
            {
                public ValueTask<Guid> HandleAsync(CreateOrderCommand message, IMessageContext context, CancellationToken cancellationToken)
                    => ValueTask.FromResult(Guid.Empty);
            }
        }
        """;

    var result = RunGenerator<HandlerRegistrySourceGenerator>(source);

    result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    result.GeneratedTrees.ShouldNotBeEmpty();

    var generatedFiles = result.GeneratedTrees
        .Select(t => Path.GetFileName(t.FilePath)).ToList();
    generatedFiles.ShouldContain("PrecompiledDirectActionDispatch.g.cs");
    generatedFiles.ShouldContain("GeneratedHandlerRegistrationExtensions.g.cs");
}
```

Tests use **semantic assertions** (verify generated files exist, output contains expected signatures, code compiles without errors) rather than snapshot testing of exact text, which is brittle against whitespace and ordering changes.

### Coverage

| Generator | Example test focus |
|-----------|--------------------|
| HandlerRegistrySourceGenerator | ResolveHandlerType, CreateHandler, AddDiscoveredHandlers, multiple handlers |
| JsonSerializationSourceGenerator | MessageTypeMetadata, type filtering, abstract/generic exclusion |
| MessageResultExtractorGenerator | ResultFactoryRegistry, factory methods, ExtractReturnValue |
| ServiceRegistrationSourceGenerator | AutoRegister, AllInterfaces, SRG002 diagnostic |

See `tests/unit/Excalibur.Dispatch.SourceGenerators.Tests/Generators/Integration/CSharpGeneratorDriverIntegrationShould.cs` for the full test suite.

---

## Troubleshooting

### Generator Not Running

**Symptoms:** No generated files, handlers not discovered

**Solutions:**
1. Ensure the `Excalibur.Dispatch` package is referenced
2. Clean and rebuild the solution
3. Check for analyzer errors in build output
4. Verify handler interfaces are from `Excalibur.Dispatch.Delivery`

### Duplicate Registration Errors

**Symptoms:** `InvalidOperationException: Service already registered`

**Solutions:**
1. Check for manual registration of the same type
2. Remove `[AutoRegister]` if manually registering
3. Use `services.TryAdd*` for conditional registration

### AOT/Trimming Warnings

**Symptoms:** `IL2026` or `IL2104` warnings with Native AOT

**Solutions:**
1. Review each diagnostic and any internal suppression; a suppression does not prove application compatibility
2. For custom code, add `[DynamicallyAccessedMembers]` to reflection-heavy methods
3. Test with `PublishAot=true` during development

---

## Best Practices

### 1. Keep Messages in Separate Assemblies

Dedicated message assemblies are one organization option; measure build and runtime effects:

```
MyApp.Messages/          # Message types
MyApp.Handlers/          # Handler implementations
MyApp.Api/               # Application host
```

### 2. Measure the Configured Pipeline

Call-site forwarding does not eliminate middleware delegate allocation. Measure the actual middleware
set, handler activation, terminal delegate lifetime and message workload. Include cold construction
and steady-state execution, and validate the Native AOT executable separately from managed runs.

### 3. Verify Generated Output

During development, enable `EmitCompilerGeneratedFiles` and inspect the output to understand what's being generated.

### 4. Combine with Auto-Freeze

Generated registrations can participate in selected [auto-freeze](../performance/auto-freeze.md)
paths. Complete intended registration before freezing, verify the resulting status, and measure the workload.

---

## Related Documentation

- [Native AOT](./native-aot.md) - Complete Native AOT compilation guide
- [Viewing Generated Code](./viewing-generated-code.md) - IDE setup and file locations
- [Performance Overview](../performance/index.md) - Performance optimization guide
- [Auto-Freeze](../performance/auto-freeze.md) - Automatic cache optimization
- [Handlers](../handlers.md) - Handler implementation patterns
- [Deployment](./deployment.md) - AOT deployment considerations

## See Also

- [Source Generators Getting Started](../source-generators/getting-started.md) — Step-by-step setup guide for enabling source generators in your project
- [Native AOT](./native-aot.md) — Complete Native AOT compilation guide using source generators
- [Dependency Injection](../core-concepts/dependency-injection.md) — DI registration patterns including AutoRegister integration
- [Viewing Generated Code](./viewing-generated-code.md) — How to inspect generated output in Visual Studio, Rider, and VS Code
