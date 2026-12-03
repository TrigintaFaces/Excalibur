// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>
/// Serializes domain events into the <see cref="EventData"/> an <see cref="IEventStore"/> appends.
/// </summary>
/// <remarks>
/// <para>
/// This is the one place event payloads and metadata are encoded for storage. The payload is written by
/// the host's <see cref="IEventSerializer"/>, the same serializer every reader decodes with, so what a
/// store persists is readable by every consumer of it regardless of the provider. The stored type name is
/// the event's declared <see cref="MessageNameAttribute"/> name.
/// </para>
/// <para>
/// Metadata is written as a JSON object in the canonical event wire format. With a source-generated
/// type-info resolver, each metadata value is serialized through it and an event type the resolver does
/// not declare is refused before anything is written. Without one, metadata is serialized by reflection,
/// which works only where reflection-based serialization is enabled; under Native AOT the resolver is
/// required.
/// </para>
/// <para>
/// An instance is immutable and safe for concurrent use. Construct it once per host.
/// </para>
/// </remarks>
public sealed class EventDataEncoder
{
	private readonly IEventSerializer _serializer;
	private readonly JsonSerializerOptions? _resolverOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="EventDataEncoder"/> class.
	/// </summary>
	/// <param name="serializer">The host's event serializer, which encodes every payload.</param>
	/// <param name="typeInfoResolver">
	/// The host's source-generated event type-info resolver, or <see langword="null"/> to serialize metadata
	/// by reflection.
	/// </param>
	/// <exception cref="ArgumentNullException"><paramref name="serializer"/> is <see langword="null"/>.</exception>
	public EventDataEncoder(IEventSerializer serializer, IJsonTypeInfoResolver? typeInfoResolver = null)
	{
		_serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
		if (typeInfoResolver is not null)
		{
			// The resolver supplies type metadata only; the canonical options fix the wire format, so
			// metadata written with a resolver is byte-identical to metadata written by reflection.
			_resolverOptions = EventSerializationDefaults.CreateCanonicalOptions();
			_ = EventSerializationDefaults.TryApplyTypeInfoResolver(_resolverOptions, typeInfoResolver);
		}
	}

	/// <summary>
	/// Serializes one domain event.
	/// </summary>
	/// <param name="domainEvent">The event to serialize.</param>
	/// <param name="aggregateId">The stream the event is destined for; reported when the event is refused.</param>
	/// <param name="aggregateType">The aggregate type the event is destined for; reported when the event is refused.</param>
	/// <returns>The serialized event.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="domainEvent"/> is <see langword="null"/>.</exception>
	/// <exception cref="EventTypeNotDeclaredException">
	/// A type-info resolver is configured and does not declare the event's runtime type.
	/// </exception>
	/// <exception cref="InvalidOperationException">
	/// The event's type declares no <see cref="MessageNameAttribute"/>, or the event carries metadata, no
	/// resolver is configured, and reflection-based serialization is unavailable.
	/// </exception>
	public EventData Encode(IDomainEvent domainEvent, string? aggregateId, string? aggregateType)
	{
		ArgumentNullException.ThrowIfNull(domainEvent);
		return Encode([domainEvent], aggregateId, aggregateType)[0];
	}

	/// <summary>
	/// Serializes a batch of domain events, preserving their order.
	/// </summary>
	/// <param name="events">The events to serialize.</param>
	/// <param name="aggregateId">The stream the events are destined for; reported when an event is refused.</param>
	/// <param name="aggregateType">The aggregate type the events are destined for; reported when an event is refused.</param>
	/// <returns>The serialized events, one per input event, in the same order.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="events"/> or one of its elements is <see langword="null"/>.</exception>
	/// <exception cref="EventTypeNotDeclaredException">An event's runtime type is not declared by the configured resolver.</exception>
	/// <exception cref="InvalidOperationException">An event cannot be serialized; see <see cref="Encode(IDomainEvent, string?, string?)"/>.</exception>
	public IReadOnlyList<EventData> Encode(IEnumerable<IDomainEvent> events, string? aggregateId, string? aggregateType)
	{
		var named = events.AsNamedEvents();
		var encoded = new EventData[named.Count];
		for (var i = 0; i < encoded.Length; i++)
		{
			var (domainEvent, eventType) = named[i];
			if (_resolverOptions is not null)
			{
				EnsureDeclared(domainEvent, _resolverOptions, aggregateId, aggregateType);
			}

			var metadata = domainEvent.Metadata is { } values ? SerializeMetadata(values) : null;
			encoded[i] = new EventData(
				domainEvent.EventId,
				eventType,
				domainEvent.OccurredAt,
				_serializer.SerializeEvent(domainEvent),
				metadata is null ? (ReadOnlyMemory<byte>?)null : metadata);
		}

		return encoded;
	}

	// The serializer reports a missing declaration as NotSupportedException carrying only a message; it is
	// re-raised with the offending type and the targeted stream as data, so a caller can act on it without
	// parsing prose. The original is kept as the inner exception: it names the resolver that was consulted.
	private static void EnsureDeclared(IDomainEvent domainEvent, JsonSerializerOptions options, string? aggregateId,
		string? aggregateType)
	{
		var eventType = domainEvent.GetType();
		try
		{
			_ = options.GetTypeInfo(eventType);
		}
		catch (NotSupportedException ex)
		{
			throw new EventTypeNotDeclaredException(eventType, aggregateId, aggregateType, ex);
		}
	}

	private byte[] SerializeMetadata(IDictionary<string, object> metadata)
	{
		if (_resolverOptions is not null)
		{
			return EventSerializationDefaults.SerializeMetadataWithResolver(metadata, _resolverOptions);
		}

		if (!RuntimeFeature.IsDynamicCodeSupported || !JsonSerializer.IsReflectionEnabledByDefault)
		{
			throw new InvalidOperationException(
				"Event metadata cannot be serialized: reflection-based serialization is unavailable (Native AOT, or "
				+ "the System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault switch is off) and no "
				+ "source-generated type-info resolver is configured. Register your JsonSerializerContext with "
				+ "AddAotEventSerializer(context), or construct the encoder with a resolver.");
		}

		return JsonSerializer.SerializeToUtf8Bytes(
			metadata, EventSerializationDefaults.Canonical.GetTypeInfo(typeof(IDictionary<string, object>)));
	}
}
