// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Serializes the kits' fixture events the way a host does, so every arm appends <see cref="EventData"/>
/// built by the framework's own encoder rather than bytes a kit invented.
/// </summary>
internal static class ConformanceEventEncoding
{
	internal static readonly EventDataEncoder Encoder = new(
		new AotJsonEventSerializer(ConformanceEventContext.Default, typeof(TestDomainEvent)),
		ConformanceEventContext.Default);

	internal static IReadOnlyList<EventData> Encode(IEnumerable<IDomainEvent> events, string aggregateId, string aggregateType) =>
		Encoder.Encode(events, aggregateId, aggregateType);

	internal static ValueTask<AppendResult> AppendEventsAsync(
		this IEventStore store,
		string aggregateId,
		string aggregateType,
		IEnumerable<IDomainEvent> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(store);
		return store.AppendAsync(aggregateId, aggregateType, Encode(events, aggregateId, aggregateType), expectedVersion,
			cancellationToken);
	}
}

/// <summary>Generated serialization metadata for the kits' fixture event and its metadata values.</summary>
[JsonSerializable(typeof(TestDomainEvent))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class ConformanceEventContext : JsonSerializerContext;
