# Excalibur.Outbox.CosmosDb

Azure Cosmos DB outbox store. It stores outbox messages and gives you a subscription over them; sending them is your code, and the subscription alone does not guarantee delivery (see Processing Messages below).

## Features

- **Transactional outbox pattern** with partition-aware storage
- **Change feed subscription** for push-based message processing
- **Cost-aware operations** with RU tracking
- **Automatic TTL cleanup** for published messages
- **Serverless-friendly** - designed for Azure Functions triggers

## Installation

```bash
dotnet add package Excalibur.Outbox.CosmosDb
```

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseCosmosDb(cosmos => cosmos
        .ConnectionString("AccountEndpoint=...;AccountKey=...")
        .DatabaseName("mydb")
        .ContainerName("outbox"))));
```

Or via configuration:

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseCosmosDb(cosmos => cosmos.BindConfiguration("CosmosDbOutbox"))));
```

## Usage

### Adding Messages to the Outbox

```csharp
public class MyService
{
    private readonly ICloudNativeOutboxStore _outbox;

    public MyService(ICloudNativeOutboxStore outbox)
    {
        _outbox = outbox;
    }

    public async Task PublishEventAsync(OrderPlaced @event, CancellationToken ct)
    {
        var message = new CloudOutboxMessage
        {
            MessageId = Guid.NewGuid().ToString(),
            MessageType = nameof(OrderPlaced),
            Payload = JsonSerializer.SerializeToUtf8Bytes(@event),
            AggregateId = @event.OrderId,
            AggregateType = "Order",
            PartitionKeyValue = @event.OrderId,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var partitionKey = new PartitionKey(@event.OrderId);
        var result = await _outbox.AddAsync(message, partitionKey, ct);

        if (!result.Success)
        {
            // Handle failure
        }
    }
}
```

### Processing Messages with Change Feed

**The subscription is a notification feed, not a delivery guarantee.** It reads; your loop sends and marks
published. Nothing in the framework sends from it, retries a failed send, or sweeps for a message it did not
deliver, so a loop built on the subscription alone is at-most-once:

| Case | What happens |
|---|---|
| Stored while no subscription was running | Delivered on the default options, which read the container from its start. Published messages are skipped. Setting `StartPosition` to `Now` skips the history instead, and then it is not delivered |
| Restarting with a registered `IChangeFeedCheckpointStore` | Resumed from the saved position, which takes precedence over `StartPosition`, so the container is not re-read from its start |
| Feed retention | No fixed period. The feed holds the latest version of each document; a deleted or expired document leaves it ([change feed modes](https://learn.microsoft.com/en-us/azure/cosmos-db/change-feed-modes)) |
| Send failed and you recorded it with `IncrementRetryCountAsync` | Delivered again, immediately, with no backoff. Read `RetryCount` and stop at your own limit |
| Send failed and nothing was recorded | Not delivered again by a running subscription |
| Two subscriptions on one outbox | Both deliver every message. There is no lease |

```csharp
using Excalibur.Data.CloudNative;
using Microsoft.Extensions.Logging;

public static class OutboxForwarder
{
    public static async Task ForwardAsync(ICloudNativeOutboxStore outbox, Func<CloudOutboxMessage, Task> publish,
        ILogger logger, int maxAttempts, CancellationToken ct)
    {
        // The default options read the container from its start, so a message stored before this line runs is
        // delivered. Published messages are skipped. Pass StartPosition = Now only if you want the history
        // skipped — a subscription started at "now" never sees a message that was stored before it started.
        var subscription = await outbox.SubscribeToNewMessagesAsync(null, ct);

        await foreach (var change in subscription.ReadChangesAsync(ct))
        {
            if (change.Document is null)
            {
                continue;
            }

            try
            {
                await publish(change.Document);
                await outbox.MarkAsPublishedAsync(change.DocumentId, change.PartitionKey, ct);
            }
            catch (Exception ex) when (change.Document.RetryCount < maxAttempts)
            {
                // Recording the failure rewrites the message, which puts it back on this feed.
                await outbox.IncrementRetryCountAsync(change.DocumentId, change.PartitionKey, ex.Message, ct);
            }
            catch (Exception ex)
            {
                // Out of attempts: it stays unpublished in the store. Alert on it; the sweep below will see it too.
                logger.LogError(ex, "Outbox message {MessageId} was not sent", change.DocumentId);
            }
        }
    }
}
```

Run a sweep on a schedule as well, from one process. It is the only thing that finds a message the
subscription did not deliver:

```csharp
var pending = await _outbox.GetPendingAsync(partitionKey, batchSize: 100, ct);

foreach (var message in pending.Documents)
{
    await _messageBroker.PublishAsync(message);
    await _outbox.MarkAsPublishedAsync(message.MessageId, partitionKey, ct);
}
```

To see every stored-but-unpublished message across partitions:

```sql
SELECT c.id, c.partitionKey, c.createdAt, c.retryCount, c.lastError
FROM c WHERE c.isPublished = false
```

Receivers must be idempotent on `MessageId`: the subscription and the sweep can both deliver a message.

### Using with Azure Functions

For serverless scenarios, use the Cosmos DB change feed trigger:

```csharp
[FunctionName("OutboxProcessor")]
public async Task ProcessOutboxMessages(
    [CosmosDBTrigger(
        databaseName: "mydb",
        containerName: "outbox",
        Connection = "CosmosDbConnection",
        LeaseContainerName = "leases",
        CreateLeaseContainerIfNotExists = true)]
    IReadOnlyList<OutboxDocument> documents,
    CancellationToken ct)
{
    foreach (var doc in documents.Where(d => !d.IsPublished))
    {
        await _messageBroker.PublishAsync(doc);
        await _outbox.MarkAsPublishedAsync(doc.Id, new PartitionKey(doc.PartitionKey), ct);
    }
}
```

## Document Schema

The outbox uses the following Cosmos DB document schema:

| Field | Type | Description |
|-------|------|-------------|
| id | String | Unique message identifier |
| partitionKey | String | Partition key value |
| messageType | String | Message type name |
| payload | String | Base64-encoded message payload |
| headers | String | JSON-encoded headers |
| aggregateId | String | Associated aggregate ID |
| aggregateType | String | Associated aggregate type |
| correlationId | String | Correlation ID for tracing |
| causationId | String | Causation ID linking to causing message |
| createdAt | String | ISO 8601 timestamp |
| publishedAt | String | ISO 8601 timestamp when published |
| isPublished | Boolean | Publication status |
| retryCount | Number | Number of retry attempts |
| lastError | String | Last error message |
| ttl | Number | Time-to-live in seconds |

## Requirements

- .NET 9.0+
- Azure Cosmos DB account or emulator
- `Excalibur.Data.Abstractions` for cloud-native interfaces
- `Excalibur.Data.CosmosDb` for Cosmos DB SDK setup

## License

See LICENSE files in repository root.
