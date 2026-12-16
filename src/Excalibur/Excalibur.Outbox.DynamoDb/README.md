# Excalibur.Outbox.DynamoDb

AWS DynamoDB outbox store. It stores outbox messages and gives you a subscription over them; sending them is your code, and the subscription alone does not guarantee delivery (see Processing Messages below).

## Features

- **Transactional outbox pattern** with partition-aware storage
- **DynamoDB Streams** for push-based message processing
- **Capacity-aware operations** with WCU/RCU tracking
- **Automatic TTL cleanup** for published messages
- **Serverless-friendly** - designed for AWS Lambda triggers

## Installation

```bash
dotnet add package Excalibur.Outbox.DynamoDb
```

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseDynamoDb(dynamo => dynamo
        .Region(RegionEndpoint.USEast1)
        .TableName("outbox"))));
```

Or via configuration:

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseDynamoDb(dynamo => dynamo.BindConfiguration("DynamoDbOutbox"))));
```

### Local Development (DynamoDB Local)

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseDynamoDb(dynamo => dynamo
        .ServiceUrl("http://localhost:8000")
        .TableName("outbox"))));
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

### Processing Messages with DynamoDB Streams

**The subscription is a notification feed, not a delivery guarantee.** It reads; your loop sends and marks
published. Nothing in the framework sends from it, retries a failed send, or sweeps for a message it did not
deliver, so a loop built on the subscription alone is at-most-once:

| Case | What happens |
|---|---|
| Stored while no subscription was running | Delivered on the default options, which read each shard from its start, while the stream still retains the record. Nothing is persisted between runs, so every start replays the retained window and an already-published message is handed to you again — be idempotent on the message id. Setting `StartPosition` to `Now` replays nothing and delivers nothing stored before the subscription started |
| Feed retention | 24 hours ([DynamoDB Streams](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/Streams.html)) |
| Resuming from a continuation token | Not supported; the first read fails |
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
        // The default start is each shard's first record, so a message stored before this line runs IS
        // delivered — while the stream still retains it, which is 24 hours. A record older than that is gone,
        // and the scheduled sweep below is what finds it. Nothing is persisted between runs, so this also
        // replays messages you already published: be idempotent on the message id.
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

```bash
# The pending index holds unpublished messages (default table and index names shown)
aws dynamodb scan --table-name outbox --index-name ix_pk_createdAt \
  --filter-expression "isPublished = :f" \
  --expression-attribute-values '{":f":{"BOOL":false}}'
```

Receivers must be idempotent on `MessageId`: the subscription and the sweep can both deliver a message.

### Using with AWS Lambda

For serverless scenarios, use DynamoDB Streams trigger:

```csharp
public class OutboxProcessor
{
    private readonly IMessageBroker _messageBroker;
    private readonly ICloudNativeOutboxStore _outbox;
    private readonly DynamoDbOutboxOptions _options; // IOptions<DynamoDbOutboxOptions>.Value

    public async Task ProcessStreamRecordsAsync(
        DynamoDBEvent dynamoEvent,
        CancellationToken ct)
    {
        foreach (var record in dynamoEvent.Records)
        {
            if (record.EventName != "INSERT")
                continue;

            var newImage = record.Dynamodb.NewImage;

            // Check if unpublished
            if (newImage.TryGetValue("isPublished", out var isPublished)
                && isPublished.BOOL)
                continue;

            // Read the key attributes by their CONFIGURED names, exactly as the store writes them.
            var messageId = newImage[_options.SortKeyAttribute].S;
            var partitionKey = newImage[_options.PartitionKeyAttribute].S;
            var payload = Convert.FromBase64String(newImage["payload"].S);

            // Publish to message broker
            await _messageBroker.PublishAsync(payload);

            // Mark as published
            await _outbox.MarkAsPublishedAsync(
                messageId,
                new PartitionKey(partitionKey),
                ct);
        }
    }
}
```

## Table Schema

The outbox uses the following DynamoDB table schema. The key and TTL attribute names shown are the
defaults; `PartitionKeyAttribute`, `SortKeyAttribute` and `TtlAttribute` rename them, and every read,
write and stream decode uses the configured names.

| Attribute | Type | Description |
|-----------|------|-------------|
| pk | String (HASH) | Partition key value |
| sk | String (RANGE) | Message ID (sort key) |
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
| ttl | Number | Unix timestamp for TTL expiration |

### Streams Configuration

The table is created with streams enabled:
- **StreamViewType**: `NEW_AND_OLD_IMAGES`
- Required for change feed subscription

### TTL Configuration

- TTL is enabled on the attribute named by `TtlAttribute` (default `ttl`)
- Only applied to published messages
- Default retention: 7 days (604800 seconds)

## Requirements

- .NET 9.0+
- AWS DynamoDB or DynamoDB Local
- `Excalibur.Data.Abstractions` for cloud-native interfaces
- `Excalibur.Data.DynamoDb` for DynamoDB SDK setup

## License

See LICENSE files in repository root.
