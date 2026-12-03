// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;

using Azure.Messaging.EventHubs;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Azure;

/// <summary>
/// Maps CloudEvents to <see cref="EventData" /> instances for Azure Event Hubs.
/// </summary>
internal sealed class AzureEventHubsCloudEventAdapter : IAzureEventHubsCloudEventAdapter
{
	private const string CloudEventsStructuredContentType = "application/cloudevents+json";

	// The AMQP binding requires "cloudEvents_" (or "cloudEvents:") on application properties, and a
	// single message MUST use one separator for every attribute -- so the extension path below derives
	// its prefix from this constant rather than repeating a literal that could drift from the required
	// attributes above. The strip length is taken from the constant for the same reason.
	private const string CloudEventsAttributePrefix = "cloudEvents_";
	private const string LegacyCloudEventsAttributePrefix = "ce-";

	private const string CeSpecVersionProperty = "cloudEvents_specversion";
	private const string CeTypeProperty = "cloudEvents_type";
	private const string CeSourceProperty = "cloudEvents_source";
	private const string CeIdProperty = "cloudEvents_id";
	private const string CeTimeProperty = "cloudEvents_time";
	private const string CeDataContentTypeProperty = "cloudEvents_datacontenttype";
	private const string CeSubjectProperty = "cloudEvents_subject";
	private const string CeDataSchemaProperty = "cloudEvents_dataschema";
	private const string CeTimeoutProperty = "cloudEvents_timeout";
	private const string DispatchPrefix = "dispatch-";
	private const string DispatchPrefixWithoutSeparator = "dispatch";
	private const string TimeoutAttributeName = "timeout";

	private readonly CloudEventSerializer _serializer;
	private readonly AzureEventHubsCloudEventOptions _eventHubsOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="AzureEventHubsCloudEventAdapter" /> class.
	/// </summary>
	/// <param name="options"> CloudEvent serialization options. </param>
	/// <param name="serializer"> The decided CloudEvents serializer, carrying the resolver the consumer configured. </param>
	/// <param name="eventHubsOptions"> Optional Event Hubs specific options. </param>
	public AzureEventHubsCloudEventAdapter(
		IOptions<CloudEventOptions> options,
		CloudEventSerializer serializer,
		IOptions<AzureEventHubsCloudEventOptions>? eventHubsOptions = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);

		_serializer = serializer;

		Options = options.Value ?? throw new ArgumentNullException(nameof(options));
		_eventHubsOptions = eventHubsOptions?.Value ?? new AzureEventHubsCloudEventOptions();
	}

	/// <inheritdoc />
	public CloudEventOptions Options { get; }

	/// <inheritdoc />
	public Task<EventData> ToTransportMessageAsync(
		CloudEvent cloudEvent,
		CloudEventMode mode,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var eventData = mode switch
		{
			CloudEventMode.Structured => CreateStructuredMessage(cloudEvent),
			CloudEventMode.Binary => CreateBinaryMessage(cloudEvent),
			_ => throw new NotSupportedException($"CloudEvent mode '{mode}' is not supported for Event Hubs."),
		};

		ApplyStandardEventDataProperties(eventData, cloudEvent);
		ApplyDispatchEnvelopeExtensions(eventData.Properties, cloudEvent);
		ApplyExtensionAttributes(eventData.Properties, cloudEvent, mode == CloudEventMode.Binary);

		return Task.FromResult(eventData);
	}

	private BinaryData ConvertToBinaryData(object? data) => data switch
	{
		null => BinaryData.FromBytes([]),
		BinaryData binaryData => binaryData,
		byte[] bytes => BinaryData.FromBytes(bytes),
		string text => BinaryData.FromString(text),
		JsonElement json => BinaryData.FromString(json.GetRawText()),
		_ => new BinaryData(_serializer.SerializePayloadToUtf8Bytes(data)),
	};

	private static bool IsRequiredCloudEventProperty(string propertyName) =>
		propertyName.Equals(CeSpecVersionProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeTypeProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeSourceProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeIdProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeTimeProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeDataContentTypeProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeSubjectProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals(CeDataSchemaProperty, StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("specversion", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("type", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("source", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("id", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("time", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("datacontenttype", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("subject", StringComparison.OrdinalIgnoreCase) ||
		propertyName.Equals("dataschema", StringComparison.OrdinalIgnoreCase);

	private static string? GetStringAttribute(CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[attributeName];
		return value switch
		{
			null => null,
			string text => text,
			_ => value.ToString(),
		};
	}

	private static void ApplyDispatchEnvelopeExtensions(IDictionary<string, object?> properties, CloudEvent cloudEvent)
	{
		AddDispatchExtension(properties, cloudEvent, "correlationid");
		AddDispatchExtension(properties, cloudEvent, "tenantid");
		AddDispatchExtension(properties, cloudEvent, "userid");
		AddDispatchExtension(properties, cloudEvent, "traceparent");
		AddDispatchExtension(properties, cloudEvent, "deliverycount");
		AddDispatchExtension(properties, cloudEvent, "scheduledtime");
		AddDispatchExtension(properties, cloudEvent, "deadlineutc");
		AddDispatchExtension(properties, cloudEvent, "partitionkey");
		AddDispatchExtension(properties, cloudEvent, "partitionid");
		AddDispatchExtension(properties, cloudEvent, "sequencenumber");
		AddDispatchExtension(properties, cloudEvent, "offset");
	}

	private static void AddDispatchExtension(IDictionary<string, object?> properties, CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[DispatchPrefix + attributeName]
					?? cloudEvent[DispatchPrefixWithoutSeparator + attributeName]
					?? cloudEvent[attributeName];
		if (value is null)
		{
			return;
		}

		properties[DispatchPrefix + attributeName] = value.ToString();
	}

	private static void ApplyExtensionAttributes(IDictionary<string, object?> properties, CloudEvent cloudEvent,
		bool includeCloudEventHeaders)
	{
		if (!includeCloudEventHeaders)
		{
			foreach (var attribute in cloudEvent.GetPopulatedAttributes())
			{
				var attributeName = attribute.Key.Name;
				if (IsRequiredCloudEventProperty(attributeName))
				{
					continue;
				}

				var value = cloudEvent[attributeName];
				if (value is null)
				{
					continue;
				}

				properties[attributeName] = value.ToString();
			}

			return;
		}

		properties[CeSpecVersionProperty] = cloudEvent.SpecVersion.VersionId;

		if (!string.IsNullOrWhiteSpace(cloudEvent.Type))
		{
			properties[CeTypeProperty] = cloudEvent.Type;
		}

		if (cloudEvent.Source is not null)
		{
			properties[CeSourceProperty] = cloudEvent.Source.ToString();
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Id))
		{
			properties[CeIdProperty] = cloudEvent.Id;
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			properties[CeSubjectProperty] = cloudEvent.Subject;
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
		{
			properties[CeDataContentTypeProperty] = cloudEvent.DataContentType;
		}

		if (cloudEvent.Time.HasValue)
		{
			properties[CeTimeProperty] = cloudEvent.Time.Value.ToString("O", CultureInfo.InvariantCulture);
		}

		if (cloudEvent.DataSchema is not null)
		{
			properties[CeDataSchemaProperty] = cloudEvent.DataSchema.ToString();
		}

		foreach (var attribute in cloudEvent.GetPopulatedAttributes())
		{
			var attributeName = attribute.Key.Name;
			if (IsRequiredCloudEventProperty(attributeName))
			{
				continue;
			}

			var value = cloudEvent[attributeName];
			if (value is null)
			{
				continue;
			}

			var normalizedName = StripCloudEventAttributePrefix(attributeName);

			properties[$"{CloudEventsAttributePrefix}{normalizedName}"] = value switch
			{
				JsonElement jsonElement => jsonElement.ToString(),
				_ => value.ToString() ?? string.Empty,
			};
		}
	}

	private EventData CreateBinaryMessage(CloudEvent cloudEvent) => new(ConvertToBinaryData(cloudEvent.Data))
	{
		ContentType = cloudEvent.DataContentType ?? "application/json",
		MessageId = cloudEvent.Id ?? Guid.NewGuid().ToString(),
	};

	private EventData CreateStructuredMessage(CloudEvent cloudEvent)
	{
		var encoded = _serializer.Formatter.EncodeStructuredModeMessage(cloudEvent, out var contentType);
		var payload = BinaryData.FromBytes(encoded.ToArray());

		var eventData = new EventData(payload)
		{
			ContentType = contentType?.ToString() ?? CloudEventsStructuredContentType,
			MessageId = cloudEvent.Id ?? Guid.NewGuid().ToString(),
		};

		eventData.Properties["Content-Type"] = eventData.ContentType;

		return eventData;
	}

	private void ApplyStandardEventDataProperties(EventData eventData, CloudEvent cloudEvent)
	{
		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			eventData.Properties[CeSubjectProperty] = cloudEvent.Subject;
		}

		var traceParent = GetStringAttribute(cloudEvent, "traceparent") ?? GetStringAttribute(cloudEvent, "correlationid");
		if (!string.IsNullOrWhiteSpace(traceParent))
		{
			eventData.CorrelationId = traceParent;
			eventData.Properties["traceparent"] = traceParent;
		}

		var timeout = GetStringAttribute(cloudEvent, TimeoutAttributeName);
		if (!string.IsNullOrWhiteSpace(timeout))
		{
			eventData.Properties[CeTimeoutProperty] = timeout;
		}

		if (cloudEvent.Time.HasValue)
		{
			eventData.Properties[CeTimeProperty] = cloudEvent.Time.Value.ToString("O", CultureInfo.InvariantCulture);
		}

		ApplyPartitionKey(eventData, cloudEvent);
	}

	private void ApplyPartitionKey(EventData eventData, CloudEvent cloudEvent)
	{
		if (!_eventHubsOptions.UsePartitionKeys)
		{
			return;
		}

		var partitionKey = ResolvePartitionKey(cloudEvent);
		if (string.IsNullOrWhiteSpace(partitionKey))
		{
			return;
		}

		// Note: EventData.PartitionKey is set during construction and is readonly. Store the partition key in properties for reference.
		eventData.Properties[$"{DispatchPrefix}partitionkey"] = partitionKey;
	}

	private string? ResolvePartitionKey(CloudEvent cloudEvent) => _eventHubsOptions.PartitionKeyStrategy switch
	{
		PartitionKeyStrategy.CorrelationId =>
			GetStringAttribute(cloudEvent, "traceparent") ?? GetStringAttribute(cloudEvent, "correlationid"),
		PartitionKeyStrategy.TenantId =>
			GetStringAttribute(cloudEvent, $"{DispatchPrefix}tenantid") ?? GetStringAttribute(cloudEvent, "tenantid"),
		PartitionKeyStrategy.UserId =>
			GetStringAttribute(cloudEvent, $"{DispatchPrefix}userid") ?? GetStringAttribute(cloudEvent, "userid"),
		PartitionKeyStrategy.Source => cloudEvent.Source?.ToString(),
		PartitionKeyStrategy.Type => cloudEvent.Type,
		PartitionKeyStrategy.Custom =>
			GetStringAttribute(cloudEvent, $"{DispatchPrefix}partitionkey") ?? GetStringAttribute(cloudEvent, "partitionkey"),
		_ => null,
	};

	private static string StripCloudEventAttributePrefix(string name) =>
		name.StartsWith(CloudEventsAttributePrefix, StringComparison.OrdinalIgnoreCase)
			? name[CloudEventsAttributePrefix.Length..]
			: name.StartsWith(LegacyCloudEventsAttributePrefix, StringComparison.OrdinalIgnoreCase)
				? name[LegacyCloudEventsAttributePrefix.Length..]
				: name;
}
