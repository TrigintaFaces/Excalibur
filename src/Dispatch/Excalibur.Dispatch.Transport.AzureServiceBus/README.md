# Excalibur.Dispatch.Transport.AzureServiceBus

Azure messaging transport implementation for the Excalibur framework, providing an Azure Service Bus transport (send and receive), an Azure Event Hubs transport (publish-only), and registration of an Azure Storage `QueueClient`.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.Dispatch.Azure` | Starter | + Resilience (Polly) + Observability |

> **Tip:** If you are getting started, install `Excalibur.Dispatch.Azure` instead of this package directly. It includes production-ready defaults.

## Overview

This package provides Azure messaging integration for Excalibur.Dispatch, enabling:

- **Azure Service Bus**: Enterprise messaging with queues, topics, and sessions
- **Azure Event Hubs**: PUBLISH-ONLY. The transport sends events through `EventHubProducerClient`; there is no receive path
- **Azure Storage Queues**: `AddAzureStorageQueueTransport()` registers a keyed `QueueClient` for the queue you name. The framework provides no sender and no receiver for it: you use the `QueueClient` yourself
- **CloudEvents Support**: Standards-compliant structured and binary event formatting on outbound messages. Inbound messages are decoded automatically. On the send path, registering the bundled encoder is annotated for trimming and ahead-of-time builds (it serializes payloads with reflection-based JSON); supply your own `ICloudEventEncoder<TOutbound>` over a source-generated serializer to avoid the requirement. Inbound decoding is trim-safe and ahead-of-time-safe, attaches the decoded event to the message rather than replacing it, and delivers every message in the batch — a malformed one arrives carrying a decode error instead of a decoded event, never dropped.
- **Managed Identity**: Passwordless authentication through `DefaultAzureCredential`
- **Dead Letter Handling**: Service Bus dead-letter queue support

## Installation

```bash
dotnet add package Excalibur.Dispatch.Transport.AzureServiceBus
```

## Configuration

### Service Bus

#### Using Connection String

```csharp
services.Configure<AzureServiceBusOptions>(options =>
{
    options.ConnectionString = "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=...";
    options.Sender.DefaultEntityName = "my-queue";
});
```

#### Using Managed Identity (Recommended)

```csharp
services.Configure<AzureServiceBusOptions>(options =>
{
    options.Namespace = "mynamespace.servicebus.windows.net";
    options.UseManagedIdentity = true;
    options.Sender.DefaultEntityName = "my-queue";
});
```

Both settings are required: a namespace without `UseManagedIdentity = true`, and without a connection
string, fails when the client is created. The client authenticates with `DefaultAzureCredential`.

#### Environment Variables

```bash
AZURE_SERVICEBUS_CONNECTIONSTRING=Endpoint=sb://...
AZURE_SERVICEBUS_QUEUENAME=my-queue
```

```csharp
services.Configure<AzureServiceBusOptions>(configuration.GetSection("Azure:ServiceBus"));
```

### Event Hubs

The Event Hubs transport is PUBLISH-ONLY: it sends events and has no receive path.

#### Connection String

```csharp
services.AddAzureEventHubsTransport(eh => eh
    .ConnectionString("Endpoint=sb://mynamespace.servicebus.windows.net/;...")
    .EventHubName("my-eventhub"));
```

#### Managed Identity

```csharp
services.AddAzureEventHubsTransport(eh => eh
    .FullyQualifiedNamespace("mynamespace.servicebus.windows.net")
    .UseManagedIdentity()
    .EventHubName("my-eventhub"));
```

### Storage Queues

`AddAzureStorageQueueTransport()` registers an Azure `QueueClient`, keyed by the transport name, and
nothing else. There is no sender, no receiver, no polling and no dead-letter handling for Storage Queues in
this package. Resolve the `QueueClient` and call it yourself.

#### Connection String

```csharp
services.AddAzureStorageQueueTransport("orders", sq => sq
    .ConnectionString("DefaultEndpointsProtocol=https;AccountName=...")
    .QueueName("my-queue"));
```

#### Managed Identity

```csharp
services.AddAzureStorageQueueTransport("orders", sq => sq
    .StorageAccountUri(new Uri("https://mystorageaccount.queue.core.windows.net/"))
    .UseManagedIdentity()
    .QueueName("my-queue"));
```

#### Using the registered client

```csharp
public sealed class OrderQueue([FromKeyedServices("orders")] QueueClient queue)
{
    public Task SendAsync(string body, CancellationToken cancellationToken) =>
        queue.SendMessageAsync(body, cancellationToken);
}
```

### Authentication

Each transport authenticates with a connection string, or with `DefaultAzureCredential` when you select
managed identity (`UseManagedIdentity = true` on `AzureServiceBusOptions`; `.UseManagedIdentity()` on the
Event Hubs and Storage Queue builders). The package exposes no service-principal, client-secret or Key
Vault settings of its own: `DefaultAzureCredential` reads a service principal from its standard environment
variables, and a connection string held in Key Vault reaches the transport through your application's
configuration.

Azure RBAC roles for managed identity:
- **Service Bus**: `Azure Service Bus Data Sender`, `Azure Service Bus Data Receiver`
- **Event Hubs**: `Azure Event Hubs Data Sender` (the transport only sends)
- **Storage Queues**: `Storage Queue Data Contributor`

### Message Configuration

#### Service Bus Settings

```csharp
services.Configure<AzureServiceBusOptions>(options =>
{
    // Connection
    options.Namespace = "mynamespace.servicebus.windows.net";
    options.TransportType = ServiceBusTransportType.AmqpTcp;  // or AmqpWebSockets

    // Sending
    options.Sender.DefaultEntityName = "my-queue";

    // Receiving
    options.Processor.MaxConcurrentCalls = 10;   // Concurrent message processing
    options.Processor.PrefetchCount = 50;        // Messages to prefetch
});
```

#### Event Hubs Settings

```csharp
services.AddAzureEventHubsTransport("telemetry", eh => eh
    .FullyQualifiedNamespace("mynamespace.servicebus.windows.net")
    .UseManagedIdentity()
    .EventHubName("my-eventhub"));
```

The Event Hubs transport is PUBLISH-ONLY. It publishes through `EventHubProducerClient` and has no
receive path, so there is no consumer group, prefetch, batch size or starting position to configure.
Connection and hub identity are the whole of its configuration surface.

#### Storage Queue Settings

`AzureStorageQueueTransportOptions` carries exactly these settings: `Name`, `QueueName`, and under
`Connection`: `ConnectionString`, `StorageAccountUri` and `UseManagedIdentity`. There are no polling,
concurrency, visibility-timeout, dead-letter or encryption settings, because the package does not receive
from the queue.

### Retry Policies

The package exposes no retry settings of its own. The Azure SDK clients it creates use their default retry
policies.

## Health Checks

### Registration

The transport adapter implements `ITransportHealthChecker`, so the aggregate transport health check
covers it without any transport-specific registration:

```csharp
services.AddHealthChecks()
    .AddTransportHealthChecks(
        name: "servicebus",
        tags: ["ready", "messaging"]);
```

### Custom Health Check

To build your own check, inject the public `ITransportHealthChecker` rather than any transport-internal
type:

```csharp
using Microsoft.Extensions.Diagnostics.HealthChecks;

public class ServiceBusHealthCheck(ITransportHealthChecker healthChecker) : IHealthCheck
{
    private readonly ITransportHealthChecker _healthChecker = healthChecker;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _healthChecker.CheckQuickHealthAsync(cancellationToken);
            return result.IsHealthy
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Degraded(result.Description);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Service Bus unreachable", ex);
        }
    }
}
```

## Production Considerations

### Scaling

#### Service Bus

- Use **multiple processors** with unique instance identifiers
- Enable **sessions** for ordered processing per session ID
- Use **topics with subscriptions** for pub/sub patterns
- Scale out with **competing consumers** on queues

#### Event Hubs

- This transport is PUBLISH-ONLY. Consuming from an event hub (partitions, consumer groups, checkpoints) is outside it; use the Azure SDK's own processor for that
- Consider **Capture** for archival to storage

#### Storage Queues

- The package registers a `QueueClient` only; sending, receiving and scaling consumers are your code
- Azure Queue Storage documents a [target of up to 2,000 messages/sec per queue for 1 KiB messages](https://learn.microsoft.com/en-us/azure/storage/queues/scalability-targets). Achieved throughput depends on the workload; this service target is not a framework measurement or a comparison with Service Bus.
- Cost-effective for simple queue scenarios

### Performance Tuning

#### Service Bus Configuration Example

```csharp
services.Configure<AzureServiceBusOptions>(options =>
{
    options.Processor.MaxConcurrentCalls = 32;    // Increase concurrency
    options.Processor.PrefetchCount = 100;        // More prefetch
    options.TransportType = ServiceBusTransportType.AmqpTcp;  // Select when network requirements permit; measure the deployed configuration
});
```

### Monitoring and Alerting

Key Azure Monitor metrics:

| Service | Metric | Alert Threshold |
|---------|--------|-----------------|
| Service Bus | `ActiveMessages` | > 10,000 |
| Service Bus | `DeadLetteredMessages` | > 100 |
| Service Bus | `ServerErrors` | > 0 |
| Event Hubs | `IncomingMessages` | Baseline deviation |
| Event Hubs | `ThrottledRequests` | > 0 |
| Storage Queues | `QueueMessageCount` | > 10,000 |

### Security Best Practices

1. **Use Managed Identity** instead of connection strings
2. **Enable Private Endpoints** to restrict network access
3. **Configure RBAC** with least-privilege roles
4. **Enable diagnostic logging** for audit trails
5. **Use Key Vault** for secrets when connection strings are required
6. **Enable encryption** for sensitive data

### Cost Optimization

1. **Choose the right tier**: Basic, Standard, or Premium for Service Bus
2. **Select the Event Hubs tier** against required features, quotas, measured workload and cost
3. **Storage Queues** are cheapest for simple queue patterns
4. **Auto-delete idle resources** to avoid costs
5. **Set appropriate message TTL** to avoid accumulation

## Troubleshooting

### Common Issues

#### Connection Refused

```
Azure.Messaging.ServiceBus.ServiceBusException: The connection was refused
```

**Solutions:**
- Verify connection string format
- Check namespace exists and is accessible
- Verify firewall/network rules allow access
- For managed identity, verify RBAC role assignments

#### Unauthorized Access

```
Azure.Identity.AuthenticationFailedException: ManagedIdentityCredential authentication unavailable
```

**Solutions:**
- Enable managed identity on your Azure resource (App Service, VM, AKS)
- Assign correct RBAC roles to the identity
- For local development, use `DefaultAzureCredential` with Azure CLI login

#### Queue Not Found

```
Azure.Messaging.ServiceBus.ServiceBusException: Entity not found
```

**Solutions:**
- Verify queue/topic name is correct (case-sensitive)
- Check entity exists in the namespace
- Verify connection string points to correct namespace

#### Message Lock Lost

```
Azure.Messaging.ServiceBus.ServiceBusException: The lock supplied is invalid
```

**Solutions:**
- Increase message lock duration in queue settings
- Process messages faster
- Use auto-renew lock feature
- Avoid long-running synchronous operations

### Logging Configuration

```json
{
  "Logging": {
    "LogLevel": {
      "Excalibur.Dispatch.Transport.AzureServiceBus": "Debug",
      "Azure.Messaging.ServiceBus": "Information",
      "Azure.Messaging.EventHubs": "Information",
      "Azure.Core": "Warning"
    }
  }
}
```

### Debug Tips

1. **Enable Application Insights** for distributed tracing
2. **Use Service Bus Explorer** to inspect queues/topics
3. **Check Azure Monitor logs** for service-side errors
4. **Test with Azure Portal** to verify queue accessibility
5. **Enable diagnostic settings** on Service Bus namespace

## Complete Configuration Reference

### Service Bus

```csharp
services.Configure<AzureServiceBusOptions>(options =>
{
    // Connection
    options.Namespace = "mynamespace.servicebus.windows.net";
    options.ConnectionString = null;  // Or use connection string
    options.TransportType = ServiceBusTransportType.AmqpTcp;

    // Sending
    options.Sender.DefaultEntityName = "my-queue";

    // Receiving
    options.Processor.MaxConcurrentCalls = 10;
    options.Processor.PrefetchCount = 50;
});
```

`AzureServiceBusOptions` also carries `UseManagedIdentity`, `ConnectionStringName`,
`PublishCloudEventAttributes`, and on `Processor`: `DefaultEntityName`, `AutoCompleteMessages`,
`MaxAutoLockRenewalDuration`, `ReceiveMode`, `RequiresSession` and `MaxPayloadBytes`.

### Event Hubs

```csharp
// Connection string
services.AddAzureEventHubsTransport("telemetry", eh => eh
    .ConnectionString("Endpoint=sb://mynamespace.servicebus.windows.net/;...")
    .EventHubName("my-eventhub"));

// Managed identity
services.AddAzureEventHubsTransport("telemetry", eh => eh
    .FullyQualifiedNamespace("mynamespace.servicebus.windows.net")
    .UseManagedIdentity()
    .EventHubName("my-eventhub"));
```

`AzureEventHubsTransportOptions` carries these settings: `Name`, `ConnectionString`,
`ConnectionStringName`, `FullyQualifiedNamespace`, `UseManagedIdentity`, `EventHubName` and
`PublishCloudEventAttributes`. Reach them directly with `eh.ConfigureOptions(o => ...)` when binding from
configuration. All of them configure publishing; the transport is PUBLISH-ONLY.

### Storage Queues

```csharp
services.AddAzureStorageQueueTransport("orders", sq => sq
    .ConnectionString("DefaultEndpointsProtocol=https;AccountName=...")   // or .StorageAccountUri(...).UseManagedIdentity()
    .QueueName("my-queue"));
```

This registers a keyed `QueueClient` and nothing else.

## See Also

- [Azure Service Bus Documentation](https://docs.microsoft.com/azure/service-bus-messaging/)
- [Azure Event Hubs Documentation](https://docs.microsoft.com/azure/event-hubs/)
- [Azure Storage Queues Documentation](https://docs.microsoft.com/azure/storage/queues/)

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
