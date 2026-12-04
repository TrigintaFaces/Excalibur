// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing;

/// <summary>
/// A serialized event, as an <see cref="IEventStore"/> receives it for append.
/// </summary>
/// <remarks>
/// <para>
/// The store persists <see cref="Data"/> and <see cref="Metadata"/> exactly as given. Serialization happens
/// above the store, with the host's <see cref="Excalibur.Dispatch.IEventSerializer"/>, so the bytes a store
/// writes are the bytes every reader decodes, whichever provider is configured.
/// <see cref="EventDataEncoder"/> builds an instance from a domain event.
/// </para>
/// </remarks>
public sealed class EventData
{
	/// <summary>
	/// Initializes a new instance of the <see cref="EventData"/> class.
	/// </summary>
	/// <param name="eventId">The event's unique identifier. Must not be <see langword="null"/>, empty, or white space.</param>
	/// <param name="eventType">The stored event type name. Must not be <see langword="null"/>, empty, or white space.</param>
	/// <param name="occurredAt">
	/// When the event occurred; stored as the event's timestamp. It is normalised to UTC (the same instant with a
	/// zero offset), so every provider stores and returns it identically whatever offset the event was stamped with.
	/// </param>
	/// <param name="data">The serialized event payload.</param>
	/// <param name="metadata">
	/// The serialized event metadata, or <see langword="null"/> when the event carries none. An empty sequence is
	/// also treated as no metadata: it is what a <see langword="null"/> byte array converts to, and it is never a
	/// valid encoding of metadata.
	/// </param>
	/// <exception cref="ArgumentException">
	/// <paramref name="eventId"/> or <paramref name="eventType"/> is empty or white space, or carries
	/// leading or trailing whitespace. A padded value is refused rather than trimmed — see
	/// <see cref="StreamIdentity"/> for why.
	/// </exception>
	/// <exception cref="ArgumentNullException"><paramref name="eventId"/> or <paramref name="eventType"/> is <see langword="null"/>.</exception>
	public EventData(
		string eventId,
		string eventType,
		DateTimeOffset occurredAt,
		ReadOnlyMemory<byte> data,
		ReadOnlyMemory<byte>? metadata)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
		// ThrowIfNullOrWhiteSpace rejects a value made ONLY of whitespace; it admits "evt-1 ". The event
		// id is part of the stored identity key and the event type is what a reader resolves to a CLR
		// type, so a padded value either addresses the wrong row under padded SQL comparison or resolves
		// to no type at all. Refused here, at construction, rather than at whichever provider notices.
		StreamIdentity.ThrowIfSurroundingWhitespace(eventId, nameof(eventId));
		StreamIdentity.ThrowIfSurroundingWhitespace(eventType, nameof(eventType));
		EventId = eventId;
		EventType = eventType;
		OccurredAt = occurredAt.ToUniversalTime();
		Data = data;
		Metadata = metadata is { IsEmpty: false } ? metadata : null;
	}

	/// <summary>Gets the event's unique identifier.</summary>
	/// <value>The event identifier.</value>
	public string EventId { get; }

	/// <summary>Gets the stored event type name.</summary>
	/// <value>The event type name readers resolve to a CLR type.</value>
	public string EventType { get; }

	/// <summary>Gets when the event occurred.</summary>
	/// <value>The event's occurrence time, in UTC.</value>
	public DateTimeOffset OccurredAt { get; }

	/// <summary>Gets the serialized event payload.</summary>
	/// <value>The payload bytes.</value>
	public ReadOnlyMemory<byte> Data { get; }

	/// <summary>Gets the serialized event metadata.</summary>
	/// <value>The metadata bytes, or <see langword="null"/> when the event carries no metadata.</value>
	public ReadOnlyMemory<byte>? Metadata { get; }
}
