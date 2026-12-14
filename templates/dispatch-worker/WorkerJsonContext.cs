using System.Text.Json.Serialization;
using Company.DispatchWorker.Handlers;

namespace Company.DispatchWorker;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrderCreatedEvent))]
internal partial class WorkerJsonContext : JsonSerializerContext
{
}
