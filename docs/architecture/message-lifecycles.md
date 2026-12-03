# Message Lifecycles, Reliability, and CloudEvents Guidance

The diagrams and runbooks on this page capture the canonical end-to-end flows that Dispatch and
Excalibur must satisfy. Each sequence explicitly tracks the `DeadlineUtc` timeout budget so that
middleware authors and transport adapters can verify propagation guarantees alongside standard
correlation identifiers.

```
Excalibur Hosting / Compliance  →  Excalibur.Domain / EventSourcing
                                        ↓
                                 Excalibur.Dispatch.Abstractions
                                        ↓
                                     Dispatch
```

See the [Dispatch ↔ Excalibur Boundary Guide](dispatch-excalibur-boundary.md) for the full capability map.

## Dispatch → Outbox → Broker

```mermaid
sequenceDiagram
    autonumber
    participant Handler as Action Handler
    participant Dispatcher as IDispatcher
    participant Outbox as Excalibur Outbox
    participant Broker as Message Broker
    participant Consumer as Downstream Consumer

    Handler->>Dispatcher: Invoke(message, deadline)
    note right of Dispatcher: DeadlineUtc copied to envelope metadata
    Dispatcher->>Outbox: Persist envelope + DeadlineUtc
    Outbox-->>Dispatcher: Ack persisted with stored DeadlineUtc
    Dispatcher->>Broker: Publish envelope (DeadlineUtc, CorrelationId, TenantId)
    Broker-->>Consumer: Deliver envelope with untouched DeadlineUtc
    Consumer->>Consumer: Apply timeout budget to handler pipeline
```

**Key guarantees**

- The dispatcher records the deadline alongside causation/correlation identifiers before any IO.
- The outbox includes the persisted `DeadlineUtc` in its durable record and does not rewrite it on
  replay.
- Transports copy timeout metadata to protocol-specific headers (`x-dispatch-deadline` for AMQP,
  `ce-deadlineutc` for CloudEvents) so consumers can enforce residual budget.

## Inbox Dedupe → Dispatcher

```mermaid
sequenceDiagram
    autonumber
    participant Broker as Message Broker
    participant Inbox as Inbox Receiver
    participant Dedupe as Deduplication Store
    participant Dispatcher as IDispatcher
    participant Handler as Registered Handler

    Broker-->>Inbox: Deliver envelope (DeadlineUtc)
    Inbox->>Dedupe: Check messageId, DeadlineUtc
    alt First delivery
        Dedupe-->>Inbox: Miss (record DeadlineUtc + attempt count)
        Inbox->>Dispatcher: Execute envelope (DeadlineUtc forwarded)
        Dispatcher->>Handler: Invoke(message, CancellationToken linked to DeadlineUtc)
    else Duplicate delivery
        Dedupe-->>Inbox: Hit with persisted DeadlineUtc
        Inbox->>Dispatcher: Skip execution, extend lock if residual budget > 0
    end
```

**Key guarantees**

- Deduplication records store the canonical timeout so redeliveries never expand the budget.
- The dispatcher links `CancellationToken` instances to the `DeadlineUtc` so middleware observes a
  consistent deadline.
- Inbox lock renewal honours the remaining budget; once the deadline expires the message flows to the
  poison queue with the original timeout metadata intact.

## Saga Transitions & Timeout Budget Propagation

```mermaid
sequenceDiagram
    autonumber
    participant Scheduler as Saga Scheduler
    participant Saga as Saga Instance
    participant Outbox as Excalibur Outbox
    participant Dispatcher as IDispatcher
    participant Handler as Saga Handler

    Scheduler->>Saga: Trigger timeout event (DeadlineUtc from saga state)
    Saga->>Outbox: Enqueue compensation command (inherits DeadlineUtc)
    Outbox-->>Dispatcher: Replay command with stored DeadlineUtc
    Dispatcher->>Handler: Invoke compensation logic (DeadlineUtc forwarded)
    Handler->>Saga: Persist new state + next DeadlineUtc
    note right of Saga: Timeout budget tightened for every retry
```

**Key guarantees**

- Timeout budgets are part of the saga state machine and propagate to downstream commands.
- Compensation and replay flows cannot exceed the original deadline; remaining budget is recomputed
  after every state transition.
- Observability surfaces (metrics/logs) include the residual deadline to highlight budget erosion.

## Clustering and Failover

To satisfy **R1.6**, the runtime must function under multi-node deployments and tolerate node loss.

- **Dispatcher scale-out** – Each node hosts stateless dispatchers while relying on Excalibur inbox
  and outbox stores for coordination. Sticky sessions are avoided; work is rebalanced via broker
  consumer groups.
- **Outbox high availability** – Outbox persistence uses quorum writes (for example, Postgres with
  synchronous replication or Cosmos DB with strong consistency). Nodes retry idempotently using the
  stored record identifier when failovers occur.
- **Inbox lease recovery** – Inbox receivers acquire leases with short renew periods. When a node
  fails, competing consumers take over partitions after the renewal grace period and honour the
  persisted timeout budget.
- **Saga coordination** – Saga schedulers rely on a distributed lock (e.g., Postgres advisory lock,
  Redis Redlock) to ensure only one coordinator promotes timers after failover.

## Partitioning Strategies

Clustering introduces partition ownership and shard movement concerns.

- **Logical partitioning** – Messages are partitioned by `TenantId` or business key; the broker’s
  partition id is recorded in envelope diagnostics to support root cause analysis.
- **Hot partition mitigation** – Dispatchers emit metrics keyed by partition so runbooks can throttle
  or split hotspots. For Kafka-like transports, preferred replica elections are monitored to ensure
  consistent partition leadership.
- **Storage sharding** – Inbox/outbox stores expose partition-aware clients so that coordinator nodes
  can rebalance shards without violating idempotency guarantees.
- **Timeout-aware rebalancing** – When partitions move, inbox workers replay any in-flight messages
  using the previously stored `DeadlineUtc` to avoid inflating the SLA.

## CloudEvents Encoding Guidance

### Envelope ↔ Transport workflow

Dispatch’s CloudEvents bridge now composes an `ICloudEventEnvelopeConverter` with transport-specific
`ICloudEventEncoder<T>` implementations so that envelope metadata is materialised once and reused by
every transport. The bridge caches mapper instances and transparently handles CloudEvent ↔ envelope
round-trips, including the special case where the transport already exposes `CloudEvent` as its
native payload.【F:src\Dispatch\Excalibur.Dispatch\CloudEvents\EnvelopeCloudEventBridge.cs】 The
transport integration packages expose `AddCloudEventsFor*` helpers that chain into the shared
`UseCloudEvents` registration. Those helpers configure the shared `CloudEventOptions`, register the
`IEnvelopeCloudEventBridge`, and add the mapper for the transport’s message type so the dispatching
middleware can ask for a bridge without knowing about the underlying broker.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsCloudEventsServiceCollectionExtensions.cs】【F:src\Dispatch\Excalibur.Dispatch\CloudEvents\CloudEventsServiceCollectionExtensions.cs】

> Note: There is no shared `UseCloudEvents` registration in Excalibur.Dispatch. The correct entry point
> for enabling CloudEvents middleware is `IDispatchBuilder.AddCloudEvents(...)` in
> `Excalibur.Dispatch`.
> The provider `AddCloudEventsFor*` helpers live in each transport package and only configure
> provider mappers and options; they do not register the middleware. The expected sequence is to
> call the builder extension first, then optionally call the provider helper.

### Option layering and attribute preservation

`CloudEventOptions` govern the global defaults—mode, spec version, dispatch extension prefix, schema
handling, and DoD envelope preservation rules—used by the envelope converter and every mapper
instance.【F:src\Dispatch\Excalibur.Dispatch\Options\CloudEvents\CloudEventOptions.cs】 Each provider adds
its own `*CloudEventOptions` type for transport-level concerns (for example, SQS FIFO hints, Service
Bus sessions, RabbitMQ persistence). The `AddCloudEventsFor*` helpers first allow callers to tweak
the shared `CloudEventOptions`, then layer the provider options before exposing the mapper. That
ordering ensures the dispatch prefix and preservation flags are applied before provider-specific
overrides such as FIFO deduplication IDs or Service Bus scheduled delivery, keeping the attribute
mapping consistent across transports.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsCloudEventsServiceCollectionExtensions.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureCloudEventsServiceCollectionExtensions.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.RabbitMQ\CloudEvents\RabbitMqCloudEventsServiceCollectionExtensions.cs】

### Provider attribute matrix

| Provider              | Structured mode payload                                                                                                                                                                                                                                                                                                       | Binary mode payload                                                                                                                                                                                                                                                                                            | Binary attribute projection                                                                                                                                                                                                                                                                                                                                                |
| --------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **AWS SQS**           | JSON CloudEvent body stored in `MessageBody`; `contentType` attribute marks structured mode.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSqsCloudEventAdapter.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSqsCloudEventAdapter.cs】                                                                 | Data encoded into `MessageBody` with optional compression; transport attributes untouched.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSqsCloudEventAdapter.cs】                                                                                                                                    | Core CE attributes mapped to SQS message attributes (`ce-type`, `ce-source`, etc.); Dispatch envelope properties emitted with the configurable `dispatch-` prefix.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSqsCloudEventAdapter.cs】                                                                                                                        |
| **AWS SNS**           | Structured JSON assigned to `PublishRequest.Message`; `contentType` attribute signals structured mode.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSnsCloudEventAdapter.cs】                                                                                                                                        | Binary mode publishes the raw data string while preserving the SNS `Subject`.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSnsCloudEventAdapter.cs】                                                                                                                                                 | CE attributes and dispatch metadata flow through SNS message attributes; timeout remains in `ce-timeout`.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSnsCloudEventAdapter.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsSnsCloudEventAdapter.cs】                                                                                                 |
| **AWS EventBridge**   | Structured events delivered via the EventBridge entry `Detail` field with `DetailType`/`Source` set from CE metadata.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsEventBridgeCloudEventAdapter.cs】                                                                                                                 | Binary mode stores raw data into `Detail` while keeping EventBridge envelope fields aligned to CE core attributes.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsEventBridgeCloudEventAdapter.cs】                                                                                                    | CE extensions are projected into the `Detail` JSON plus prefixed EventBridge detail fields so dispatch metadata survives routing.【F:src\Dispatch\Excalibur.Dispatch.Transport.AwsSqs\CloudEvents\AwsEventBridgeCloudEventAdapter.cs】                                                                                                                                                 |
| **Azure Service Bus** | Structured payload encoded as `BinaryData` with `ContentType = application/cloudevents+json` and mirrored `Content-Type` app property.【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureServiceBusCloudEventAdapter.cs】                                                                                            | Binary mode uses the message body with CE data content type; mode detection relies on stored `ce-specversion` headers.【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureServiceBusCloudEventAdapter.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureServiceBusCloudEventAdapter.cs】 | CE attributes and dispatch extensions live under `ce-*` and `dispatch-*` application properties; timeout tracked as `ce-timeout` alongside Service Bus scheduling/session options.【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureServiceBusCloudEventAdapter.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureServiceBusCloudEventAdapter.cs】 |
| **Azure Event Hubs**  | Structured mode serialises the CloudEvent into the event body and sets `ContentType` accordingly.【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureEventHubsCloudEventAdapter.cs】                                                                                                                                   | Binary mode writes raw payload bytes and mirrors CE attributes into `EventData.Properties`.【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureEventHubsCloudEventAdapter.cs】                                                                                                                         | Envelope metadata surfaces through `Properties` with the dispatch prefix, keeping partition keys and deadlines intact.【F:src\Dispatch\Excalibur.Dispatch.Transport.AzureServiceBus\CloudEvents\AzureEventHubsCloudEventAdapter.cs】                                                                                                                                                          |
| **Google Pub/Sub**    | Structured JSON emitted via `PubsubMessage.Data` with `contentType` attribute hint; CE headers duplicated into attributes.【F:src\Dispatch\Excalibur.Dispatch.Transport.GooglePubSub\CloudEvents\GooglePubSubCloudEventAdapter.cs】                                                                                                           | Binary mode writes raw bytes to `Data`, maintaining CE attribute copies in message attributes.【F:src\Dispatch\Excalibur.Dispatch.Transport.GooglePubSub\CloudEvents\GooglePubSubCloudEventAdapter.cs】                                                                                                                       | Dispatch extensions use the configured prefix inside Pub/Sub attributes so tenant/deadline data remains searchable.【F:src\Dispatch\Excalibur.Dispatch.Transport.GooglePubSub\CloudEvents\GooglePubSubCloudEventAdapter.cs】                                                                                                                                                               |
| **Apache Kafka**      | Structured mode publishes CloudEvent JSON into the value payload (string serializer) and marks `content-type` header.【F:src\Dispatch\Excalibur.Dispatch.Transport.Kafka\CloudEvents\KafkaCloudEventAdapter.cs】                                                                                                                        | Binary mode respects the data formatter selected by Kafka options and writes CE headers into the record header bag.【F:src\Dispatch\Excalibur.Dispatch.Transport.Kafka\CloudEvents\KafkaCloudEventAdapter.cs】                                                                                                          | Dispatch-specific fields are emitted as headers with the dispatch prefix, while timeout remains available as `ce-timeout` or `deadlineutc` for legacy consumers.【F:src\Dispatch\Excalibur.Dispatch.Transport.Kafka\CloudEvents\KafkaCloudEventAdapter.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.Kafka\CloudEvents\KafkaCloudEventAdapter.cs】                                       |
| **RabbitMQ**          | Structured mode stores the CloudEvent JSON body and marks both AMQP `ContentType` and `Content-Type` header as `application/cloudevents+json`.【F:src\Dispatch\Excalibur.Dispatch.Transport.RabbitMQ\CloudEvents\RabbitMqCloudEventAdapter.cs】【F:src\Dispatch\Excalibur.Dispatch.Transport.RabbitMQ\CloudEvents\RabbitMqCloudEventAdapter.cs】 | Binary mode emits raw payload bytes while writing CE headers (e.g., `ce-type`, `ce-source`) into the properties dictionary.【F:src\Dispatch\Excalibur.Dispatch.Transport.RabbitMQ\CloudEvents\RabbitMqCloudEventAdapter.cs】                                                                                            | Dispatch envelope fields and timeout surface as headers using the configurable dispatch prefix and dedicated `ce-timeout` entry, preserving dedupe metadata for consumers.【F:src\Dispatch\Excalibur.Dispatch.Transport.RabbitMQ\CloudEvents\RabbitMqCloudEventAdapter.cs】                                                                                                         |

### Round-trip verification assets

Two kinds of suite exist under `tests/unit/Excalibur.Dispatch.Transport.Tests/CloudEvents/`, and they answer
different questions:

- `CloudEventRoundTripShould.cs` carries a message through a transport's encoder and back through the shared
  decoder and asserts what the receiving side observes, including the message's cause and correlation in both
  content modes. It covers AWS SQS only.
- `*CloudEventConformanceTests.cs` run one shared conformance kit against the receiver each transport resolves.
  On 2026-11-27 there were nine: AWS SQS, Azure Service Bus, Google Pub/Sub, gRPC, IBM MQ, Kafka, MQTT, Pulsar
  and RabbitMQ. There is none for Azure Event Hubs. What the kit asserts is defined in the kit, not here.

A cause-and-correlation round trip is therefore measured for one transport. Azure Event Hubs has no receive
path, so nothing can be round-tripped through it.

*This section used to say that dedicated round-trip suites existed for six transports plus a cross-provider
integration test, and cited seven test files. None of those seven files exists in the tree; the citations were
removed on 2026-11-27 rather than left pointing at evidence that is not there.*
