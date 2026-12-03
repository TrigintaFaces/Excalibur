---
sidebar_position: 8
title: Serialization
description: Message serialization options for JSON, MemoryPack, and custom formats
---

# Serialization

Dispatch supports multiple serialization formats for messages. Choose based on your needs for performance, interoperability, and debugging.

## Before You Start

- **.NET 10.0**
- Install the required package:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- For alternative serializers, install the provider package (e.g., `Excalibur.Dispatch.Serialization.MemoryPack`)
- Familiarity with [middleware concepts](./index.md) and [pipeline stages](../pipeline/index.md)

## Two-Layer Serialization Architecture

Dispatch uses two independent serialization layers. Understanding this distinction helps you choose the right configuration:

| Layer | Interface | What It Serializes | Default | Consumer Attributes Needed? |
|-------|-----------|-------------------|---------|---------------------------|
| **Event storage** | `IEventSerializer` | Your domain events (POCOs) | `JsonEventSerializer` (System.Text.Json) | No |
| **Envelope transport** | `ISerializer` + `IBinaryEnvelopeDeserializer` | Internal `OutboxEnvelope` / `InboxEnvelope` wrappers | None (JSON fallback) | No |

**How the layers work together:**

```
Your Event (plain POCO)
  → IEventSerializer.Serialize() → byte[] payload
    → wrapped in [MemoryPackable] OutboxEnvelope { Payload = byte[] }
      → ISerializer (MemoryPack) serializes the envelope → stored/transmitted
```

The envelope layer is an internal implementation detail. Your consumer event types never need `[MemoryPackable]`, `[MessagePackObject]`, or any serializer-specific attributes -- they remain plain POCOs regardless of which serializer you choose.

`AddDispatch()` auto-registers `JsonEventSerializer` as `IEventSerializer` via `TryAddSingleton`. Calling `services.AddMemoryPackSerializer()` registers MemoryPack for the envelope layer only -- `IEventSerializer` stays as JSON unless you explicitly override it.

## Serializers

| Serializer | Package | Best For |
|------------|---------|----------|
| System.Text.Json (default) | Built-in | Cross-language, debugging |
| MemoryPack | `Excalibur.Dispatch.Serialization.MemoryPack` | .NET-only binary communication; measure your payload |
| MessagePack | `Excalibur.Dispatch.Serialization.MessagePack` | Cross-language, compact |
| Protobuf | `Excalibur.Dispatch.Serialization.Protobuf` | Schema-based, gRPC compat |
| Avro | `Excalibur.Dispatch.Serialization.Avro` | Schema-based, Kafka/Hadoop |

## Configuration

### Default (System.Text.Json)

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// Default: JSON (System.Text.Json) is used for serialization.
// No extra configuration needed -- works with any POCO event type.
```

### JSON Value Preservation

`DispatchJsonSerializer` preserves non-null default values in its generic pooled,
string and `JsonElement` APIs: zero remains `0`, false remains `false`, an empty
GUID remains a JSON string, and default structs retain their serialized properties.
This corrects earlier generic serialization that emitted `null` for default value
types. Actual null references and nullable null values still serialize as JSON
`null`; the existing deserialization null/empty-payload policy is unchanged.

### JSON Serializer Lifetime

If you create a `DispatchJsonSerializer` directly, dispose it after all serialization
operations have completed. `Dispose()` releases its internally created writer pool
and retained per-thread buffers. A writer pool supplied to the constructor remains
owned by its caller and is not disposed by the serializer.

Keep cleanup under one owner. Repeated disposal is accepted, but a concurrent call
does not wait for another caller's cleanup to finish. Disposal must not race with
serialization. When a dependency-injection container owns the serializer, let that
container manage its lifetime instead of disposing a borrowed instance.

### Custom JSON Options

```csharp
services.AddJsonSerialization(options =>
{
    options.ConfigureSerializer = json =>
    {
        json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        json.WriteIndented = false;
        json.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        json.Converters.Add(new JsonStringEnumConverter());
    };
});
```

### MemoryPack

```bash
dotnet add package Excalibur.Dispatch.Serialization.MemoryPack
```

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// One call registers MemoryPack, adds it to the serializer registry, and sets it as current
services.AddMemoryPackSerializer();
```

:::info No attributes needed on your events

Consumer event types do **not** need `[MemoryPackable]` or any serializer-specific attributes. Only the internal envelope wrapper uses MemoryPack attributes. Your domain events remain plain POCOs.
:::

### MessagePack

```bash
dotnet add package Excalibur.Dispatch.Serialization.MessagePack
```

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// One call does everything: DI registration, serializer registry, set as current
services.AddMessagePackSerializer();
```

### Protobuf

```bash
dotnet add package Excalibur.Dispatch.Serialization.Protobuf
```

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// One call does everything: DI registration, serializer registry, set as current
services.AddProtobufSerializer();
```

See [Serialization Providers](serialization-providers.md) for detailed provider configuration including Avro, native options, and custom option overloads.

## Compression

### Enable Compression

Compression can be configured via serialization options:

```csharp
services.AddJsonSerialization(options =>
{
    options.ConfigureSerializer = json =>
    {
        // Configure compression settings on JSON options
        json.WriteIndented = false; // Compact output
    };
});

// Or configure compression at the transport level via the builder
services.AddDispatch(dispatch =>
{
    dispatch.UseKafka(kafka =>
    {
        kafka.CompressionType(CompressionType.Gzip);
    });
});
```

## Encryption

### Transport Encryption

The serializer does not encrypt message bodies, and neither does `MessageEncryptionMiddleware`: it refuses
to send a message that must be encrypted rather than send it in clear. See
[Message-level encryption](../security/encryption-architecture.md#messageencryptionmiddleware) for what
it guarantees. Registration:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    dispatch.UseMiddleware<MessageEncryptionMiddleware>();

    // Configure encryption via IConfiguration
    dispatch.UseSecurity(configuration);
});
```

### Field-Level Encryption

Field-level encryption uses the `[EncryptedField]` attribute on `byte[]` properties. For string data, serialize to bytes first:

```csharp
using Excalibur.Compliance;

public class CustomerProjection
{
    public string Id { get; set; }
    public string Name { get; set; }

    [EncryptedField]
    public byte[] SocialSecurityNumber { get; set; }

    [EncryptedField(Purpose = "pci-data")]
    public byte[] CreditCardData { get; set; }
}
```

See [Security](../security/encryption-architecture.md) for encryption architecture details.

## AOT Compatibility

### Source Generators

```csharp
// Enable source generation for AOT
[JsonSerializable(typeof(CreateOrderAction))]
[JsonSerializable(typeof(OrderCreatedEvent))]
public partial class AppJsonContext : JsonSerializerContext { }

services.AddJsonSerialization(options =>
{
    options.ConfigureSerializer = json =>
    {
        json.TypeInfoResolver = AppJsonContext.Default;
    };
});
```

### MemoryPack AOT

MemoryPack is AOT-friendly via source generation. The internal envelope uses `[MemoryPackable]`; your consumer event types do not need any attributes.

## Multi-Format Support

### Per-Transport Serialization

Use transport routing with the pluggable serialization system to route different message types to transports that use different serializers:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    dispatch.UseRouting(routing =>
    {
        routing.Transport
            // Kafka: high-volume events
            .Route<HighVolumeEvent>().To("kafka")
            // External API: interop events
            .Route<ExternalEvent>().To("http")
            .Default("rabbitmq");
    });
});

// Register the serializer you want for internal persistence
services.AddMessagePackSerializer();
```

## Custom Serializers

### Implementing ISerializer

```csharp ignore
using System.Buffers;
using Excalibur.Dispatch.Serialization;

public class CustomSerializer : ISerializer
{
    public string Name => "CustomFormat";
    public string Version => "1.0";
    public string ContentType => "application/x-custom";

    public void Serialize<T>(T value, IBufferWriter<byte> bufferWriter)
    {
        var bytes = CustomFormat.Serialize(value);
        bufferWriter.Write(bytes);
    }

    public T Deserialize<T>(ReadOnlySpan<byte> data)
    {
        return CustomFormat.Deserialize<T>(data);
    }

    public byte[] SerializeObject(object value, Type type)
    {
        return CustomFormat.Serialize(value, type);
    }

    public object DeserializeObject(ReadOnlySpan<byte> data, Type type)
    {
        return CustomFormat.Deserialize(data, type);
    }
}
```

### Registration

For custom serializers, use the `AddPluggableSerializer` extension method to register with the serializer registry:

```csharp
services.AddPluggableSerializer(200, new MyCustomSerializer(), setAsCurrent: true);
```

## Pool-Backed Serialization

`EventSerializerExtensions` provides pool-backed serialization APIs for `IEventSerializer`. Measure allocations for the complete operation and payload.

### When to Use

| Scenario | Recommendation |
|----------|----------------|
| High-volume event stores | Evaluate the extensions with the actual persistence workload |
| Event replay/projection | Evaluate the extensions with the actual replay workload |
| Standard message dispatch | Standard serializers sufficient |
| Cross-language systems | Use standard JSON |

### EventSerializerExtensions

Span-based overloads are extension methods on `IEventSerializer`:

```csharp
public static class EventSerializerExtensions
{
    // Serialize to pre-allocated span (pool-backed, low-allocation)
    public static int SerializeEvent(this IEventSerializer s, IDomainEvent evt, Span<byte> buffer);

    // Deserialize from span
    public static IDomainEvent DeserializeEvent(this IEventSerializer s, ReadOnlySpan<byte> data, Type type);

    // Get serialized size for buffer allocation
    public static int GetEventSize(this IEventSerializer s, IDomainEvent evt);
}
```

### Usage Pattern

```csharp
// 1. Get the serializer
var serializer = serviceProvider.GetRequiredService<IEventSerializer>();

// 2. Estimate buffer size
var size = serializer.GetEventSize(domainEvent);

// 3. Rent buffer from pool (pool-backed, low-allocation)
var buffer = ArrayPool<byte>.Shared.Rent(size);
try
{
    // 4. Serialize to rented buffer
    var written = serializer.SerializeEvent(domainEvent, buffer);

    // 5. Use the serialized data -- an event store takes it as EventData; the buffer must stay
    //    rented until the append completes
    var eventData = new EventData(domainEvent.EventId, MessageNameHelper.GetName(domainEvent.GetType()),
        domainEvent.OccurredAt, buffer.AsMemory(0, written), metadata: null);
    await eventStore.AppendAsync(aggregateId, aggregateType, [eventData], expectedVersion, ct);
}
finally
{
    // 6. Return buffer to pool
    ArrayPool<byte>.Shared.Return(buffer);
}
```

### SpanEventSerializer Implementation

The built-in `SpanEventSerializer` implements `IEventSerializer` and wraps the pluggable serialization infrastructure:

```csharp
// SpanEventSerializer delegates to the configured ISerializer
// Prefers the current/default serializer (JSON-first),
// falls back to MemoryPack only if no current serializer is configured
public SpanEventSerializer(ISerializerRegistry registry)
{
    _serializer = registry.GetCurrent().Serializer
        ?? registry.GetByName("MemoryPack")
        ?? registry.GetById(SerializerIds.MemoryPack);
}
```

### Performance Characteristics

| Operation | Standard byte[] API | Span-based Extensions |
|-----------|---------------------|----------------------|
| Serialization allocations | Measure the selected implementation and payload | Measure including pool misses, growth and payload allocations |
| Deserialization allocations | Measure the selected implementation and payload | Span input alone does not eliminate object allocations |
| GC behavior | Measure under the actual workload | Measure under the same workload |
| Selection | Check required API and ownership semantics | Check span/buffer lifetime and ownership semantics |

### Integration with Event Stores

```csharp
public class HighPerformanceEventStore : IEventStore
{
    private readonly IEventSerializer _serializer;

    public async Task AppendAsync(
        Guid streamId,
        IReadOnlyList<IDomainEvent> events,
        CancellationToken ct)
    {
        foreach (var evt in events)
        {
            var size = _serializer.GetEventSize(evt);
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                var written = _serializer.SerializeEvent(evt, buffer);
                await PersistAsync(streamId, buffer.AsSpan(0, written), ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
```

### Both APIs Available

`EventSerializerExtensions` adds Span-based methods alongside the core byte[] API:

```csharp
IEventSerializer serializer = ...;

// Span-based API via extension (pool-backed, low-allocation)
int written = serializer.SerializeEvent(evt, buffer.AsSpan());

// Core byte[] API (always available)
byte[] data = serializer.SerializeEvent(evt);
```

---

## Performance Comparison

The current benchmark refresh has not established a matched comparison across these serializers. Serializer rankings, payload-size ratios and whole-operation zero-allocation claims remain unverified. Pooling a buffer alone does not establish zero allocation for serialization, deserialization or the complete workflow.

Measure the same payload, representation, operation and runtime configuration before comparing results. Keep warmed throughput, cold-start and actual NativeAOT measurements separate.

### ZeroAlloc Benchmark Suite

For detailed benchmarks comparing ZeroAlloc vs JSON serialization, run:

```bash
cd benchmarks/Excalibur.Dispatch.Benchmarks
dotnet run -c Release --filter *SpanEventSerializer*
```

**Benchmark Categories:**
- JSON vs ZeroAlloc comparison (small and large events)
- Buffer pooling allocation verification
- Event sourcing scenarios (100-event replay/append)
- Round-trip benchmarks

See the [Performance Best Practices](../performance/messagecontext-best-practices.md) for detailed optimization guidance.

## Best Practices

| Scenario | Recommendation |
|----------|----------------|
| Event stores | Evaluate the serializer and API against the persisted payload and store workload |
| Event replay/projections | Measure deserialization with the actual replay and projection workload |
| .NET-only binary format | Consider MemoryPack; measure the required workload |
| Cross-language | System.Text.Json or MessagePack |
| Schema evolution | Protobuf |
| Debugging | System.Text.Json with WriteIndented |
| Large payloads | Enable compression |
| Sensitive data | Enable encryption |
| AOT deployment | MemoryPack or System.Text.Json with source gen |

## Next Steps

- [Transports](../transports/index.md) -- Transport-specific serialization
- [Middleware](index.md) -- Middleware pipeline
- [Event Sourcing](../event-sourcing/index.md) -- Event store integration

## See Also

- [Serialization Providers](serialization-providers.md) - Detailed provider configuration for MemoryPack, MessagePack, Protobuf, Avro, and pluggable serialization
- [Middleware Overview](index.md) - How serialization middleware fits into the Dispatch pipeline
