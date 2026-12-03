// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>
/// Test-side convenience that appends domain events by serializing them first, exactly as the repository
/// does, through <see cref="EventDataEncoder"/>. The stores themselves take only <see cref="EventData"/>.
/// </summary>
/// <remarks>
/// The default encoder uses the reflection-based <see cref="JsonEventSerializer"/> with its canonical
/// options, the same bytes a store wrote for an unconfigured host before serialization moved above the
/// store. A test exercising a particular serializer passes its own encoder.
/// </remarks>
public static class DomainEventAppendExtensions
{
	/// <summary>Gets the encoder the convenience overloads use when none is supplied.</summary>
	public static EventDataEncoder DefaultEncoder { get; } =
		new(new JsonEventSerializer(registry: null, allowAssemblyScan: true));

	/// <summary>Serializes domain events with the default encoder.</summary>
	public static IReadOnlyList<EventData> ToEventData(this IEnumerable<IDomainEvent> events,
		string? aggregateId = null, string? aggregateType = null) =>
		DefaultEncoder.Encode(events, aggregateId, aggregateType);

	/// <summary>Appends domain events, serialized with the default encoder.</summary>
	public static ValueTask<AppendResult> AppendAsync(
		this IEventStore store,
		string aggregateId,
		string aggregateType,
		IEnumerable<IDomainEvent> events,
		long expectedVersion,
		CancellationToken cancellationToken) =>
		store.AppendAsync(aggregateId, aggregateType, events, expectedVersion, DefaultEncoder, cancellationToken);

	/// <summary>Appends domain events, serialized with <paramref name="encoder"/>.</summary>
	public static ValueTask<AppendResult> AppendAsync(
		this IEventStore store,
		string aggregateId,
		string aggregateType,
		IEnumerable<IDomainEvent> events,
		long expectedVersion,
		EventDataEncoder encoder,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(store);
		ArgumentNullException.ThrowIfNull(encoder);
		return store.AppendAsync(aggregateId, aggregateType, Encode(encoder, events, aggregateId, aggregateType),
			expectedVersion, cancellationToken);
	}

	/// <summary>Appends domain events and stages the outbox, serialized with the default encoder.</summary>
	public static ValueTask<AppendResult> AppendWithOutboxStagingAsync(
		this ITransactionalEventStore store,
		string aggregateId,
		string aggregateType,
		IEnumerable<IDomainEvent> events,
		long expectedVersion,
		Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(store);
		return store.AppendWithOutboxStagingAsync(aggregateId, aggregateType,
			Encode(DefaultEncoder, events, aggregateId, aggregateType), expectedVersion, stageOutbox, cancellationToken);
	}

	/// <summary>Appends domain events with transactional projections, serialized with the default encoder.</summary>
	public static ValueTask<AppendResult> AppendWithProjectionsAsync(
		this ITransactionalProjectionEventStore store,
		string aggregateId,
		string aggregateType,
		IReadOnlyList<IDomainEvent> events,
		long expectedVersion,
		Func<ProjectionTransaction, CancellationToken, ValueTask> apply,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(store);
		return store.AppendWithProjectionsAsync(aggregateId, aggregateType,
			Encode(DefaultEncoder, events, aggregateId, aggregateType), expectedVersion, apply, cancellationToken);
	}

	/// <summary>Appends through transactional projections, serializing the pending events with the default encoder.</summary>
	public static ValueTask<AppendResult> AppendAsync(
		this ITransactionalProjectionCoordinator coordinator,
		IEventStore eventStore,
		string aggregateId,
		string aggregateType,
		IReadOnlyList<IDomainEvent> events,
		long expectedVersion,
		Func<StoredEvent, IDomainEvent> deserialize,
		Func<IDbTransaction, CancellationToken, ValueTask>? stageOutbox,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(coordinator);
		return coordinator.AppendAsync(eventStore, aggregateId, aggregateType, events,
			Encode(DefaultEncoder, events, aggregateId, aggregateType), expectedVersion, deserialize, stageOutbox,
			cancellationToken);
	}

	// A null sequence is passed through as null so a store's own argument check still fires.
	private static IReadOnlyList<EventData> Encode(EventDataEncoder encoder, IEnumerable<IDomainEvent>? events,
		string aggregateId, string aggregateType) =>
		events is null ? null! : encoder.Encode(events, aggregateId, aggregateType);
}
