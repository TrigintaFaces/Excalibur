# Kafka worker

`Program.Main` builds the host through `Program.CreateHostBuilder(args)`. That builder registers the order handler, its generated dispatch plan, the generated JSON payload serializer, the inbox middleware and store, and the Kafka inbound pump with its dead-letter queue.

## Configure the broker

The default connection requires TLS (`SecurityProtocol.Ssl`). Configure a broker TLS listener and trusted certificates for deployment; add your broker's authentication settings to the Kafka builder in `Program.cs` if required.

| Setting | Default | Purpose |
| --- | --- | --- |
| `Kafka:BootstrapServers` | `localhost:9093` | Broker endpoints |
| `Kafka:Topic` | `orders` | Topic mapped to `OrderCreatedEvent` |
| `Kafka:GroupId` | `dispatch-orders-worker` | Consumer group, independent of the topic name |
| `Kafka:AllowInsecureDevelopment` | `false` | Explicit local plaintext opt-in |

Provision the source topic and allow the worker to access it and its Kafka dead-letter destination. A local plaintext broker can be used only when **both** the host environment is `Development` and `AllowInsecureDevelopment` is `true`. For example, from this project's directory in PowerShell:

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
$env:Kafka__BootstrapServers = 'localhost:9092'
$env:Kafka__AllowInsecureDevelopment = 'true'
dotnet run
```

Setting the opt-in outside Development throws during host construction. Development alone still requires TLS. Do not enable plaintext for credentials or production data.

## Publish a compatible order

Use the registered `IPayloadSerializer` to serialize `OrderCreatedEvent`. Its output already includes the serializer ID byte (`2` for this System.Text.Json configuration), followed by UTF-8 JSON with camelCase property names. Send those bytes unchanged; do not add a second prefix or send bare JSON.

```csharp
using Excalibur.Dispatch.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

public static class OrderProducer
{
    public static byte[] SerializeOrder(IHost host)
    {
        var serializer = host.Services.GetRequiredService<IPayloadSerializer>();
        return  serializer.Serialize(new OrderCreatedEvent(Guid.NewGuid(), "product-42", 2));
    }
}

public sealed record OrderCreatedEvent(Guid Id, string Product, int Quantity);
```

The example needs `Company.DispatchWorker.Handlers`, `Excalibur.Dispatch.Serialization`, and `Microsoft.Extensions.DependencyInjection`. Publish `body` to the configured topic with UTF-8 Kafka headers:

- `message-type`: `orders.created.v1`, the stable name declared on the event.
- `message-id`: a unique ID for the logical message; preserve it when retrying that message.

Add new message types to `WorkerJsonContext`, register their stable names, add handlers, and map their topics. Missing JSON metadata fails instead of falling back to reflection.

## Delivery and storage

Kafka delivery is at least once. The pump commits handled messages and retains exhausted or permanently rejected messages through its configured Kafka dead-letter queue. The enabled inbox suppresses previously completed message IDs while its entries are retained. The included in-memory store loses those entries on restart; replace it with a durable inbox provider before relying on deduplication across restarts, and make external handler effects idempotent.

The transport, pump, and DLQ manager use the exact name `"kafka"`. The generated host configures
`KafkaOptions.Topic` under that name from `Kafka:Topic` (default `orders`), so administrative reads
target the matching `.dead-letter` topic. Resolve it with
`GetRequiredKeyedService<IDeadLetterQueueManager>("kafka")`. For independent DLQ administration,
register each DLQ and configure its options under its exact name. Multiple Kafka receive names in
one service provider are not yet isolated; use a separate service provider for each receive endpoint. Set different
`KafkaDeadLetterOptions.ConsumerGroupId` values when administrators need independent progress on the
same broker and topic; the default `dlq-processor` group shares progress.

The DLQ writer owns a separate, nontransactional producer. It inherits the matching named Kafka
connection/security settings, forces `acks=all`, and requires a persisted delivery report before source
settlement. An unconfirmed write leaves the source owed; retries may duplicate a destination copy whose
acknowledgement was lost. A global business `IProducer<string, byte[]>` override no longer redirects the
DLQ writer, so configure its broker and credentials through Kafka options. Business publishing
overrides retain their existing behavior, and aborting a business transaction does not undo DLQ copies.

`OrderProcessingWorker` is an example background service. The inbound pump receives the orders; the generated host keeps both services running.

## Run the generated broker test

When generated with `--IncludeTests`, the test project includes an opt-in integration test. Point it at a reachable local plaintext broker that permits topic creation:

```powershell
$env:EXCALIBUR_KAFKA_BOOTSTRAP_SERVERS = 'localhost:9092'
dotnet test ./Company.DispatchWorker.Tests/Company.DispatchWorker.Tests.csproj -c Release --filter FullyQualifiedName~KafkaWorkerIntegrationShould
```

The test creates a unique topic and group, calls the same `Program.CreateHostBuilder` as `Main`, publishes through the registered serializer, observes the actual handler's matching order completion, and independently checks the committed broker offset. It explicitly skips only when the endpoint variable is unset; a configured but unusable endpoint fails. It stops and disposes the host and leaves its unique test topic available for inspection or broker-admin cleanup.

The generated JSON context covers the application payload serialization path. It does not certify the Kafka transport for NativeAOT: the pinned Confluent.Kafka 2.x dependency currently blocks strict NativeAOT publishing on upstream trim-analysis diagnostics. Use the managed worker and do not infer NativeAOT support from the generated context.
