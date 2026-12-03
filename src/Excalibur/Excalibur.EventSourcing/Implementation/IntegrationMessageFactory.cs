// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Versioning;

namespace Excalibur.EventSourcing.Implementation;

/// <summary>
/// Builds the outbox message for a single integration event.
/// </summary>
/// <remarks>
/// <para>
/// NON-GENERIC AND PURE, deliberately. Two callers must produce the same message for the same
/// event: the repository staging during a save, and a reconciling sweeper replaying an event it
/// read back from the event store. The sweeper walks a GLOBAL stream carrying every aggregate
/// type, so it cannot reach a member of <c>EventSourcedRepository&lt;TAggregate&gt;</c> at all --
/// and a second, parallel construction is exactly how the two would drift apart. One shared
/// function makes that divergence inexpressible rather than merely unlikely.
/// </para>
/// <para>
/// The clock and the payload serializer are PARAMETERS rather than captured state, which is what
/// keeps this callable from a non-generic host and keeps the function honest about everything it
/// depends on.
/// </para>
/// </remarks>
internal static class IntegrationMessageFactory
{
	/// <summary>
	/// Creates the outbox message for one integration event.
	/// </summary>
	internal static OutboundMessage Create(
		IDomainEvent @event,
		string aggregateId,
		string aggregateType,
		IPayloadSerializer payloadSerializer,
		TimeProvider timeProvider)
	{
		ArgumentNullException.ThrowIfNull(@event);
		ArgumentNullException.ThrowIfNull(payloadSerializer);
		ArgumentNullException.ThrowIfNull(timeProvider);

		var headers = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			[OutboxHeaderNames.AggregateId] = aggregateId,
			[OutboxHeaderNames.AggregateType] = aggregateType,
		};

		if (@event.Metadata is { Count: > 0 })
		{
			foreach (var kvp in @event.Metadata)
			{
				_ = headers.TryAdd(kvp.Key, kvp.Value);
			}
		}

		// Tenant and correlation identifiers travel in event metadata for outbox routing.
		var tenantId = @event.Metadata is not null && @event.Metadata.TryGetValue(OutboxHeaderNames.TenantId, out var tid)
			? tid?.ToString() : null;
		var correlationId = @event.Metadata is not null && @event.Metadata.TryGetValue(OutboxHeaderNames.CorrelationId, out var cid)
			? cid?.ToString() : null;
		var causationId = @event.Metadata is not null && @event.Metadata.TryGetValue(OutboxHeaderNames.CausationId, out var csid)
			? csid?.ToString() : null;

		return new OutboundMessage
		{
			// Idempotency key: the message id IS the event id, so a re-stage of the same event -- by a
			// retry or by a sweeper reading it back from the store -- presents the same identity and the
			// store can recognise it. A duplicate rejection alone does not establish equivalent content
			// or successful staging. EventId is a required, stable, per-event identifier on IDomainEvent.
			Id = @event.EventId,
			// The outbox message type a consumer routes on: the event's declared name, the same identity
			// the event store and the CloudEvents `type` carry.
			MessageType = MessageNameHelper.GetName(@event.GetType()),
			// The publisher reads framed messaging payloads; domain persistence has its own paired codec.
			Payload = payloadSerializer.SerializeObject(@event, @event.GetType()),
			Headers = headers,
			CreatedAt = timeProvider.GetUtcNow(),
			TenantId = tenantId,
			CorrelationId = correlationId,
			CausationId = causationId,
			// THE PARTITION IS THE STREAM, NOT THE TENANT. OutboundMessage's contract says messages
			// sharing a PartitionKey must be delivered in ascending SequenceNumber order, and the outbox
			// claims order by PartitionKey then SequenceNumber then creation time. Keying on the tenant
			// declared every aggregate a tenant owns to be ONE ordered partition -- a promise nothing
			// keeps, and one that serialises a tenant's whole event flow onto a single partition on any
			// transport honouring partition order. The stream is the unit that actually has an order.
			//
			// KNOWN GAP: SequenceNumber stays 0, which the contract defines as no explicit sequencing
			// requested, so ordering falls back to CreatedAt. The correct value is the event's stream
			// version, and the arithmetic differs between the staging call sites, so writing it from here
			// without settling that would produce a WRONG sequence number -- worse than the documented
			// unsequenced state, because the contract would then read as honoured. Tracked separately.
			PartitionKey = BuildStreamPartitionKey(tenantId, aggregateType, aggregateId),
		};
	}

	/// <summary>
	/// Builds the outbox partition key for an aggregate's event stream.
	/// </summary>
	/// <remarks>
	/// Tenant-qualified because an aggregate id is unique only within its tenant and type: two tenants
	/// using the same id must land in different partitions. The untenanted case omits the tenant segment
	/// rather than substituting a blank one, so an untenanted stream cannot collide with a tenant whose
	/// identifier is empty.
	/// </remarks>
	internal static string BuildStreamPartitionKey(string? tenantId, string aggregateType, string aggregateId) =>
		string.IsNullOrEmpty(tenantId)
			? $"{aggregateType}/{aggregateId}"
			: $"{tenantId}/{aggregateType}/{aggregateId}";
}
