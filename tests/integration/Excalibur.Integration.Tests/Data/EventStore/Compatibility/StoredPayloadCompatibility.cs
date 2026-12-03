// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Domain.Model;

namespace Excalibur.Integration.Tests.Data.EventStore.Compatibility;

/// <summary>
/// A fixed pair of events, and the rows a relational event store wrote for them before event
/// serialization moved out of the store. The rows are captured fixtures: they were produced by the
/// providers themselves, against real databases, while each provider still serialized its own events.
/// </summary>
internal static class StoredPayloadCompatibility
{
	internal const string AggregateType = "CompatOrder";

	/// <summary>The aggregate id each capture variant used: without, then with, a type-info resolver.</summary>
	internal static readonly string[] Variants = ["reflection", "resolver"];

	internal static IReadOnlyList<IDomainEvent> CreateEvents(string variant) =>
	[
		new CompatOrderPlaced
		{
			EventId = "compat-" + variant + "-1",
			OccurredAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 891, TimeSpan.Zero),
			OrderId = "order-77",
			Total = 1234.56m,
			Status = CompatOrderStatus.Confirmed,
			Customer = "Zoë <&> \"quoted\" 日本",
			Note = null,
			Lines = [new CompatOrderLine { Sku = "A-1", Quantity = 2 }, new CompatOrderLine { Sku = "B-2", Quantity = 1 }],
			Metadata = new Dictionary<string, object>
			{
				["CorrelationId"] = "corr-1",
				["Attempt"] = 3,
				["Replayed"] = false,
				["Ticks"] = 638_000_000_000_000_000L,
				["Ratio"] = 0.25d,
			},
		},
		new CompatOrderShipped
		{
			EventId = "compat-" + variant + "-2",
			OccurredAt = new DateTimeOffset(2026, 3, 4, 6, 0, 0, TimeSpan.Zero),
			ShippedAt = new DateTimeOffset(2026, 3, 5, 0, 0, 0, TimeSpan.FromHours(2)),
			Parcels = 2,
			Metadata = null,
		},
	];

	internal static string FixturePath(string provider) => Path.Combine(
		AppContext.BaseDirectory, "Data", "EventStore", "Compatibility", "Fixtures", $"{provider}.rows-before-encoding-moved.json");

	internal static IReadOnlyList<CapturedRow> LoadFixture(string provider) =>
		JsonSerializer.Deserialize<List<CapturedRow>>(File.ReadAllText(FixturePath(provider)))
		?? throw new InvalidOperationException("Empty fixture " + provider);
}

/// <summary>One stored row as the provider returned it, with binary columns base64-encoded.</summary>
internal sealed record CapturedRow(
	string Variant,
	string EventId,
	string EventType,
	string EventData,
	string? Metadata,
	long Version,
	DateTimeOffset Timestamp);

internal enum CompatOrderStatus
{
	Pending,
	Confirmed,
}

internal sealed class CompatOrderLine
{
	public string Sku { get; init; } = string.Empty;

	public int Quantity { get; init; }
}

[MessageName("Compat.OrderPlaced")]
internal sealed class CompatOrderPlaced : IDomainEvent
{
	public string EventId { get; init; } = string.Empty;

	public DateTimeOffset OccurredAt { get; init; }

	public IDictionary<string, object>? Metadata { get; init; }

	public string OrderId { get; init; } = string.Empty;

	public decimal Total { get; init; }

	public CompatOrderStatus Status { get; init; }

	public string Customer { get; init; } = string.Empty;

	public string? Note { get; init; }

	public IReadOnlyList<CompatOrderLine> Lines { get; init; } = [];
}

[MessageName("Compat.OrderShipped")]
internal sealed class CompatOrderShipped : IDomainEvent
{
	public string EventId { get; init; } = string.Empty;

	public DateTimeOffset OccurredAt { get; init; }

	public IDictionary<string, object>? Metadata { get; init; }

	public DateTimeOffset ShippedAt { get; init; }

	public int Parcels { get; init; }
}

[MessageName(StoredPayloadCompatibility.AggregateType)]
internal sealed class CompatOrder : AggregateRoot
{
	public CompatOrder()
	{
	}

	public CompatOrder(string id)
		: base(id)
	{
	}

	public string? OrderId { get; private set; }

	public decimal Total { get; private set; }

	public CompatOrderStatus Status { get; private set; }

	public string? Customer { get; private set; }

	public int LineCount { get; private set; }

	public int Parcels { get; private set; }

	protected override bool ApplyEventInternal(IDomainEvent @event)
	{
		switch (@event)
		{
			case CompatOrderPlaced placed:
				OrderId = placed.OrderId;
				Total = placed.Total;
				Status = placed.Status;
				Customer = placed.Customer;
				LineCount = placed.Lines.Count;
				return true;
			case CompatOrderShipped shipped:
				Parcels = shipped.Parcels;
				return true;
			default:
				return false;
		}
	}
}

[JsonSerializable(typeof(CompatOrderPlaced))]
[JsonSerializable(typeof(CompatOrderShipped))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	UseStringEnumConverter = true)]
internal sealed partial class CompatEventContext : JsonSerializerContext;
