# Excalibur.Outbox.ElasticSearch

Elasticsearch implementation of the outbox pattern for Excalibur.

## Serialization and Native AOT

The store serializes the outbox document itself, with generated metadata, and sends and reads it
through the client's transport. The client supplies the connection, authentication and node pool;
its source serializer is not used for the outbox. The store therefore behaves the same with a client
this package builds (`NodeUri`, `NodeUris`, `CloudId`), a client you supply (`Client`,
`ClientFactory`, or one already registered), and a store you construct yourself, on a JIT host and
in a trimmed or Native AOT executable. Nothing has to be configured on the client.

The stored document is unchanged: camel-case names, null values omitted, numbers accepted from
strings on read, and a floating-point value written with a fractional part. Payload bytes,
claim and compare-and-swap requests, lease timing and retention are unchanged.

### Header values

Header values may be strings, booleans, numbers, dates and times, GUIDs, URIs, byte arrays, JSON
values (`JsonElement`, `JsonDocument`, `JsonNode`), and dictionaries, lists and arrays of those.
They are read back as `JsonElement`.

A header value of an application type depends on the host:

- Where reflection-based serialization is available, it is serialized by reflection.
- In a trimmed or Native AOT executable it needs generated metadata, which you supply. Without it
  the message is refused with a `NotSupportedException` naming the type, and nothing is stored.

Supply the metadata through the builder:

```csharp
using System;
using Excalibur.Outbox;
using Microsoft.Extensions.DependencyInjection;

public static class OutboxRegistration
{
    public static void Configure(IOutboxBuilder outbox) =>
        outbox.UseElasticSearch(es => es.NodeUri(new Uri("http://localhost:9200"))
            .SourceSerializer(ApplicationJsonContext.Default));
}
```

or, when you register or construct the store without the builder, through the options:

```csharp
using Excalibur.Outbox.ElasticSearch;
using Microsoft.Extensions.DependencyInjection;

public static class OutboxStoreRegistration
{
    public static void Configure(IServiceCollection services) =>
        services.AddElasticsearchOutboxStore(options =>
        {
            options.IndexName = "outbox";
            options.HeaderTypeInfoResolver = ApplicationJsonContext.Default;
        });
}
```

The metadata used above:

```csharp
using System.Text.Json.Serialization;

internal sealed class AuditHeader
{
    [JsonPropertyName("actor")]
    public string Actor { get; set; } = string.Empty;
}

[JsonSerializable(typeof(AuditHeader))]
internal sealed partial class ApplicationJsonContext : JsonSerializerContext;
```

A staged header may then contain `new AuditHeader { Actor = "worker-1" }`. Include every
application header type. The reader returns it as a structured `JsonElement`; it does not
reconstruct an `AuditHeader`.

### A client you supply

Pass it as it is. It needs no outbox-specific source serializer:

```csharp
using System;
using Elastic.Clients.Elasticsearch;
using Excalibur.Outbox;
using Microsoft.Extensions.DependencyInjection;

public static class BorrowedOutboxClientRegistration
{
    public static ElasticsearchClient CreateAndRegister(IOutboxBuilder outbox, Uri nodeUri)
    {
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(nodeUri));
        outbox.UseElasticSearch(es => es.Client(client));
        // Return the actual instance: its lifetime remains with the application, not the outbox.
        return client;
    }
}
```

`Client`, `ClientFactory` and pre-registered clients keep their exact instance and whatever source
serializer they were built with; the outbox does not replace or use it. Authenticated Elastic Cloud
connections should use a preconfigured client or factory with SDK credentials; `CloudId(string)`
supplies no credentials.

### Migrating

- `ElasticsearchOutboxSerializer` is removed. Delete the `sourceSerializer:` argument that called
  `ElasticsearchOutboxSerializer.Create` from your client settings. If you passed it application
  metadata, pass the same metadata to `SourceSerializer(...)` on the builder or to
  `ElasticsearchOutboxOptions.HeaderTypeInfoResolver`.
- Clients this package builds are now built with default settings. On a host with reflection-based
  serialization they no longer refuse an application-typed header that has no generated metadata;
  it is written by reflection, as it always was through a client you supplied.

### Evidence

`tests/harnesses/ConsumerTypeJsonAotProbe` publishes a Native AOT executable and runs it against a
real Elasticsearch. Mode `outbox` drives the store through the package's registration; mode
`outboxshared` drives it through a default client in a second executable that never references the
package's registration. Both stage, claim, complete, fail, dead-letter and read scheduled and failed
messages, and both check that an application-typed header without metadata is refused by name with
nothing stored. `tests/harnesses/ElasticsearchOutboxAotProbe` checks an application-typed header
with supplied metadata. Each runtime identifier needs its own publish and run; these checks do not
certify the reflection-based `EnqueueAsync`, polling-host startup or every provider feature.

## The index

The store creates its index, with this mapping, the first time it is needed: when the host starts
(both `UseElasticSearch` and `AddElasticsearchOutboxStore` register a start-up check), and otherwise
before the store's first write or search.

```json
{
  "mappings": {
    "dynamic": false,
    "properties": {
      "status": { "type": "integer" },
      "priority": { "type": "integer" },
      "retryCount": { "type": "integer" },
      "createdAt": { "type": "date" },
      "scheduledAt": { "type": "date" },
      "leaseExpiresAt": { "type": "date" },
      "nextAttemptAt": { "type": "date" },
      "sentAt": { "type": "date" },
      "lastAttemptAt": { "type": "date" },
      "headers": { "type": "object", "enabled": false }
    }
  }
}
```

Only the fields the store filters and sorts on are indexed. Everything else, headers included, is
stored in the document and returned on read, and is not indexed. Two messages may therefore carry
the same header name with different value types, and neither affects whether the other can be
staged. You cannot search the index by header, payload, destination, tenant or correlation
identifier; the store never does.

An index that already exists is checked against this mapping. If it differs (for example an index
Elasticsearch mapped dynamically for an earlier version of this package), the host fails to start
and every store operation throws `InvalidOperationException` naming the index, what differs and
what to do. Nothing is read from or written to it. Stored messages are not migrated, and you have
two choices:

- To keep the messages, create a new index with the mapping above, reindex into it, and set
  `IndexName` to it.
- Otherwise delete the index and let the store recreate it at start-up. Deleting it deletes every
  message in it, including staged messages that have not been sent; those are then never sent.

To choose shard, replica or lifecycle settings, create the index yourself with this mapping before
the host starts.

The check needs permission to read the index mapping, and to create the index when it does not
exist. If Elasticsearch cannot be reached when the host starts, a warning is logged, the host
starts, and the store repeats the check before its first write or search.

## A read that fails is an error

A search, count or read that Elasticsearch refuses or does not answer throws
`InvalidOperationException` carrying Elasticsearch's response. It is never reported as an empty
batch, a zero count, or a missing message. Searches are sent with
`allow_partial_search_results=false` and a count or cleanup that reports failed shards is refused,
so an answer that left out a shard is an error too. A claim (`GetUnsentMessagesAsync`) whose search fails
therefore throws; the outbox background service logs the failure, waits one polling interval and
polls again, so an outbox that cannot read its index reports errors instead of looking idle.
Completions (`MarkSentAsync`, `MarkFailedAsync`, `MarkDeadLetteredAsync`) report a message as not
found only when Elasticsearch answers that it is absent.

## Configuration set before the builder

`UseElasticSearch` applies only what you set through it (`IndexName`, `SourceSerializer`, the
connection). Options you configured earlier, for example with
`services.Configure<ElasticsearchOutboxOptions>(...)`, keep their values.

## Acquisition-scoped completion

Each successful lease CAS returns its locally minted opaque acquisition identity as `DispatcherId`.
Capture it before delivery. `IClaimScopedOutboxStore` guards success/failure/backoff;
`IClaimScopedDeadLetterableOutboxStore` guards dead-letter completion. A current GET can refuse a
missing, terminal or different claim at that read. Any actual mutation presents that version's
sequence number and primary term plus the captured claim to a script that checks exact live ownership
on the node. A version conflict retries without laundering the newer owner into the caller's identity.
Unknown responses or exhausted conflicts are not success. There is no post-write lookup to guess
whether the guarded transition applied.

Explicit `SequenceNumber` values round-trip as `Int64`. Older documents without this field read as
zero (unsequenced). The provider does not allocate sequence numbers or enforce delivery order.

Legacy process-only methods remain weaker. Process prefixes are encoded without the claim separator
so distinct configured IDs remain distinct; the opaque storage spelling is not a public parsing
contract. Retention, payload/header metadata and CAS semantics are retained. This does not advertise
distributed fencing or exactly-once external delivery. Native SDK metadata and real-server ownership
tests prove different scopes; both are required where applicable.

## Legacy enqueue and encrypted payload ownership

Legacy `IOutboxStore.EnqueueAsync` keeps Elasticsearch's canonical JSON payload serialization,
fresh row identity and propagated context headers. A destination set with `context.SetDestination(...)`
is now honored; otherwise the runtime message type name remains the destination. The context's
message ID does not replace the fresh outbox document ID. Tenant, correlation, causation and the
propagated header container are prepared before an awaited payload transform; request-local items
are not persisted.

This provider exposes `IOutboxPayloadTransformStore` through the owning store's `GetService`.
`AddOutboxEncryption` uses that mediated path for legacy enqueue, so the provider constructs its own
envelope and changes only payload bytes. The callback receives the exact canonical payload, prepared
tenant and supplied cancellation token once. Null output, callback faults, callback cancellation and
cancellation detected before acceptance do not issue an accepting index request. An empty transformed
payload is supported. Once indexing starts, cancellation or transport failure retains the existing
uncertain-outcome semantics; it is not a database transaction or a guarantee of rollback.

Before its first index await, staging encodes the payload into an owned immutable Base64 string and
serializes the document. That persisted snapshot keeps later callback-owned buffer mutations from
changing stored data; concurrent mutation during the synchronous handoff is unsupported. Encryption
produces ciphertext inside the existing Base64 document field; decorated reads decrypt it without
rewriting the stored ciphertext. A client you supplied and its source serializer remain unchanged.

Indexing still uses create-only document writes and the configured refresh policy. `WaitFor` remains
the default; this change does not add bulk acceptance, alter lease/CAS behavior, or change bounded
sent-document cleanup. The persisted document is serialized as described above. Legacy POCO enqueue
serializes the message payload by reflection, retains its trimming/dynamic-code warnings and is not
certified for NativeAOT by the document's generated metadata or by managed enqueue tests.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
