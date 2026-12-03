// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>
/// Appends domain events by encoding them first, as the repository does, so an append benchmark still
/// measures serialization plus the store, the same work it measured when stores serialized themselves.
/// </summary>
internal static class DomainEventAppend
{
	private static readonly EventDataEncoder Encoder = new(new JsonEventSerializer(registry: null, allowAssemblyScan: true));

	internal static ValueTask<AppendResult> AppendAsync(
		this IEventStore store,
		string aggregateId,
		string aggregateType,
		IEnumerable<IDomainEvent> events,
		long expectedVersion,
		CancellationToken cancellationToken) =>
		store.AppendAsync(aggregateId, aggregateType, Encoder.Encode(events, aggregateId, aggregateType), expectedVersion,
			cancellationToken);
}
