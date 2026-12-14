// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Abstractions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using CoreDispatcher = Excalibur.Dispatch.Delivery.Dispatcher;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// The per-message steps of an inbound endpoint, shared by the pump and the serverless dispatcher: resolve
/// the type, decide the tenant, resolve the selected scoped dispatcher and check finite admission,
/// restore and deserialize continuing bodies, dispatch through that same scope, and classify the result.
/// </summary>
internal sealed partial class TransportMessageProcessor(
	string transportName,
	IServiceProvider services,
	TransportConsumerOptions options,
	IPayloadSerializer serializer,
	TimeProvider timeProvider,
	bool brokerCountsDeliveries,
	ILogger logger,
	PayloadRestoringTransportReceiver? deferredRestorer = null)
{
	private readonly string _transportName = transportName;
	private readonly IServiceProvider _services = services;
	private readonly IServiceScopeFactory _scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
	private readonly TransportConsumerOptions _options = options;
	private readonly IPayloadSerializer _serializer = serializer;
	private readonly TimeProvider _timeProvider = timeProvider;
	private readonly bool _brokerCountsDeliveries = brokerCountsDeliveries;
	private readonly ILogger _logger = logger;
	private readonly PayloadRestoringTransportReceiver? _deferredRestorer = deferredRestorer;

	internal enum OutcomeKind
	{
		Acknowledge,
		Requeue,
		Retry,
		DeadLetter,
	}

	internal Task<Outcome> DispatchAsync(TransportReceivedMessage message, CancellationToken cancellationToken) =>
		DispatchAsync(message, null, cancellationToken);

	internal async Task<Outcome> DispatchAsync(
		TransportReceivedMessage message,
		TransportProcessingSession? processingSession,
		CancellationToken cancellationToken)
	{
		_ = message.TryGetCloudEvent(out var cloudEvent);
		if (message.TryGetCloudEventDecodeError(out var decodeError))
		{
			return Outcome.DeadLetter($"the CloudEvent could not be decoded: {decodeError.Message}");
		}

		var typeName = cloudEvent?.Type ?? message.MessageType
			?? (message.Properties.TryGetValue("message-type", out var header) ? header as string : null);
		if (string.IsNullOrEmpty(typeName)
			|| !MessageTypeRegistry.TryGetType(typeName, out var type)
			|| !typeof(IDispatchMessage).IsAssignableFrom(type))
		{
			return Outcome.DeadLetter($"the message type '{typeName}' is not a registered Dispatch message");
		}

		if (!TryResolveTenant(message, cloudEvent, out var tenantId, out var tenantProblem))
		{
			return Outcome.DeadLetter(tenantProblem);
		}

		var scope = _scopeFactory.CreateAsyncScope();
		await using (scope.ConfigureAwait(false))
		{
			// Resolve the selected dispatcher once, before opening the body. Ordinary DI initialization
			// can run here; only the admission query itself is a metadata-only operation.
			// Resolution and disposal stay outside the dispatch-time missing-handler catch below.
			var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
			if (dispatcher is CoreDispatcher standard && standard.CanProveUnhandled(type))
			{
				cancellationToken.ThrowIfCancellationRequested();
				return Unhandled(typeName, message.DeliveryId);
			}

			if (_deferredRestorer is not null)
			{
				// The same receiver retains ownership of body/CloudEvent mutation and restoration
				// markers. Its gate covers restoration only, under this delivery's processing token.
				await _deferredRestorer.RestoreDeferredAsync(message, cancellationToken).ConfigureAwait(false);
			}

			// The receiver has already classified this failure. Preserve that known outcome if shutdown
			// arrives before the processing permit; the pump will still bound its settlement.
			if (message.ProviderData.TryGetValue(TransportPayloadProtection.RestoreFailedProviderData, out var restoreFailure))
			{
				return Outcome.DeadLetter(restoreFailure as string ?? "the protected body could not be restored");
			}

			if (processingSession is not null)
			{
				// The standard wrapper serializes its own restoration and may overlap another delivery's
				// handler. Keep payload extraction, fallback protection and dispatch within the run limit.
				cancellationToken = await processingSession.EnterDispatchAsync().ConfigureAwait(false);
			}

			var payload = Payload(message, cloudEvent);

			// A body the sender protected (encrypted) travels with its marker; it is restored before it is read. With
			// no protector registered, or a body that does not restore, the message cannot be read and is not retried.
			var marker = (message.Properties.TryGetValue(TransportPayloadProtection.MarkerItem, out var markerValue) ? markerValue as string : null)
				?? cloudEvent?[CloudEventPayloadProtection.MarkerAttribute] as string;
			// A receiver used directly restores the body itself and records it; restoring it again would fail.
			if (marker is not null && !message.ProviderData.ContainsKey(TransportPayloadProtection.RestoredProviderData))
			{
				if (_services.GetService<ITransportPayloadProtector>() is not { } protector)
				{
					return Outcome.DeadLetter("the body is protected and no ITransportPayloadProtector is registered to restore it");
				}

				try
				{
					payload = (await protector.UnprotectAsync(payload, marker, tenantId, cancellationToken).ConfigureAwait(false)).ToArray();
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					return Outcome.DeadLetter($"the protected body could not be restored: {ex.Message}");
				}
			}

			IDispatchMessage dispatchMessage;
			try
			{
				dispatchMessage = (IDispatchMessage)_serializer.DeserializeObject(payload, type);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				return Outcome.DeadLetter($"the payload did not deserialize as '{typeName}': {ex.Message}");
			}

			var context = CreateContext(dispatchMessage, scope.ServiceProvider, message, cloudEvent, marker, tenantId, typeName);

			Outcome outcome;
			try
			{
				var result = await dispatcher.DispatchAsync(dispatchMessage, context, cancellationToken).ConfigureAwait(false);
				outcome = Classify(result, typeName, message.DeliveryId);
			}
			catch (Excalibur.Dispatch.Exceptions.HandlerNotRegisteredException)
			{
				// The command or document counterpart of an event with no handler: nothing here handles it.
				outcome = Unhandled(typeName, message.DeliveryId);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				outcome = Outcome.Retry(ex.Message);
			}

			if (outcome.Kind == OutcomeKind.Retry)
			{
				outcome = outcome with { DurableAttempts = await DurableAttemptsAsync(scope.ServiceProvider, message, type).ConfigureAwait(false) };
			}

			return outcome;
		}
	}

	private MessageContext CreateContext(
		IDispatchMessage dispatchMessage,
		IServiceProvider scopedServices,
		TransportReceivedMessage message,
		CloudEvent? cloudEvent,
		string? marker,
		string? tenantId,
		string typeName)
	{
		var context = new MessageContext(dispatchMessage, scopedServices)
		{
			CorrelationId = message.CorrelationId,
		};
		if (message.MessageId is { } messageId)
		{
			context.MessageId = messageId;
		}
		else
		{
			LogUnkeyed(_transportName, message.DeliveryId);
		}

		if (cloudEvent is not null)
		{
			context.Items["cloudevent"] = cloudEvent;

			// The event's own lineage, under the names this framework's encoder writes. Without it the handler
			// is handed freshly generated identifiers and a correlation chain ends at every transport hop,
			// with nothing in the handler to show it.
			if (cloudEvent["correlationid"] is string { Length: > 0 } correlation)
			{
				context.CorrelationId = correlation;
			}

			if (cloudEvent["causationid"] is string { Length: > 0 } cause)
			{
				context.CausationId = cause;
			}
		}

		// The headers the message arrived with, where the pipeline reads values a sender carried outside the
		// body (a signature, for one) on a path that is not a CloudEvent.
		context.Items["transport.properties"] = message.Properties;

		// What a HANDLER is allowed to read about the delivery: the transport's name, the delivery and
		// message identifiers, and lookups into the broker's own properties and native values (a Kafka
		// partition and offset, an Azure Service Bus sequence number). Typed, so nothing a sender writes on
		// the wire can forge it, and set only here -- a dispatch no transport delivered reads null and pays
		// for nothing. The Items entry above stays: middleware reads it, and it is a different audience.
		context.SetTransportDeliveryFeature(_transportName, message);
		if (marker is not null)
		{
			context.Items[TransportPayloadProtection.RestoredItem] = marker;
		}

		if (tenantId is not null)
		{
			context.GetOrCreateIdentityFeature().TenantId = tenantId;
		}

		context.SetMessageType(typeName);
		context.SetReceivedTimestampUtc(_timeProvider.GetUtcNow());

		// Received from outside the process: middleware that verifies or refuses inbound traffic reads this.
		context.SetMessageDirection(MessageDirection.Inbound);

		return context;
	}

	private Outcome Classify(IMessageResult result, string typeName, string deliveryId)
	{
		// Nothing handles this message here, and redelivering it changes nothing: it is dead-lettered at once
		// rather than requeued until the attempt limit, unless the endpoint declared that it receives types it
		// does not handle. Before the success check below only because it is a failure that must not be retried.
		if (result.Disposition == MessageDisposition.Unhandled)
		{
			return Unhandled(typeName, deliveryId);
		}

		if (result.Disposition == MessageDisposition.InFlightElsewhere)
		{
			return Outcome.Requeue;
		}

		if (result.Succeeded || result.Disposition == MessageDisposition.SuppressedAsDuplicate)
		{
			return Outcome.Acknowledge;
		}

		if (result.ValidationResult is not null || result.AuthorizationResult is not null)
		{
			return Outcome.DeadLetter(result.ErrorMessage ?? "the message was refused by validation or authorization");
		}

		return Outcome.Retry(result.ErrorMessage ?? result.ProblemDetails?.Detail ?? "the handler failed");
	}

	private Outcome Unhandled(string typeName, string deliveryId)
	{
		if (_options.AcknowledgeUnhandledMessages)
		{
			LogUnhandledAcknowledged(_transportName, deliveryId, typeName);
			return Outcome.Acknowledge;
		}

		return Outcome.DeadLetter($"no handler is registered for the message type '{typeName}'");
	}

	private bool TryResolveTenant(TransportReceivedMessage message, CloudEvent? cloudEvent, out string? tenantId, out string problem)
	{
		problem = string.Empty;
		var fromCloudEvent = cloudEvent?["tenantid"] as string;
		var fromProperty = message.Properties.TryGetValue("tenant-id", out var raw) ? raw as string : null;
		switch (_options.Tenancy)
		{
			case EndpointTenancy.PerEndpoint:
				tenantId = _options.TenantId;
				var named = fromCloudEvent ?? fromProperty;
				if (named is not null && !string.Equals(named, tenantId, StringComparison.Ordinal))
				{
					problem = $"the message names tenant '{named}' but the endpoint serves '{tenantId}'";
					return false;
				}

				return true;

			case EndpointTenancy.FromMessage:
				tenantId = fromCloudEvent ?? fromProperty;
				if (string.IsNullOrEmpty(tenantId))
				{
					problem = "the endpoint takes its tenant from the message and the message names none";
					return false;
				}

				// THE TERM IS PUBLISHER-SUPPLIED, SO THIS IS A TRUST BOUNDARY AND NOT PLUMBING. On this
				// endpoint mode the value comes from a CloudEvent attribute or a message property, so
				// whoever can write to the broker chooses it. Each refusal below names its own rule, because
				// the problem string is what a dead-lettered message carries and an operator has to act on
				// it without reading our source.
				if (string.IsNullOrWhiteSpace(tenantId))
				{
					// Not the untenanted sentinel and not a tenant. The stored-value conversion maps
					// whitespace to UNTENANTED, so admitting this makes one message tenanted at ingress and
					// untenanted at the store -- two layers disagreeing about whether it is scoped at all.
					problem = "the message names a tenant that is only whitespace";
					return false;
				}

				if (TenantId.HasSurroundingWhitespace(tenantId))
				{
					// The dangerous one, and it is not a formatting complaint. The term is compared Ordinal
					// in .NET, so a padded value is a DIFFERENT tenant here; SQL comparison blank-pads the
					// shorter operand under every collation, binary ones included, so to a relational store
					// it is the SAME one. Admitting it lets a publisher address another tenant's partition
					// with a value this process believes belongs to somebody else.
					problem =
						$"the message names tenant '{tenantId}', which has leading or trailing whitespace; a "
						+ "padded identifier collides with its trimmed form in a store that compares padded "
						+ "values";
					return false;
				}

				if (tenantId.Length > TenantId.MaxLength)
				{
					// Refused where the cause is visible rather than as a truncation or a constraint error
					// inside a provider. TenantId's own remarks give this reasoning for rejecting at
					// construction; this path never constructs one, so it has to make the check itself.
					problem =
						$"the message names a tenant of {tenantId.Length} characters, longer than the "
						+ $"{TenantId.MaxLength} every shipped provider can store whole";
					return false;
				}

				if (fromCloudEvent is not null && fromProperty is not null && !string.Equals(fromCloudEvent, fromProperty, StringComparison.Ordinal))
				{
					problem = "the message names two different tenants";
					return false;
				}

				return true;

			default:
				tenantId = null;
				return true;
		}
	}

	private static byte[] Payload(TransportReceivedMessage message, CloudEvent? cloudEvent) =>
		cloudEvent?.Data switch
		{
			byte[] bytes => bytes,
			ReadOnlyMemory<byte> memory => memory.ToArray(),
			string text => Encoding.UTF8.GetBytes(text),
			JsonElement element => Encoding.UTF8.GetBytes(element.GetRawText()),
			_ => message.Body.ToArray(),
		};

	[LoggerMessage(TransportAbstractionsEventId.PumpMessageUnhandledAcknowledged, LogLevel.Warning,
		"Inbound pump for transport {TransportName}: message {DeliveryId} of type {MessageType} has no handler and was acknowledged because the endpoint is configured to acknowledge unhandled messages.")]
	private partial void LogUnhandledAcknowledged(string transportName, string deliveryId, string messageType);

	[LoggerMessage(TransportAbstractionsEventId.PumpMessageUnkeyed, LogLevel.Debug,
		"Inbound pump for transport {TransportName}: message {DeliveryId} carries no identity that survives redelivery, so no deduplication applies to it.")]
	private partial void LogUnkeyed(string transportName, string deliveryId);

	/// <summary>
	/// The failed attempts the inbox store has recorded for this message (its entry's retry count, raised
	/// under the lease when the inbox marks the attempt failed), or <see langword="null"/> when the broker
	/// counts, no store is registered, the message is unkeyed, or no entry exists.
	/// </summary>
	private async Task<int?> DurableAttemptsAsync(IServiceProvider scopedServices, TransportReceivedMessage message, Type type)
	{
		if (_brokerCountsDeliveries || message.MessageId is not { } messageId
			|| scopedServices.GetService<IInboxStore>() is not { } store)
		{
			return null;
		}

		try
		{
			// One definition of the deduplication name, shared by the stage that writes an entry, the drain
			// that re-presents it, and this probe that looks one up. Deriving it locally is what made this
			// read miss every entry: it used the type's full name while the writer had moved to the declared
			// name, so the lookup returned null and the attempt count silently fell back to the pump's own.
			var entry = await store
				.GetEntryAsync(messageId, MessageNameHelper.GetDeduplicationName(type), CancellationToken.None)
				.ConfigureAwait(false);
			return entry?.RetryCount;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			LogDurableCountUnavailable(_transportName, message.DeliveryId, ex);
			return null;
		}
	}

	[LoggerMessage(TransportAbstractionsEventId.PumpDurableCountUnavailable, LogLevel.Warning,
		"Inbound pump for transport {TransportName}: the inbox store's attempt count for message {DeliveryId} could not be read; the pump's own count is used.")]
	private partial void LogDurableCountUnavailable(string transportName, string deliveryId, Exception exception);

	internal readonly record struct Outcome(OutcomeKind Kind, string Reason, int? DurableAttempts = null)
	{
		public static Outcome Acknowledge => new(OutcomeKind.Acknowledge, string.Empty);

		public static Outcome Requeue => new(OutcomeKind.Requeue, "the message is in flight elsewhere");

		public static Outcome Retry(string reason) => new(OutcomeKind.Retry, reason);

		public static Outcome DeadLetter(string reason) => new(OutcomeKind.DeadLetter, reason);
	}
}
