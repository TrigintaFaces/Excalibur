// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using CloudNative.CloudEvents;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Metadata;
using Excalibur.Dispatch.Options.CloudEvents;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.CloudEvents;

/// <summary>
/// Middleware that handles CloudEvent processing in the Dispatch pipeline. Provides automatic conversion between CloudEvents and Dispatch messages.
/// </summary>
public sealed partial class CloudEventMiddleware(
	ILogger<CloudEventMiddleware> logger,
	IOptions<CloudEventOptions> options,
	IEnvelopeCloudEventBridge bridge,
	ISchemaRegistry? schemaRegistry = null) : IDispatchMiddleware
{
	private readonly ILogger<CloudEventMiddleware> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
	private readonly CloudEventOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
	private readonly IEnvelopeCloudEventBridge _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));

	/// <summary>
	/// Gets the pipeline stage where this middleware should be executed.
	/// </summary>
	/// <value> The current <see cref="Stage" /> value. </value>
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

	/// <summary>
	/// Invokes the CloudEvent middleware to process incoming and outgoing CloudEvents.
	/// </summary>
	/// <param name="message"> The dispatch message being processed. </param>
	/// <param name="context"> The message context containing metadata. </param>
	/// <param name="nextDelegate"> The next middleware delegate in the pipeline. </param>
	/// <param name="cancellationToken"> A cancellation token to cancel the operation. </param>
	/// <returns> A task representing the message processing result. </returns>
	/// <exception cref="InvalidOperationException"> </exception>
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		// Check if we're processing a CloudEvent
		var incomingCloudEvent = GetIncomingCloudEvent(context);
		if (incomingCloudEvent != null)
		{
			// Validate and process incoming CloudEvent
			if (!await ValidateIncomingCloudEventAsync(incomingCloudEvent, cancellationToken).ConfigureAwait(false))
			{
				throw new InvalidOperationException($"CloudEvent validation failed for type: {incomingCloudEvent.Type}");
			}

			// Enrich context with CloudEvent metadata
			EnrichContextFromCloudEvent(context, incomingCloudEvent);
		}

		// Process the message
		var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);

		// If configured, convert outgoing messages to CloudEvents
		if (message is IDispatchEvent dispatchEvent)
		{
			var (envelope, shouldDispose) = EnsureEnvelope(dispatchEvent, context);
			try
			{
				var outgoingCloudEvent = await CreateOutgoingCloudEventAsync(envelope, dispatchEvent, context, cancellationToken)
					.ConfigureAwait(false);
				context.Items["cloudevent.outgoing"] = outgoingCloudEvent;
			}
			finally
			{
				if (shouldDispose)
				{
					envelope.Dispose();
				}
			}
		}

		return result;
	}

	private static CloudEvent? GetIncomingCloudEvent(IMessageContext context)
	{
		if (context.Items.TryGetValue("cloudevent", out var cloudEventObj) && cloudEventObj is CloudEvent cloudEvent)
		{
			return cloudEvent;
		}

		if (context.Items.TryGetValue("cloudevent.incoming", out var incomingObj) && incomingObj is CloudEvent incomingCloudEvent)
		{
			return incomingCloudEvent;
		}

		foreach (var value in context.Items.Values)
		{
			if (value is CloudEvent nestedCloudEvent)
			{
				return nestedCloudEvent;
			}
		}

		return null;
	}

	private static (MessageEnvelope Envelope, bool ShouldDispose) EnsureEnvelope(IDispatchEvent dispatchEvent, IMessageContext context)
	{
		if (context is MessageEnvelope existingEnvelope)
		{
			existingEnvelope.Message ??= dispatchEvent;
			return (existingEnvelope, false);
		}

		var envelope = new MessageEnvelope(dispatchEvent)
		{
			MessageId = context.MessageId,
			ExternalId = context.GetExternalId(),
			UserId = context.GetUserId(),
			CorrelationId = context.CorrelationId,
			CausationId = context.CausationId,
			TraceParent = context.GetTraceParent(),
			TenantId = context.GetTenantId(),
			MessageType = context.GetMessageType(),
			ContentType = context.GetContentType(),
			SerializerVersion = context.SerializerVersion(),
			MessageVersion = context.MessageVersion(),
			ContractVersion = context.ContractVersion(),
			DesiredVersion = int.TryParse(context.DesiredVersion(), out var desired) ? desired : null,
			DeliveryCount = context.GetDeliveryCount(),
			Message = dispatchEvent,
			RequestServices = context.RequestServices,
			ReceivedTimestampUtc = context.GetReceivedTimestampUtc() ?? default,
			SentTimestampUtc = context.GetSentTimestampUtc(),

			// Populate legacy metadata from unified context metadata
			Metadata = context.ExtractMetadata().ToLegacy(),
		};

		foreach (var item in context.GetPropagatedItems())
		{
			envelope.Items[item.Key] = item.Value;
		}

		return (envelope, true);
	}

	private async Task<bool> ValidateIncomingCloudEventAsync(CloudEvent cloudEvent, CancellationToken cancellationToken)
	{
		// Basic validation
		if (string.IsNullOrEmpty(cloudEvent.Type))
		{
			LogCloudEventWithoutType();
			return false;
		}

		// Schema validation. Requested validation must NEVER rubber-stamp: if the payload cannot actually
		// be validated against a schema, fail closed (reject/throw) rather than silently pass — a
		// validation gate that always returns "valid" is a false sense of validation.
		if (_options.Schema.ValidateSchema)
		{
			if (schemaRegistry is null)
			{
				throw new InvalidOperationException(
					"CloudEventOptions.Schema.ValidateSchema is enabled but no ISchemaRegistry is registered. " +
					"Register a schema registry or disable ValidateSchema; the middleware refuses to pass unvalidated events.");
			}

			var schemaVersion = cloudEvent.GetSchemaVersion();
			if (string.IsNullOrEmpty(schemaVersion))
			{
				// Validation requested but the event carries no schema version -> cannot resolve a schema -> reject.
				LogSchemaNotFound(cloudEvent.Type, "(none)");
				return false;
			}

			var schema = await schemaRegistry.GetSchemaAsync(cloudEvent.Type, schemaVersion, cancellationToken).ConfigureAwait(false);
			if (schema is null)
			{
				// No schema registered for this type/version -> cannot validate -> reject (do not pass).
				LogSchemaNotFound(cloudEvent.Type, schemaVersion);
				return false;
			}

			// A schema was resolved, but structural payload-against-schema validation is not yet
			// implemented (it requires a JSON-Schema validator, tracked as a follow-up). Fail closed
			// rather than pretend the payload conforms.
			throw new NotSupportedException(
				"CloudEvent schema-payload validation is not yet implemented. Do not enable " +
				"CloudEventOptions.Schema.ValidateSchema until a schema-validation provider is available; " +
				"the middleware refuses to rubber-stamp events as valid.");
		}

		// Custom validation
		if (_options.Schema.CustomValidator != null)
		{
			return await _options.Schema.CustomValidator(cloudEvent, cancellationToken).ConfigureAwait(false);
		}

		return true;
	}

	private void EnrichContextFromCloudEvent(IMessageContext context, CloudEvent cloudEvent)
	{
		// Set standard context properties from CloudEvent
		if (cloudEvent.Id != null)
		{
			context.MessageId = cloudEvent.Id;
		}

		if (cloudEvent.Source != null)
		{
			context.GetOrCreateRoutingFeature().Source = cloudEvent.Source.ToString();
		}

		if (cloudEvent.Time.HasValue)
		{
			context.SetSentTimestampUtc(cloudEvent.Time.Value);
		}

		// Extract correlation ID from extensions
		// Two producers write these: the direct conversion uses the bare name, the envelope converter the
		// configured prefix. Accept either, bare first.
		if ((cloudEvent["correlationid"] ?? cloudEvent[_options.DispatchExtensionPrefix + "correlationid"]) is string correlationId)
		{
			context.CorrelationId = correlationId;
		}

		if ((cloudEvent["causationid"] ?? cloudEvent[_options.DispatchExtensionPrefix + "causationid"]) is string causationId)
		{
			context.CausationId = causationId;
		}

		// Extract trace context from extensions
		if (cloudEvent["traceparent"] is string traceParent)
		{
			context.GetOrCreateIdentityFeature().TraceParent = traceParent;
		}

		// Copy other extension attributes to context items
		foreach (var attr in cloudEvent.ExtensionAttributes)
		{
			if (!_options.ExcludedExtensions.Contains(attr.Name))
			{
				context.Items[$"ce.{attr.Name}"] = cloudEvent[attr.Name]!;
			}
		}
	}

	private async Task<CloudEvent> CreateOutgoingCloudEventAsync(
		MessageEnvelope envelope,
		IDispatchEvent evt,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		var cloudEvent = await _bridge.ToTransportAsync<CloudEvent>(envelope, _options.DefaultMode, cancellationToken)
			.ConfigureAwait(false);

		// Add schema version if configured
		if (_options.Schema.IncludeSchemaVersion)
		{
			var version = _options.Schema.SchemaVersionProvider?.Invoke(evt.GetType()) ?? "1.0";
			cloudEvent.SetSchemaVersion(version);

			// Schema compatibility mode handling would go here if needed
		}

		// Register schema if needed
		if (schemaRegistry != null && _options.Schema.AutoRegisterSchemas)
		{
			var schema = _options.Schema.SchemaProvider?.Invoke(evt.GetType());
			if (!string.IsNullOrEmpty(schema))
			{
				// Schema registration is provider-specific and handled by the concrete registry implementation Core ISchemaRegistry
				// intentionally omits RegisterSchemaAsync to follow pay-for-play principle Provider-specific registries (AWS, Google)
				// implement their own registration methods
			}
		}

		// Apply custom transformations
		if (_options.Schema.OutgoingTransformer != null)
		{
			await _options.Schema.OutgoingTransformer(cloudEvent, evt, context, cancellationToken).ConfigureAwait(false);
		}

		return cloudEvent;
	}

	#region LoggerMessage Definitions

	[LoggerMessage(CoreEventId.CloudEventWithoutType, LogLevel.Warning,
		"Received CloudEvent without type")]
	private partial void LogCloudEventWithoutType();

	[LoggerMessage(CoreEventId.SchemaNotFound, LogLevel.Warning,
		"Schema not found for CloudEvent type {Type} version {Version}")]
	private partial void LogSchemaNotFound(string type, string version);

	[LoggerMessage(CoreEventId.SchemaValidated, LogLevel.Debug,
		"Validated CloudEvent against schema {Type} v{Version}")]
	private partial void LogSchemaValidated(string type, string version);

	#endregion
}
