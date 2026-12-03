---
sidebar_position: 9
title: Streaming
description: Process data streams efficiently with Chunk, StreamingDocument, and IStreamingDocumentHandler
---

# Streaming Patterns

Dispatch provides helper types for memory-efficient streaming scenarios where data flows through the system as asynchronous sequences rather than complete collections.

## Before You Start

- **.NET 10.0**
- Install the required package:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Familiarity with [actions and handlers](../core-concepts/actions-and-handlers.md) and `IAsyncEnumerable<T>`

## When to Use Streaming

| Scenario | Solution |
|----------|----------|
| Large files (CSV, JSON, XML) | `IStreamingDocumentHandler<TDocument, TOutput>` |
| Positional awareness in streams | `Chunk<T>` with `WithChunkInfo()` |
| Documents with stream metadata | Derive from `StreamingDocument` |
| Single-item to stream conversion | `AsSingleChunk<T>()` |

## Chunk&lt;T&gt;

`Chunk<T>` is a lightweight `readonly record struct` that wraps streamed data with positional metadata. It enables handlers to know where they are in a stream without buffering the entire sequence.

### Properties

| Property | Type | Description |
|----------|------|-------------|
| `Data` | `T` | The data payload for this chunk |
| `Index` | `long` | Zero-based position in the stream |
| `IsFirst` | `bool` | Whether this is the first chunk |
| `IsLast` | `bool` | Whether this is the last chunk |
| `IsMiddle` | `bool` | Neither first nor last (computed) |
| `IsSingle` | `bool` | Both first and last (computed) |

### Basic Usage

```csharp
using Excalibur.Dispatch.Streaming;

await foreach (var chunk in stream.WithChunkInfo())
{
    if (chunk.IsFirst)
    {
        // Initialize resources, write headers, etc.
        Console.WriteLine("Starting stream processing...");
    }

    // Process the data
    await ProcessAsync(chunk.Data, chunk.Index);

    if (chunk.IsLast)
    {
        // Finalize, flush buffers, write footers
        Console.WriteLine($"Completed: {chunk.Index + 1} items processed");
    }
}
```

### Use Cases

#### First/Last Detection for Batch Boundaries

```csharp
public async IAsyncEnumerable<ProcessedRecord> ProcessBatchAsync(
    IAsyncEnumerable<RawRecord> records,
    [EnumeratorCancellation] CancellationToken cancellationToken)
{
    SqlTransaction? transaction = null;

    await foreach (var chunk in records.WithChunkInfo(cancellationToken))
    {
        if (chunk.IsFirst)
        {
            // Start transaction on first item
            transaction = await _connection.BeginTransactionAsync(cancellationToken);
        }

        var processed = await TransformAsync(chunk.Data, cancellationToken);
        yield return processed;

        if (chunk.IsLast && transaction is not null)
        {
            // Commit on last item
            await transaction.CommitAsync(cancellationToken);
        }
    }
}
```

#### Progress Tracking

```csharp
public async Task ProcessWithProgressAsync(
    IAsyncEnumerable<DataItem> items,
    long expectedCount,
    IProgress<double> progress,
    CancellationToken cancellationToken)
{
    await foreach (var chunk in items.WithChunkInfo(cancellationToken))
    {
        await ProcessItemAsync(chunk.Data, cancellationToken);

        // Report progress based on position
        var percentage = (double)(chunk.Index + 1) / expectedCount * 100;
        progress.Report(percentage);
    }
}
```

#### Writing Structured Output

```csharp
public async Task WriteJsonArrayAsync(
    IAsyncEnumerable<OrderDto> orders,
    Stream output,
    CancellationToken cancellationToken)
{
    await using var writer = new Utf8JsonWriter(output);

    await foreach (var chunk in orders.WithChunkInfo(cancellationToken))
    {
        if (chunk.IsFirst)
        {
            writer.WriteStartArray();
        }

        JsonSerializer.Serialize(writer, chunk.Data);

        if (chunk.IsLast)
        {
            writer.WriteEndArray();
            await writer.FlushAsync(cancellationToken);
        }
    }
}
```

### Performance Characteristics

`Chunk<T>` is a `readonly record struct`. Chunking uses one-item lookahead to determine `IsLast`; this does not establish allocation-free execution or bound memory retained by the source, payloads, asynchronous machinery or consumers.

## StreamingDocument

`StreamingDocument` is an abstract base record for documents that participate in streaming workflows. It provides standard metadata for correlating and ordering documents within a stream.

### Properties

| Property | Type | Description |
|----------|------|-------------|
| `StreamId` | `string` | Unique identifier for the stream |
| `SequenceNumber` | `long` | Zero-based position in the stream |
| `CorrelationId` | `string?` | Optional correlation ID for tracing |
| `Timestamp` | `DateTimeOffset` | When the document was created |
| `IsEndOfStream` | `bool` | Whether this is the terminal document |

### Creating Derived Types

```csharp
using Excalibur.Dispatch.Streaming;

// Domain-specific streaming document
public record ImportRecord(
    string StreamId,
    long SequenceNumber,
    string CustomerId,
    decimal Amount,
    DateTimeOffset TransactionDate) : StreamingDocument(StreamId, SequenceNumber);

// Usage
var record = new ImportRecord(
    StreamId: "import-batch-001",
    SequenceNumber: 42,
    CustomerId: "CUST-123",
    Amount: 150.00m,
    TransactionDate: DateTimeOffset.UtcNow)
{
    CorrelationId = "trace-abc-123",
    IsEndOfStream = false
};
```

### Use Cases

| Scenario | Example |
|----------|---------|
| Batch import/export | Each row in a CSV import is a `StreamingDocument` |
| Event replay | Replaying events from a stream with position tracking |
| Change data capture | CDC events with stream correlation |
| Pipeline processing | Documents flowing through multiple handlers |

## Extension Methods

The `ChunkExtensions` class provides methods for working with `IAsyncEnumerable<T>` streams.

### WithChunkInfo

Wraps each element with positional metadata:

```csharp
IAsyncEnumerable<string> lines = ReadLinesAsync(file);

// Transform to chunks with position info
IAsyncEnumerable<Chunk<string>> chunks = lines.WithChunkInfo();

await foreach (var chunk in chunks)
{
    Console.WriteLine($"Line {chunk.Index}: {chunk.Data}");
}
```

### AsSingleChunk

Creates a single-element chunked stream from a value:

```csharp
// When you have a single result but need to return IAsyncEnumerable<Chunk<T>>
var summary = new ReportSummary { /* ... */ };

await foreach (var chunk in summary.AsSingleChunk())
{
    // chunk.IsFirst == true
    // chunk.IsLast == true
    // chunk.IsSingle == true
    await ProcessSummaryAsync(chunk.Data);
}
```

This is useful when integrating single-item results with streaming APIs that expect `IAsyncEnumerable<Chunk<T>>`.

## IStreamingDocumentHandler

The `IStreamingDocumentHandler<TDocument, TOutput>` interface defines handlers that produce streams from documents.

### Interface Definition

```csharp
public interface IStreamingDocumentHandler<in TDocument, out TOutput>
    where TDocument : IDispatchDocument
{
    IAsyncEnumerable<TOutput> HandleAsync(
        TDocument document,
        IMessageContext context,
        CancellationToken cancellationToken);
}
```

### Implementation Example

```csharp
public class CsvImportHandler : IStreamingDocumentHandler<CsvDocument, ImportRecord>
{
    public async IAsyncEnumerable<ImportRecord> HandleAsync(
        CsvDocument document,
        IMessageContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long sequenceNumber = 0;

        await foreach (var line in document.ReadLinesAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fields = line.Split(',');

            yield return new ImportRecord(
                StreamId: document.BatchId,
                SequenceNumber: sequenceNumber++,
                CustomerId: fields[0],
                Amount: decimal.Parse(fields[1]),
                TransactionDate: DateTimeOffset.Parse(fields[2]));
        }
    }
}
```

### Registration

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    // CsvImportHandler is automatically registered
});
```

### Combining with Chunk&lt;T&gt;

Add positional metadata to streaming handler output:

```csharp
public class EnrichedCsvHandler : IStreamingDocumentHandler<CsvDocument, Chunk<ImportRecord>>
{
    private readonly CsvImportHandler _inner;

    public EnrichedCsvHandler(CsvImportHandler inner) => _inner = inner;

    public IAsyncEnumerable<Chunk<ImportRecord>> HandleAsync(
        CsvDocument document,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        return _inner.HandleAsync(document, cancellationToken)
            .WithChunkInfo(cancellationToken);
    }
}
```

## Streaming and the middleware pipeline

:::warning Streaming paths bypass the middleware pipeline
Streaming, progress, and document-stream dispatch paths — `DispatchStreamingAsync`,
`DispatchStreamAsync`, `DispatchTransformStreamAsync`, and `DispatchWithProgressAsync` — invoke their
handler directly and **do not execute the dispatch middleware pipeline**. Cross-cutting middleware
(validation, authorization, audit logging, metrics, circuit breaker, retry) registered with
`AppliesTo(MessageKinds.All)` or `MessageKinds.Document` **does not run** for streamed messages.
:::

The pipeline is typed on `IDispatchMessage` / `IMessageResult`. Streamed documents (`IDispatchDocument`)
and their pull-based `IAsyncEnumerable` results do not fit that request/response shape, so a
streaming-aware pipeline is a larger redesign tracked separately.

**Streaming is refused while authentication or authorization middleware is registered.** If a middleware whose stage is `Authentication` or `Authorization` applies to documents, every streaming call throws `InvalidOperationException` naming it, because the check you registered would not run. When each streaming handler performs its own authorization, opt in with:

```csharp
services.Configure<DispatchOptions>(o => o.Features.AllowStreamingWithoutPipelineSecurity = true);
```

Other bypassed middleware (logging, metrics, retry) is reported, not refused.

The framework never bypasses this surface silently. Per the "a seam either works or fails loud — never
silently degrades" principle, when a streaming dispatch runs while All/Document-scoped middleware is
registered, the framework emits a **one-time warning** naming exactly which middleware were skipped:

```text
warn: Excalibur.Dispatch.Delivery.Pipeline.StreamingPipeline
      Streaming dispatch path 'DispatchStreamAsync' bypasses 3 registered pipeline middleware
      (AuditLoggingMiddleware, MetricsLoggingMiddleware, CircuitBreakerMiddleware). Streaming/Progress/
      document-stream paths do not execute the dispatch middleware pipeline, so these cross-cutting
      behaviors are NOT applied to streamed messages.
```

**What to do when cross-cutting behavior must apply to streamed work:**

- Use a non-streaming dispatch path (action/event) where the middleware must run, then stream the result
  separately.
- Apply the cross-cutting concern **inside** your streaming handler (for example, authorize the request
  and emit audit/metrics events explicitly before yielding).

## Best Practices

### Memory Efficiency

```csharp
// Good: Stream processing without buffering
await foreach (var chunk in source.WithChunkInfo(cancellationToken))
{
    await ProcessAsync(chunk.Data);
}

// Avoid: Materializing entire stream defeats the purpose
var allChunks = await source.WithChunkInfo().ToListAsync(); // Don't do this
```

### Cancellation

```csharp
public async IAsyncEnumerable<Chunk<T>> ProcessAsync<T>(
    IAsyncEnumerable<T> source,
    [EnumeratorCancellation] CancellationToken cancellationToken)
{
    await foreach (var chunk in source.WithChunkInfo(cancellationToken))
    {
        // Check cancellation between operations
        cancellationToken.ThrowIfCancellationRequested();

        yield return chunk;
    }
}
```

### ConfigureAwait in Libraries

When implementing streaming handlers in library code:

```csharp
public async IAsyncEnumerable<TOutput> HandleAsync(
    TDocument document,
    IMessageContext context,
    [EnumeratorCancellation] CancellationToken cancellationToken)
{
    await using var reader = await OpenReaderAsync().ConfigureAwait(false);

    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
    {
        yield return MapToOutput(reader.Current);
    }
}
```

## See Also

- [Patterns Overview](./index.md) - All messaging and integration patterns
- [Kafka Transport](../transports/kafka.md) - Kafka streaming transport integration
- [Performance Overview](../performance/index.md) - Performance optimization strategies for high-throughput scenarios

## Related Documentation

- [Actions and Handlers](../core-concepts/actions-and-handlers.md) - Handler types overview
- [Dependency Injection](../core-concepts/dependency-injection.md) - Handler registration
- [Pipeline](../pipeline/) - Message processing pipeline
