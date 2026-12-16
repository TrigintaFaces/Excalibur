// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Globalization;
using System.Text;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Options.CloudEvents;

namespace Excalibur.Dispatch.CloudEvents;

// DUPLICATE REMOVED: Vibe AI generated MessageEnvelope class removed - use canonical Excalibur.Dispatch.MessageEnvelope<T> instead

/// <summary>
/// Default implementation of ICloudEventEnvelopeConverter for DoD-compliant envelope conversion.
/// </summary>
/// <remarks> Initializes a new instance of the CloudEventEnvelopeConverter. </remarks>
/// <param name="options"> CloudEvent configuration options. </param>
public sealed class CloudEventEnvelopeConverter(CloudEventOptions options) : ICloudEventEnvelopeConverter
{
	/// <summary>
	/// The trace-context attribute defined by the CloudEvents distributed-tracing extension.
	/// </summary>
	private const string DistributedTracingTraceParent = "traceparent";

	private readonly CloudEventOptions _options = options ?? throw new ArgumentNullException(nameof(options));

	/// <inheritdoc />
	public Task<CloudEvent> FromEnvelopeAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(envelope);

		var message = envelope.Message;

		var cloudEvent = CreateBaseCloudEvent(envelope, message);
		AddDoradRequiredAttributes(cloudEvent, envelope);
		AddCustomContextItems(cloudEvent, envelope);

		return Task.FromResult(cloudEvent);
	}

	/// <inheritdoc />
	public Task<MessageEnvelope> ToEnvelopeAsync(CloudEvent cloudEvent, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);

		var envelope = CreateBaseEnvelope(cloudEvent);
		RestoreDoradRequiredProperties(cloudEvent, envelope);
		RestoreCustomHeaders(cloudEvent, envelope);

		return Task.FromResult(envelope);
	}

	/// <summary>
	/// Creates the base MessageEnvelope from CloudEvent core properties.
	/// </summary>
	private static MessageEnvelope CreateBaseEnvelope(CloudEvent cloudEvent)
	{
		// Create a simple message wrapper for the CloudEvent data
		var message = new CloudEventMessage { MessageId = cloudEvent.Id!, Type = cloudEvent.Type!, Data = cloudEvent.Data };

		// Create envelope directly since it implements IMessageContext
		return new MessageEnvelope(message)
		{
			MessageId = cloudEvent.Id,
			MessageType = cloudEvent.Type,
			ContentType = cloudEvent.DataContentType ?? "application/json",
			ReceivedTimestampUtc = DateTimeOffset.UtcNow,
			SentTimestampUtc = cloudEvent.Time,
			Subject = cloudEvent.Subject,
			Body = cloudEvent.Data switch
			{
				string s => s,
				ReadOnlyMemory<byte> mem => Encoding.UTF8.GetString(mem.Span),
				byte[] bytes => Encoding.UTF8.GetString(bytes),
				_ => cloudEvent.Data?.ToString(),
			},
		};
	}

	/// <summary>
	/// Resolves the CloudEvent <c>type</c> attribute, distinguishing a foreign identity that must be
	/// preserved verbatim from a routing name the dispatcher defaulted in from the CLR type.
	/// </summary>
	/// <remarks>
	/// Two provenances share <see cref="MessageEnvelope.MessageType"/>: a CloudEvent identity received
	/// from another organisation (stamped by <c>CreateBaseEnvelope</c> on a receive-then-re-emit round
	/// trip), or a routing name the dispatcher defaulted in because nothing else set one (marked via
	/// <see cref="MessageContextExtensions.MarkMessageTypeAsRoutingDefault"/>). Only the
	/// first must survive unchanged — rewriting it would silently break interop preservation. The
	/// second is not an identity at all, so the message's own <see cref="MessageNameHelper"/>-declared
	/// name is used where one exists, falling back to the routing name only when the message declares
	/// none.
	/// </remarks>
	private static string? ResolveCloudEventType(MessageEnvelope? context, object? message)
	{
		if (context is not null && context.MessageType is not null && context.IsMessageTypeRoutingDefault())
		{
			var declaredName = message is not null ? MessageNameHelper.GetDeclaredName(message.GetType()) : null;
			return declaredName ?? context.MessageType;
		}

		// Either nothing was ever set (a fresh local dispatch with no context.MessageType at all), or
		// the value is a foreign identity received from elsewhere and preserved verbatim.
		return context?.MessageType
			?? (message is not null ? MessageNameHelper.GetName(message.GetType()) : null);
	}

	/// <summary>
	/// Creates the base CloudEvent with core properties.
	/// </summary>
	private CloudEvent CreateBaseCloudEvent(MessageEnvelope? context, object? message)
	{
		var ce = new CloudEvent
		{
			Id = context?.MessageId ?? Guid.NewGuid().ToString(),
			Type = ResolveCloudEventType(context, message),
			Source = _options.DefaultSource,
			Subject = context?.Subject ?? context?.ExternalId,
			Time = context?.SentTimestampUtc ?? context?.ReceivedTimestampUtc,
			DataContentType = context?.ContentType ?? "application/json",
		};

		// Prefer explicit envelope Body if provided; otherwise use message object
		ce.Data = context?.Body ?? message;
		return ce;
	}

	/// <summary>
	/// Adds DoD-required extension attributes to the CloudEvent.
	/// </summary>
	private void AddDoradRequiredAttributes(CloudEvent cloudEvent, MessageEnvelope? context)
	{
		SetAttributeIfNotEmpty(cloudEvent, "correlationid", context?.CorrelationId);

		// The cause travels with the event. Without it the receiving side cannot tell a follow-up message
		// from a root, and the causal chain ends at the first transport boundary.
		SetAttributeIfNotEmpty(cloudEvent, "causationid", context?.CausationId);
		SetAttributeIfNotEmpty(cloudEvent, "tenantid", context?.TenantId);
		SetAttributeIfNotEmpty(cloudEvent, "userid", context?.UserId);

		// "traceparent" is the name the CloudEvents distributed-tracing extension defines, and it carries no
		// prefix. The attributes above are this framework's own and are namespaced by the configured prefix;
		// this one is not ours to name. A conformant consumer reads the trace context from this attribute
		// and no other.
		if (!string.IsNullOrEmpty(context?.TraceParent))
		{
			cloudEvent.SetAttributeFromString(DistributedTracingTraceParent, context.TraceParent);
		}
		SetAttributeIfNotEmpty(cloudEvent, "messagetype", context?.MessageType);

		if (context?.DeliveryCount > 0)
		{
			cloudEvent.SetAttributeFromString(
				$"{_options.DispatchExtensionPrefix}retrycount",
				context.DeliveryCount.ToString(CultureInfo.InvariantCulture));
		}

		if (context?.ReceivedTimestampUtc != null)
		{
			cloudEvent.SetAttributeFromString(
				$"{_options.DispatchExtensionPrefix}timestamp",
				context.ReceivedTimestampUtc.ToString("O"));
		}
	}

	/// <summary>
	/// Sets a CloudEvent attribute if the value is not null or empty.
	/// </summary>
	private void SetAttributeIfNotEmpty(CloudEvent cloudEvent, string attributeName, string? value)
	{
		if (!string.IsNullOrEmpty(value))
		{
			cloudEvent.SetAttributeFromString(_options.DispatchExtensionPrefix + attributeName, value);
		}
	}

	/// <summary>
	/// Adds custom context items as extension attributes.
	/// </summary>
	private void AddCustomContextItems(CloudEvent cloudEvent, MessageEnvelope? context)
	{
		if (context?.Items is null or { Count: 0 })
		{
			return;
		}

		// String values only, and a non-string is DROPPED rather than rendered. MessageEnvelope.Items is
		// still object-valued, and there is no total render function for object: the previous ToString()
		// turned a dictionary into its own type name and a live CloudEvent into "CloudNative.CloudEvents
		// .CloudEvent", then reported success. Every value that belongs here now arrives from
		// SetPropagatedItem and is already a string, so a non-string means something bypassed that
		// surface -- which is a defect to fix at its source, not a value to guess at here. Failing closed
		// is the same choice BackgroundContextSnapshot.Capture makes for the same reason.
		var attributes = new List<KeyValuePair<string, string>>(context.Items.Count);
		foreach (var item in context.Items)
		{
			if (item.Value is string text)
			{
				attributes.Add(new KeyValuePair<string, string>(item.Key, text));
			}
		}

		CloudEventItemAttributes.Apply(
			cloudEvent,
			attributes,
			$"{_options.DispatchExtensionPrefix}header");
	}

	/// <summary>
	/// Restores DoD-required properties from CloudEvent extension attributes.
	/// </summary>
	private void RestoreDoradRequiredProperties(CloudEvent cloudEvent, MessageEnvelope envelope)
	{
		RestoreStringProperty(cloudEvent, envelope, "correlationid", (env, value) => env.CorrelationId = value);
		RestoreStringProperty(cloudEvent, envelope, "causationid", (env, value) => env.CausationId = value);
		RestoreStringProperty(cloudEvent, envelope, "tenantid", (env, value) => env.TenantId = value);
		RestoreStringProperty(cloudEvent, envelope, "userid", (env, value) => env.UserId = value);

		var traceParent = cloudEvent[DistributedTracingTraceParent]?.ToString();
		if (!string.IsNullOrEmpty(traceParent))
		{
			envelope.TraceParent = traceParent;
		}

		RestoreRetryCount(cloudEvent, envelope);
		RestoreTimestamp(cloudEvent, envelope);
	}

	/// <summary>
	/// Restores a string property from CloudEvent extension attributes.
	/// </summary>
	private void RestoreStringProperty(CloudEvent cloudEvent, MessageEnvelope envelope, string attributeName,
		Action<MessageEnvelope, string> setter)
	{
		var value = cloudEvent[_options.DispatchExtensionPrefix + attributeName]?.ToString();
		if (!string.IsNullOrEmpty(value))
		{
			setter(envelope, value);
		}
	}

	/// <summary>
	/// Restores retry count from CloudEvent extension attributes.
	/// </summary>
	private void RestoreRetryCount(CloudEvent cloudEvent, MessageEnvelope envelope)
	{
		var retryCountStr = cloudEvent[$"{_options.DispatchExtensionPrefix}retrycount"]?.ToString();
		if (!string.IsNullOrEmpty(retryCountStr) && int.TryParse(retryCountStr, out var retryCount))
		{
			envelope.DeliveryCount = retryCount;
		}
	}

	/// <summary>
	/// Restores timestamp from CloudEvent extension attributes.
	/// </summary>
	private void RestoreTimestamp(CloudEvent cloudEvent, MessageEnvelope envelope)
	{
		var timestampStr = cloudEvent[$"{_options.DispatchExtensionPrefix}timestamp"]?.ToString();
		if (!string.IsNullOrEmpty(timestampStr) && DateTimeOffset.TryParse(timestampStr, CultureInfo.InvariantCulture,
				DateTimeStyles.RoundtripKind, out var timestamp))
		{
			envelope.ReceivedTimestampUtc = timestamp;
		}
	}

	/// <summary>
	/// Restores custom headers from CloudEvent extension attributes.
	/// </summary>
	private void RestoreCustomHeaders(CloudEvent cloudEvent, MessageEnvelope envelope)
	{
		var headerPrefix = $"{_options.DispatchExtensionPrefix}header";
		foreach (var attribute in cloudEvent.GetPopulatedAttributes())
		{
			if (attribute.Key.Name.StartsWith(headerPrefix, StringComparison.Ordinal))
			{
				var headerKey = attribute.Key.Name.Substring(headerPrefix.Length);
				if (!string.IsNullOrEmpty(headerKey))
				{
					envelope.Items[headerKey] = attribute.Value ?? string.Empty;
				}
			}
		}
	}
}
