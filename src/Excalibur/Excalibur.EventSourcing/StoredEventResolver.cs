// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Versioning;

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing;

/// <summary>
/// Turns a stored event into the domain event every reader folds: the erasure check, type resolution,
/// deserialization and upcasting, in that order. Every reader of the event store goes through this one
/// type, so an aggregate, a projection and a subscription never see the same stored event in two shapes.
/// </summary>
internal sealed class StoredEventResolver
{
	private readonly IEventSerializer _serializer;
	private readonly IUpcastingPipeline? _upcaster;

	/// <param name="serializer">The event serializer.</param>
	/// <param name="upcaster">The pipeline to upcast every versioned event through, or null to apply none.</param>
	internal StoredEventResolver(IEventSerializer serializer, IUpcastingPipeline? upcaster)
	{
		_serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
		_upcaster = upcaster;
	}

	/// <summary>
	/// Builds the resolver the host configured: the pipeline applies only when
	/// <see cref="UpcastingOptions.EnableAutoUpcastOnReplay"/> is set, which is the single switch for
	/// every reader.
	/// </summary>
	internal static StoredEventResolver Create(
		IEventSerializer serializer, IUpcastingPipeline? pipeline, IOptions<UpcastingOptions>? options) =>
		new(serializer, options?.Value.EnableAutoUpcastOnReplay == true ? pipeline : null);

	/// <summary>Builds the configured resolver from a service provider.</summary>
	internal static StoredEventResolver Create(IEventSerializer serializer, IServiceProvider services) =>
		new(serializer, ReplayPipeline(services));

	/// <summary>
	/// The pipeline every reader upcasts through, or null when the host has not enabled
	/// <see cref="UpcastingOptions.EnableAutoUpcastOnReplay"/>.
	/// </summary>
	internal static IUpcastingPipeline? ReplayPipeline(IServiceProvider services)
	{
		ArgumentNullException.ThrowIfNull(services);
		return services.GetService(typeof(IOptions<UpcastingOptions>)) is IOptions<UpcastingOptions> { Value.EnableAutoUpcastOnReplay: true }
			? services.GetService(typeof(IUpcastingPipeline)) as IUpcastingPipeline
			: null;
	}

	/// <summary>
	/// Resolves a stored event to its current-shape domain event.
	/// </summary>
	/// <returns>The event, or <see langword="null"/> exactly when the row is an erasure tombstone; what an
	/// erased row means is the caller's decision.</returns>
	/// <exception cref="InvalidOperationException">The row has no payload, deserializes to null, or an
	/// upcaster produced something that is not a domain event.</exception>
	internal IDomainEvent? Resolve(StoredEvent storedEvent)
	{
		if (ErasedEventMarker.IsErased(storedEvent.EventType))
		{
			return null;
		}

		var eventType = _serializer.ResolveType(storedEvent.EventType);
		var domainEvent = StoredEventPayload.RequireDecoded(
			_serializer.DeserializeEvent(StoredEventPayload.Require(storedEvent), eventType), storedEvent);
		return Upcast(domainEvent);
	}

	/// <summary>Upcasts an already-decoded event to its latest registered version.</summary>
	internal IDomainEvent Upcast(IDomainEvent domainEvent)
	{
		if (_upcaster is null || domainEvent is not IVersionedMessage)
		{
			return domainEvent;
		}

		return _upcaster.Upcast(domainEvent) as IDomainEvent
			?? throw new InvalidOperationException(
				$"Upcasting event '{domainEvent.EventId}' ({domainEvent.GetType().Name}) produced a message that is not "
				+ "an IDomainEvent. An upcaster registered for a stored event must produce an event; refusing to fold the "
				+ "old shape in its place.");
	}
}
