using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

if (RuntimeFeature.IsDynamicCodeSupported)
{
    throw new InvalidOperationException("Run the published native executable.");
}
var path = Path.Combine(Path.GetTempPath(), $"sqlite-native-retry-{Guid.NewGuid():N}.db");
try
{
    var store = new SqliteEventStore($"Data Source={path};Pooling=False",
        NullLogger<SqliteEventStore>.Instance, new Tenant("native-tenant"),
        Options.Create(new TenantContextOptions { RequireTenant = true }));
    // The store appends serialized events; the encoder serializes them reflection-free.
    var encoder = new EventDataEncoder(new AotJsonEventSerializer(ProbeJson.Default, typeof(Added)), ProbeJson.Default);
    IReadOnlyList<EventData> E(params IDomainEvent[] events) => encoder.Encode(events, "stream", "Order");
    var original = await store.AppendAsync("stream", "Order", E(new Added("A"), new Added("B")), -1, CancellationToken.None);
    Require(original.Outcome == AppendOutcome.Committed, "initial commit");
    Require((await store.AppendAsync("stream", "Order", E(new Added("C")), 1, CancellationToken.None)).Outcome == AppendOutcome.Committed, "later append");
    var retry = await store.AppendAsync("stream", "Order", E(new Added("A"), new Added("B")), -1, CancellationToken.None);
    Require(retry.Outcome == AppendOutcome.AlreadyCommitted && retry.FirstEventPosition == original.FirstEventPosition
        && retry.LastEventPosition == original.LastEventPosition, "original receipt");
    Require((await store.AppendAsync("stream", "Order", E(new Added("X"), new Added("B")), -1, CancellationToken.None)).Outcome == AppendOutcome.ConcurrencyConflict, "partial witness rejection");
    Require((await store.AppendAsync("stream", "Order", E(new Added("A")), 2, CancellationToken.None)).Outcome == AppendOutcome.Failed, "matching-head overlap rejection");
    var loaded = await store.LoadAsync("stream", "Order", CancellationToken.None);
    Require(loaded.Select(e => e.EventId).SequenceEqual(["A", "B", "C"]), "persisted history");
    using (var metadata = JsonDocument.Parse(loaded[0].Metadata!))
    {
        Require(metadata.RootElement.GetProperty("actor").GetString() == "native", "generated metadata serialization");
    }
    var callbacks = 0;
    var transactionResult = await store.AppendWithProjectionsAsync("stream", "Order", E(new Added("D")), 2,
        (transaction, _) =>
        {
            callbacks++;
            Require(transaction.History.Count == 3, "transactional history");
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
    Require(transactionResult.Outcome == AppendOutcome.Committed && callbacks == 1, "transactional append");
    var transactionRetry = await store.AppendWithProjectionsAsync("stream", "Order", E(new Added("D")), 2,
        (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None);
    Require(transactionRetry.Outcome == AppendOutcome.Unknown && callbacks == 1, "transactional retry does not rerun callback");
    try
    {
        _ = await store.AppendWithProjectionsAsync("stream", "Order", E(new Added("E")), 3,
            (_, _) => throw new InvalidOperationException("probe rollback"), CancellationToken.None);
        throw new InvalidOperationException("Callback failure was not propagated.");
    }
    catch (InvalidOperationException error) when (error.Message == "probe rollback") { }
    Require((await store.LoadAsync("stream", "Order", CancellationToken.None)).Count == 4, "callback rollback");
    Console.WriteLine("PASS: native SQLite append, retry, rejection, load, metadata, transactional history and callback rollback.");
}
finally
{
    File.Delete(path);
    File.Delete(path + "-wal");
    File.Delete(path + "-shm");
}

static void Require(bool condition, string scenario)
{
    if (!condition) { throw new InvalidOperationException(scenario); }
}

internal sealed record Tenant(string TenantId) : ITenantContext { public bool HasTenant => true; }

[MessageName("Sqlite.NativeProbe.Added")]
internal sealed record Added(string EventId) : IDomainEvent
{
    public string AggregateId => "stream";
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public IDictionary<string, object>? Metadata { get; init; } = new Dictionary<string, object> { ["actor"] = "native" };
}

[JsonSerializable(typeof(Added))]
[JsonSerializable(typeof(string))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class ProbeJson : JsonSerializerContext;
