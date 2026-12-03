// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text;
using System.Text.Json;

using CloudNative.CloudEvents;

using Confluent.Kafka;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Default implementation of Kafka CloudEvent adapter that maps <see cref="CloudEvent" /> instances to <see cref="Message{TKey, TValue}" />
/// payloads while preserving Dispatch envelope metadata.
/// </summary>
internal sealed partial class KafkaCloudEventAdapter : IKafkaCloudEventAdapter
{
	private const string StructuredContentType = "application/cloudevents+json";

	// CNCF CloudEvents Kafka Protocol Binding v1.0.2 §3.2: binary-mode attributes map to Kafka headers
	// prefixed "ce_" (underscore — a Kafka header key cannot carry the HTTP-style "ce-"), and the message
	// content type travels in the "content-type" header.
	private const string ContentTypeHeader = "content-type";
	private const string CePrefix = "ce_";
	private const string CeSpecVersionHeader = "ce_specversion";
	private const string CeTypeHeader = "ce_type";
	private const string CeSourceHeader = "ce_source";
	private const string CeIdHeader = "ce_id";
	private const string CeTimeHeader = "ce_time";
	private const string CeSubjectHeader = "ce_subject";
	private const string CeDataContentTypeHeader = "ce_datacontenttype";
	private const string CeDataSchemaHeader = "ce_dataschema";
	private const string CeTimeoutHeader = "ce_timeout";
	private const string TraceParentHeader = "traceparent";

	private readonly CloudEventSerializer _serializer;
	private readonly ILogger<KafkaCloudEventAdapter> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaCloudEventAdapter" /> class.
	/// </summary>
	/// <param name="options"> The CloudEvent configuration options. </param>
	/// <param name="serializer"> The decided CloudEvents serializer, carrying the resolver the consumer configured. </param>
	/// <param name="kafkaOptions"> Kafka specific CloudEvent options. </param>
	/// <param name="logger"> Logger used for diagnostics. </param>
	public KafkaCloudEventAdapter(
		IOptions<CloudEventOptions> options,
		CloudEventSerializer serializer,
		KafkaCloudEventOptions kafkaOptions,
		ILogger<KafkaCloudEventAdapter> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);

		_serializer = serializer;
		ArgumentNullException.ThrowIfNull(kafkaOptions);
		ArgumentNullException.ThrowIfNull(logger);

		Options = options.Value ?? throw new ArgumentNullException(nameof(options));
		KafkaOptions = kafkaOptions;
		_logger = logger;
	}

	/// <inheritdoc />
	public CloudEventOptions Options { get; }

	private KafkaCloudEventOptions KafkaOptions { get; }

	private string DispatchPrefix => string.IsNullOrWhiteSpace(Options.DispatchExtensionPrefix)
		? "dispatch-"
		: Options.DispatchExtensionPrefix.EndsWith('-')
			? Options.DispatchExtensionPrefix
			: Options.DispatchExtensionPrefix + "-";

	private string DispatchPrefixWithoutSeparator => string.IsNullOrWhiteSpace(Options.DispatchExtensionPrefix)
		? "dispatch"
		: Options.DispatchExtensionPrefix.Replace("-", string.Empty, StringComparison.Ordinal);

	/// <inheritdoc />
	public async Task<Message<string, string>> ToTransportMessageAsync(
		CloudEvent cloudEvent,
		CloudEventMode mode,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var effectiveMode = mode is CloudEventMode.Structured or CloudEventMode.Binary
			? mode
			: Options.DefaultMode;

		var message = new Message<string, string> { Headers = new Headers() };

		try
		{
			switch (effectiveMode)
			{
				case CloudEventMode.Structured:
					EncodeStructuredMessage(cloudEvent, message);
					break;

				case CloudEventMode.Binary:
					EncodeBinaryMessage(cloudEvent, message);
					break;

				default:
					throw new NotSupportedException($"CloudEvent mode '{effectiveMode}' is not supported for Kafka.");
			}

			ApplyDispatchEnvelopeHeaders(message.Headers, cloudEvent);

			message.Key = DeterminePartitionKey(cloudEvent) ?? string.Empty;

			return await Task.FromResult(message).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			LogToTransportMessageError(cloudEvent.Id ?? string.Empty, ex);
			throw;
		}
	}

	private static bool IsRequiredCloudEventHeader(string attributeName) =>
		attributeName.Equals("specversion", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("type", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("source", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("id", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("time", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("datacontenttype", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("subject", StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals("dataschema", StringComparison.OrdinalIgnoreCase);

	private static void AddHeader(Headers headers, string headerName, string value)
	{
		headers.Remove(headerName);
		headers.Add(headerName, Encoding.UTF8.GetBytes(value));
	}

	private static string ConvertToString(object value) => value switch
	{
		JsonElement element => element.ValueKind == JsonValueKind.String
			? element.GetString() ?? string.Empty
			: element.GetRawText(),
		DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
		DateTimeOffset offset => offset.ToString("O", CultureInfo.InvariantCulture),
		_ => value.ToString() ?? string.Empty,
	};

	private string EncodeBinaryBody(CloudEvent cloudEvent)
	{
		if (cloudEvent.Data is null)
		{
			return string.Empty;
		}

		return cloudEvent.Data switch
		{
			string text => text,
			byte[] binary => Convert.ToBase64String(binary),
			ReadOnlyMemory<byte> memory => Convert.ToBase64String(memory.Span),
			JsonElement element => element.GetRawText(),
			_ => _serializer.SerializePayload(cloudEvent.Data),
		};
	}

	private void EncodeStructuredMessage(CloudEvent cloudEvent, Message<string, string> message)
	{
		var payload = _serializer.Formatter.EncodeStructuredModeMessage(cloudEvent, out var contentType);
		message.Value = Encoding.UTF8.GetString(payload.Span);

		var mediaType = contentType?.MediaType ?? StructuredContentType;
		AddHeader(message.Headers, ContentTypeHeader, mediaType);
	}

	private void EncodeBinaryMessage(CloudEvent cloudEvent, Message<string, string> message)
	{
		var headers = message.Headers;

		AddHeader(headers, CeSpecVersionHeader, cloudEvent.SpecVersion.VersionId);

		if (!string.IsNullOrWhiteSpace(cloudEvent.Type))
		{
			AddHeader(headers, CeTypeHeader, cloudEvent.Type);
		}

		if (cloudEvent.Source is not null)
		{
			AddHeader(headers, CeSourceHeader, cloudEvent.Source.ToString());
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Id))
		{
			AddHeader(headers, CeIdHeader, cloudEvent.Id);
		}

		if (cloudEvent.Time.HasValue)
		{
			AddHeader(headers, CeTimeHeader, cloudEvent.Time.Value.ToString("O", CultureInfo.InvariantCulture));
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			AddHeader(headers, CeSubjectHeader, cloudEvent.Subject);
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
		{
			AddHeader(headers, CeDataContentTypeHeader, cloudEvent.DataContentType);
		}

		if (cloudEvent.DataSchema is not null)
		{
			AddHeader(headers, CeDataSchemaHeader, cloudEvent.DataSchema.ToString());
		}

		foreach (var attribute in cloudEvent.GetPopulatedAttributes())
		{
			var attributeName = attribute.Key.Name;
			if (IsRequiredCloudEventHeader(attributeName))
			{
				continue;
			}

			var value = cloudEvent[attributeName];
			if (value is null)
			{
				continue;
			}

			var normalizedName = attributeName.StartsWith(CePrefix, StringComparison.OrdinalIgnoreCase)
				? attributeName[CePrefix.Length..]
				: attributeName;

			AddHeader(headers, $"{CePrefix}{normalizedName}", ConvertToString(value));
		}

		var timeout = GetStringAttribute(cloudEvent, "ce-timeout") ?? GetStringAttribute(cloudEvent, "deadlineutc");
		if (!string.IsNullOrWhiteSpace(timeout))
		{
			AddHeader(headers, CeTimeoutHeader, timeout);
		}

		message.Value = EncodeBinaryBody(cloudEvent);
	}

	private void ApplyDispatchEnvelopeHeaders(Headers headers, CloudEvent cloudEvent)
	{
		AddDispatchHeader(headers, cloudEvent, "correlationid");
		AddDispatchHeader(headers, cloudEvent, "tenantid");
		AddDispatchHeader(headers, cloudEvent, "userid");
		AddDispatchHeader(headers, cloudEvent, "partitionkey");
		AddDispatchHeader(headers, cloudEvent, "deadlineutc");

		var traceParent = GetStringAttribute(cloudEvent, "traceparent")
						  ?? GetStringAttribute(cloudEvent, "correlationid");
		if (!string.IsNullOrWhiteSpace(traceParent))
		{
			AddHeader(headers, $"{DispatchPrefix}traceparent", traceParent);
			AddHeader(headers, TraceParentHeader, traceParent);
		}

		var timeout = GetStringAttribute(cloudEvent, "ce-timeout")
					  ?? GetStringAttribute(cloudEvent, "deadlineutc");
		if (!string.IsNullOrWhiteSpace(timeout))
		{
			AddHeader(headers, CeTimeoutHeader, timeout);
		}
	}

	private string? DeterminePartitionKey(CloudEvent cloudEvent)
	{
		string? Resolve(string attributeName)
		{
			return GetStringAttribute(cloudEvent, attributeName);
		}

		return KafkaOptions.PartitioningStrategy switch
		{
			KafkaPartitioningStrategy.CorrelationId => Resolve("correlationid"),
			KafkaPartitioningStrategy.TenantId => Resolve("tenantid"),
			KafkaPartitioningStrategy.UserId => Resolve("userid"),
			KafkaPartitioningStrategy.Source => cloudEvent.Source?.ToString(),
			KafkaPartitioningStrategy.Type => cloudEvent.Type,
			KafkaPartitioningStrategy.EventId => cloudEvent.Id,
			KafkaPartitioningStrategy.Custom => Resolve("partitionkey"),
			KafkaPartitioningStrategy.RoundRobin => null,
			_ => Resolve("partitionkey") ?? Resolve("correlationid") ?? cloudEvent.Id,
		};
	}

	private string? GetStringAttribute(CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[attributeName];
		if (value is not null)
		{
			return value switch
			{
				string text => text,
				_ => value.ToString(),
			};
		}

		value = cloudEvent[DispatchPrefix + attributeName];
		if (value is not null)
		{
			return value switch
			{
				string text => text,
				_ => value.ToString(),
			};
		}

		value = cloudEvent[DispatchPrefixWithoutSeparator + attributeName];
		return value switch
		{
			null => null,
			string text => text,
			_ => value.ToString(),
		};
	}

	private void AddDispatchHeader(Headers headers, CloudEvent cloudEvent, string attributeName)
	{
		var value = GetStringAttribute(cloudEvent, attributeName);
		if (!string.IsNullOrWhiteSpace(value))
		{
			AddHeader(headers, DispatchPrefix + attributeName, value);
		}
	}

	// Source-generated logging methods
	[LoggerMessage(KafkaEventId.CloudEventToTransportError, LogLevel.Error,
		"Failed to convert CloudEvent {EventId} to Kafka transport message")]
	private partial void LogToTransportMessageError(string eventId, Exception ex);
}
