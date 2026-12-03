---
sidebar_position: 9
title: Serialization Providers
description: Dedicated setup guides for MemoryPack, MessagePack, Protobuf, and Avro serialization providers.
---

# Serialization Providers

Dispatch supports pluggable serialization via dedicated provider packages. Each provider registers itself with a single DI call that handles everything: DI registration, serializer registry entry, and setting the serializer as current.

For an overview of all serialization options, see [Serialization](./serialization.md).

## Before You Start

- **.NET 10.0**
- Install the core package plus your chosen provider:
  ```bash
  dotnet add package Excalibur.Dispatch
  dotnet add package Excalibur.Dispatch.Serialization.MemoryPack  # or MessagePack / Protobuf / Avro
  ```
- Familiarity with [serialization overview](./serialization.md) and [middleware concepts](./index.md)

:::tip Two-layer architecture

Dispatch has two independent serialization layers: **event storage** (`IEventSerializer` -- JSON by default) and **envelope transport** (`ISerializer`). The providers below configure the envelope layer. Your domain events stay as plain POCOs -- no serializer-specific attributes needed. See [Serialization Architecture](./serialization.md#two-layer-serialization-architecture) for details.
:::

## When to Choose Each Provider

| Provider | Package | Binary | Schema | Cross-Language |
|----------|---------|--------|--------|---------------|
| System.Text.Json | Built-in | No (JSON) | No | Yes |
| **MemoryPack** | `Excalibur.Dispatch.Serialization.MemoryPack` | Yes | No | .NET only |
| **MessagePack** | `Excalibur.Dispatch.Serialization.MessagePack` | Yes | Optional | Yes |
| **Protobuf** | `Excalibur.Dispatch.Serialization.Protobuf` | Yes | Required (.proto) | Yes |
| **Avro** | `Excalibur.Dispatch.Serialization.Avro` | Yes | Required | Yes |

Performance depends on the payload and complete serialization API. This table
describes format capabilities, not a measured speed or allocation ranking.

**Decision guide:**
- **.NET-only binary communication** -> Consider MemoryPack and measure the actual workload
- **Cross-language, compact binary** -> MessagePack
- **Schema evolution, gRPC integration** -> Protobuf
- **Hadoop/Kafka ecosystem** -> Avro
- **Debugging, human-readable** -> System.Text.Json (default)

---

## System.Text.Json with generated metadata

For a NativeAOT or trimmed payload codec, use the framework's explicit metadata factory and existing
pluggable registration:

```csharp
using Excalibur.Dispatch.Serialization;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Serialization;

public static class GeneratedPayloadSerializerRegistration
{
    public static void Configure(IServiceCollection services)
    {
        services.AddPluggableSerializer(
            SerializerIds.SystemTextJson,
            SystemTextJsonSerializer.Create(AppJsonSerializerContext.Default),
            setAsCurrent: true);
    }
}

public sealed record ApplicationPayload(string Value);

[JsonSerializable(typeof(ApplicationPayload))]
internal partial class AppJsonSerializerContext : JsonSerializerContext;
```

`AppJsonSerializerContext` is your application's source-generated context. Include every payload and
runtime-polymorphic type that your messages can reach. The codec asks that context for metadata, uses the
returned `JsonTypeInfo` overloads, and fails loudly when metadata is missing. It does not fall back to
reflection or replace a declared generic type with an unrelated concrete type. Forwarding contexts that
return another generated context's metadata are supported; that metadata's options control formatting,
converters and serialization behavior. Your supplied contexts and converters must themselves support
NativeAOT; passing an arbitrary custom context does not certify its implementation.

The existing `SystemTextJsonSerializer()` and options constructor, and default `RegisterSystemTextJson()`
shortcut, remain reflection-capable opt-ins with trimming/dynamic-code warnings. Mutable options passed
to the legacy options constructor are snapshotted at construction, so configure them first: later caller
mutations do not change the codec. The caller's options are not modified or frozen. Already-readonly
options retain their identity so context-bound metadata stays usable. Existing bytes, magic-byte payload
framing, null/error policy and stream/async extension APIs remain available.

### Generated event metadata values

For an event metadata dictionary, `EventSerializationDefaults.SerializeMetadataWithResolver(metadata,
options)` resolves each non-null value by its actual runtime type. Set `options.TypeInfoResolver` to your
generated context or forwarding resolver and freeze the options before use. Include every runtime value
and nested type in the context; configure generated string-enum metadata when preserving the canonical
string-enum representation.

Dictionary keys and explicit null entries are preserved. Valid metadata forwarded from another generated
context is supported; that child metadata controls nested values and converters. Missing runtime metadata
throws instead of falling back to reflection, and metadata returned for the wrong type is rejected.
These helper semantics are separate from a provider's configuration and Stage API; follow the provider's
documented setup for integrating generated metadata into storage.

## MemoryPack

Source-generated binary serialization for .NET-to-.NET communication. Span-based
input does not guarantee zero allocations when materializing messages. The
repository report `docs/performance/memorypack-2026-10-16.md` records nonzero
framework-envelope allocations and unresolved failures; it establishes no universal
speed or payload-size ranking. See the [performance overview](../performance/index.md)
for the current refresh's limits.

### Installation

```bash
dotnet add package Excalibur.Dispatch.Serialization.MemoryPack
```

### Registration

```csharp
using Microsoft.Extensions.DependencyInjection;

// One call does everything: registers ISerializer, IBinaryEnvelopeDeserializer,
// adds MemoryPack to the serializer registry, and sets it as current.
services.AddMemoryPackSerializer();
```

:::info No attributes needed on your events

Consumer event types do **not** need `[MemoryPackable]` or any serializer-specific attributes. Only the internal envelope wrapper uses MemoryPack attributes. Your domain events remain plain POCOs.
:::

### Considerations

- .NET-only -- cannot be deserialized by non-.NET consumers
- Ideal for internal event store serialization where all consumers are .NET
- `AddMemoryPackSerializer` carries no trimming or AOT annotation: both the generic and type-keyed paths
  resolve the formatter MemoryPack registered for the type. A type with no registered formatter fails at
  run time, so verify Native AOT with your concrete payload types.

---

## MessagePack

Efficient binary serialization with cross-language support. Produces compact payloads while remaining readable by non-.NET consumers.

### Installation

```bash
dotnet add package Excalibur.Dispatch.Serialization.MessagePack
```

### Registration

```csharp
// One call does everything: DI registration, serializer registry, set as current
services.AddMessagePackSerializer();
```

With custom MessagePack options:

```csharp
services.AddMessagePackSerializer(
    MessagePackSerializerOptions.Standard
        .WithCompression(MessagePackCompression.Lz4BlockArray));
```

### Considerations

- Cross-language compatible (C#, Java, Python, Go, JavaScript)
- LZ4 compression option for further size reduction
- **Not trim- or Native-AOT-compatible.** MessagePack resolves formatters with runtime code generation, so `AddMessagePackSerializer` carries `RequiresUnreferencedCode` and `RequiresDynamicCode` and a trimmed or Native AOT publish warns where you call it. Passing options built only from the resolver that MessagePack-CSharp's source generator emits (`new MessagePackSerializerOptions(CompositeResolver.Create(BuiltinResolver.Instance, GeneratedMessagePackResolver.Instance))`) keeps your `[MessagePackObject]` types off the runtime-generated formatters, but it does not make the package AOT-clean: MessagePack-CSharp 3.x itself raises trim and AOT warnings from code the trimmer cannot remove, whichever resolver you pass. For a compact format under Native AOT, use MemoryPack or System.Text.Json with generated metadata.
- Key-based format enables schema evolution (add new fields with new keys)
- **Secure by default:** when registered without explicit options, the provider deserializes in `MessagePackSecurity.UntrustedData` mode — MessagePack-CSharp's guidance for off-process input (transport/inbox payloads), which guards against hostile data (e.g. deep-nesting / hash-collision attacks). A caller that supplies explicit `MessagePackSerializerOptions` owns its own security profile, so include `.WithSecurity(MessagePackSecurity.UntrustedData)` if you build options by hand for untrusted input.

---

## Protobuf

Google Protocol Buffers serialization for schema-based contracts and gRPC interoperability.

### Installation

```bash
dotnet add package Excalibur.Dispatch.Serialization.Protobuf
```

### Registration

```csharp
// One call does everything: DI registration, serializer registry, set as current
services.AddProtobufSerializer();
```

With custom options:

```csharp
services.AddProtobufSerializer(opts =>
{
    opts.WireFormat = ProtobufWireFormat.Json; // default: Binary
});
```

For a trimmed or Native AOT host, register the descriptors of the generated message types you serialize.
Each parser is then taken from its descriptor, so no generated type is inspected by reflection, and the
registration carries no trimming annotation. A type you did not list is refused:

```csharp
services.AddProtobufSerializer([OrderCreatedEvent.Descriptor, OrderShippedEvent.Descriptor]);
```

The overloads without descriptors read each type's static `Parser` and `Descriptor` properties by
reflection, so they carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`.

### Schema Definition

Define messages in `.proto` files:

```protobuf
syntax = "proto3";
package dispatch.events;

message OrderCreatedEvent {
  string event_id = 1;
  string aggregate_id = 2;
  int32 version = 3;
  string occurred_at = 4;
  string event_type = 5;
  map<string, string> metadata = 6;

  string product_name = 7;
  double price = 8;
}
```

### Considerations

- Schema-first contract definition
- Strong versioning and backward compatibility guarantees
- Native gRPC transport compatibility
- Requires `.proto` file management and code generation
- Supports both binary (default) and JSON wire formats via `ProtobufSerializationOptions.WireFormat`

---

## Avro

Apache Avro serialization for schema-based data exchange, commonly used in Kafka and Hadoop ecosystems.

### Installation

```bash
dotnet add package Excalibur.Dispatch.Serialization.Avro
```

### Registration

```csharp
// One call does everything: DI registration, serializer registry, set as current
services.AddAvroSerializer();
```

With custom options:

```csharp
services.AddAvroSerializer(opts =>
{
    opts.BufferSize = 8192; // default: 4096
});
```

### Considerations

- Schema-based contract definition
- Reader and writer must share the same schema -- this serializer does not perform Avro writer-schema resolution (schema evolution). Every payload is framed with the Avro single-object-encoding header (writer-schema fingerprint); on a writer/reader schema skew, or a payload missing the header, deserialization **fails closed** with `SchemaMismatchException` rather than positionally mis-decoding against the wrong schema
- Well suited to Kafka and Hadoop pipelines; for Confluent Schema Registry integration (schema IDs, compatibility modes) use the Kafka transport's `UseConfluentSchemaRegistry()` -- see [Kafka Schema Registry](../transports/kafka-schema-registry.md)
- Configurable buffer size for encoding operations (default: 4096 bytes)
- **Not trim- or Native-AOT-compatible.** Apache.Avro parses schemas with Newtonsoft.Json and its `SpecificDatumReader` resolves record types by name and creates them by reflection, even for records generated with `avrogen`, so `AddAvroSerializer` carries `RequiresUnreferencedCode` and `RequiresDynamicCode` and a trimmed or Native AOT publish warns where you call it.

---

## Mixing Serializers

You can register multiple serializers -- the last one registered wins as the "current" serializer for new writes. Old data remains readable via its magic byte regardless of which serializer is current.

```csharp
// MemoryPack for an internal .NET event store
services.AddMemoryPackSerializer();

// If you later switch, old MemoryPack data is still readable
// because the magic byte tells the system which deserializer to use.
```

## See Also

- [Serialization Overview](./serialization.md) -- Core serialization concepts
- [Transports](../transports/index.md) -- Transport-level serialization configuration
