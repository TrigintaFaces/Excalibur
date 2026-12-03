using System.Text.Json.Serialization;

using Excalibur.Dispatch;

namespace Company.DispatchServerless.Messages;

/// <summary>
/// Action to create a new order.
/// </summary>
public sealed record CreateOrderAction(
    string OrderId,
    string CustomerId,
    decimal TotalAmount) : IDispatchAction;

/// <summary>
/// Response returned when an order was dispatched.
/// </summary>
public sealed record OrderDispatchedResponse(string OrderId, string Status);

/// <summary>
/// Response returned when a request could not be processed.
/// </summary>
public sealed record ErrorResponse(string Error);

/// <summary>
/// Source-generated JSON metadata for every type this function reads or writes, so serialization needs no
/// reflection and works when the function is trimmed or published as Native AOT.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CreateOrderAction))]
[JsonSerializable(typeof(OrderDispatchedResponse))]
[JsonSerializable(typeof(ErrorResponse))]
public sealed partial class ServerlessJsonContext : JsonSerializerContext;
