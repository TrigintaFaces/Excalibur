# Excalibur.Outbox.Firestore

Google Cloud Firestore outbox store. It stores outbox messages and gives you a subscription over them; sending them is your code, and the subscription alone does not guarantee delivery (see Processing Messages below).

## Features

- **Transactional outbox pattern** with partition-aware storage
- **Real-time listeners** for push-based message processing
- **Automatic TTL cleanup** for published messages (via scheduled Cloud Functions)
- **Serverless-friendly** - designed for Cloud Functions triggers

## Installation

```bash
dotnet add package Excalibur.Outbox.Firestore
```

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseFirestore(firestore => firestore
        .ProjectId("my-gcp-project")
        .CollectionName("outbox"))));
```

Or via configuration:

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseFirestore(firestore => firestore.BindConfiguration("FirestoreOutbox"))));
```

### Local Development (Emulator)

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseFirestore(firestore => firestore
        .EmulatorHost("localhost:8080")
        .CollectionName("outbox"))));
```

### Service Account Credentials

```csharp
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseFirestore(firestore => firestore
        .ProjectId("my-gcp-project")
        .CredentialsPath("/path/to/service-account.json"))));

// Or supply the credentials inline:
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
    outbox.UseFirestore(firestore => firestore
        .ProjectId("my-gcp-project")
        .CredentialsJson("{ ... }"))));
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

### Processing Messages with Real-time Listener

**The subscription is a notification feed, not a delivery guarantee.** It reads; your loop sends and marks
published. Nothing in the framework sends from it, retries a failed send, or sweeps for a message it did not
deliver, so a loop built on the subscription alone is at-most-once:

| Case | What happens |
|---|---|
| Stored while no subscription was running | Delivered when a subscription starts |
| Feed retention | None. A listener is a live query with no stored position, and the subscription ignores the options passed to it ([listeners](https://firebase.google.com/docs/firestore/query-data/listen)) |
| Listener stops after an error, or a document cannot be read | `ReadChangesAsync` throws. Start a new subscription |
| Send failed and you recorded it with `IncrementRetryCountAsync` | Delivered again, immediately, with no backoff. Read `RetryCount` and stop at your own limit |
| Send failed and nothing was recorded | Not delivered again by a running subscription |
| Two subscriptions on one outbox | Both deliver every message. There is no lease |

```csharp
// Every unpublished message is delivered when the subscription starts, then each new one.
var subscription = await _outbox.SubscribeToNewMessagesAsync(null, ct);

await foreach (var change in subscription.ReadChangesAsync(ct))
{
    if (change.Document is null)
    {
        continue;
    }

    try
    {
        await _messageBroker.PublishAsync(change.Document);
        await _outbox.MarkAsPublishedAsync(change.DocumentId, change.PartitionKey, ct);
    }
    catch (Exception ex) when (change.Document.RetryCount < maxAttempts)
    {
        // Recording the failure rewrites the message, which puts it back on this feed.
        await _outbox.IncrementRetryCountAsync(change.DocumentId, change.PartitionKey, ex.Message, ct);
    }
    catch (Exception ex)
    {
        // Out of attempts: it stays unpublished in the store. Alert on it; the sweep below will see it too.
        _logger.LogError(ex, "Outbox message {MessageId} was not sent", change.DocumentId);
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

```csharp
var unpublished = await db.Collection("outbox")
    .WhereEqualTo("isPublished", false)
    .OrderBy("createdAt")
    .GetSnapshotAsync(ct);
```

Receivers must be idempotent on `MessageId`: the subscription and the sweep can both deliver a message.

### Using with Cloud Functions

For serverless scenarios, use Firestore triggers:

```csharp
[FirestoreFunction("outbox")]
public async Task ProcessOutboxMessage(
    FirestoreEvent<OutboxDocument> firestoreEvent,
    CancellationToken ct)
{
    var doc = firestoreEvent.Value;

    // Only process unpublished messages
    if (doc.IsPublished)
        return;

    var payload = Convert.FromBase64String(doc.Payload);

    // Publish to message broker
    await _messageBroker.PublishAsync(payload);

    // Mark as published
    await _outbox.MarkAsPublishedAsync(
        doc.MessageId,
        new PartitionKey(doc.PartitionKey),
        ct);
}
```

## Document Schema

The outbox uses the following Firestore document schema:

| Field | Type | Description |
|-------|------|-------------|
| messageId | String | Unique message identifier |
| partitionKey | String | Partition key value for querying |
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
| expireAt | Timestamp | TTL expiration timestamp |

### TTL Cleanup

Firestore does not have native TTL support. Use one of these approaches:

1. **Cloud Scheduler + Cloud Function**: Periodic cleanup function
2. **Firebase Extensions**: `firestore-bigquery-export` or custom extension
3. **Manual cleanup**: Call `CleanupOldMessagesAsync` periodically

Example Cloud Function for cleanup:

```csharp
[CloudSchedulerFunction("0 0 * * *")] // Daily at midnight
public async Task CleanupOutbox(CancellationToken ct)
{
    var partitions = await GetActivePartitionsAsync(ct);

    foreach (var partition in partitions)
    {
        await _outbox.CleanupOldMessagesAsync(
            new PartitionKey(partition),
            TimeSpan.FromDays(7),
            ct);
    }
}
```

## Requirements

- .NET 9.0+
- Google Cloud Firestore or Firestore Emulator
- `Excalibur.Data.Abstractions` for cloud-native interfaces
- `Excalibur.Data.Firestore` for Firestore SDK setup

## License

See LICENSE files in repository root.
