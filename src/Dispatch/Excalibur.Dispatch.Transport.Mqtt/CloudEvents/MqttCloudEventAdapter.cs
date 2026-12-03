// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MQTTnet;

namespace Excalibur.Dispatch.Transport.Mqtt;

/// <summary>
/// MQTT implementation of <see cref="ICloudEventEncoder{TOutbound}" /> that supports both structured
/// and binary CloudEvents encodings, per the CNCF CloudEvents MQTT protocol binding.
/// </summary>
/// <remarks>
/// Binary mode carries CloudEvent attributes as MQTT v5 user properties named EXACTLY as the attributes are,
/// with no prefix: the MQTT binding requires it (v1.0.2 3.1.3.1, "CloudEvents attribute names MUST be used
/// unchanged in each mapped User Property"). This differs from the sibling adapters on purpose -- the prefix
/// is assigned per protocol binding, so HTTP uses ce-, Kafka ce_, and MQTT none. Mirroring the siblings here
/// would make our events unreadable to conformant consumers and theirs unreadable to us. Structured mode
/// carries the whole CloudEvent as a single JSON payload with <c>ContentType</c> set to
/// <c>application/cloudevents+json</c>.
/// </remarks>
internal sealed class MqttCloudEventAdapter : ICloudEventEncoder<MqttApplicationMessage>
{
	private const string CloudEventsStructuredContentType = "application/cloudevents+json";

	private const string CeSpecVersionAttribute = "specversion";
	private const string CeTypeAttribute = "type";
	private const string CeSourceAttribute = "source";
	private const string CeIdAttribute = "id";
	private const string CeTimeAttribute = "time";
	private const string CeDataContentTypeAttribute = "datacontenttype";
	private const string CeSubjectAttribute = "subject";
	private const string CeDataSchemaAttribute = "dataschema";

	private const string TraceParentAttribute = "traceparent";

	private readonly CloudEventSerializer _serializer;
	private readonly ILogger<MqttCloudEventAdapter> _logger;
	private readonly MqttCloudEventOptions _mqttOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="MqttCloudEventAdapter" /> class.
	/// </summary>
	/// <param name="options"> The CloudEvents configuration options. </param>
	/// <param name="serializer"> The decided CloudEvents serializer, carrying the resolver the consumer configured. </param>
	/// <param name="logger"> Logger used for diagnostics. </param>
	/// <param name="mqttOptions"> Provider specific CloudEvent options. </param>
	public MqttCloudEventAdapter(
		IOptions<CloudEventOptions> options,
		CloudEventSerializer serializer,
		ILogger<MqttCloudEventAdapter> logger,
		IOptions<MqttCloudEventOptions>? mqttOptions = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);

		_serializer = serializer;
		ArgumentNullException.ThrowIfNull(logger);

		Options = options.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger;
		_mqttOptions = mqttOptions?.Value ?? new MqttCloudEventOptions();
	}

	/// <inheritdoc />
	public CloudEventOptions Options { get; }

	private string DispatchPrefix => string.IsNullOrWhiteSpace(Options.DispatchExtensionPrefix)
		? "dispatch-"
		: Options.DispatchExtensionPrefix.EndsWith('-')
			? Options.DispatchExtensionPrefix
			: Options.DispatchExtensionPrefix + "-";

	/// <inheritdoc />
	public Task<MqttApplicationMessage> ToTransportMessageAsync(
		CloudEvent cloudEvent,
		CloudEventMode mode,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var userProperties = new List<MQTTnet.Packets.MqttUserProperty>();
		ApplyCloudEventUserProperties(userProperties, cloudEvent);
		ApplyDispatchEnvelopeUserProperties(userProperties, cloudEvent);

		// Built via direct construction, not MqttApplicationMessageBuilder -- the builder validates
		// Topic is non-empty at Build(), but the mapper does not know the destination topic (that is
		// the sender's configuration, applied after this call, mirroring how the AWS/Azure/Google
		// adapters leave QueueUrl/entity name empty for their message bus to fill in).
		var message = new MqttApplicationMessage
		{
			Topic = string.Empty,
			Retain = _mqttOptions.Retain,
			UserProperties = userProperties,
		};

		switch (mode)
		{
			case CloudEventMode.Structured:
				var payload = _serializer.Formatter.EncodeStructuredModeMessage(cloudEvent, out _);
				message.Payload = new ReadOnlySequence<byte>(payload);
				message.ContentType = CloudEventsStructuredContentType;
				break;

			case CloudEventMode.Binary:
				message.Payload = new ReadOnlySequence<byte>(EncodeBinaryBody(cloudEvent));
				if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
				{
					message.ContentType = cloudEvent.DataContentType;
				}

				break;

			default:
				throw new NotSupportedException($"CloudEvent mode '{mode}' is not supported for MQTT.");
		}

		_logger.LogDebug(
			"Converted CloudEvent {EventId} to MQTT application message using {Mode} mode",
			cloudEvent.Id,
			mode);

		return Task.FromResult(message);
	}

	private byte[] EncodeBinaryBody(CloudEvent cloudEvent) => cloudEvent.Data switch
	{
		null => [],
		byte[] binary => binary,
		ReadOnlyMemory<byte> rom => rom.ToArray(),
		string text => Encoding.UTF8.GetBytes(text),
		_ => _serializer.SerializePayloadToUtf8Bytes(cloudEvent.Data),
	};

	private static bool IsRequiredCloudEventAttribute(string attributeName) =>
		attributeName.Equals(CeSpecVersionAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeTypeAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeSourceAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeIdAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeTimeAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeDataContentTypeAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeSubjectAttribute, StringComparison.OrdinalIgnoreCase) ||
		attributeName.Equals(CeDataSchemaAttribute, StringComparison.OrdinalIgnoreCase);

	private void ApplyCloudEventUserProperties(List<MQTTnet.Packets.MqttUserProperty> properties, CloudEvent cloudEvent)
	{
		var specVersion = cloudEvent.SpecVersion?.VersionId ?? Options.SpecVersion.VersionId;
		properties.Add(new MQTTnet.Packets.MqttUserProperty(CeSpecVersionAttribute, specVersion));

		if (!string.IsNullOrWhiteSpace(cloudEvent.Type))
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeTypeAttribute, cloudEvent.Type));
		}

		if (cloudEvent.Source is not null)
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeSourceAttribute, cloudEvent.Source.ToString()));
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Id))
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeIdAttribute, cloudEvent.Id));
		}

		if (cloudEvent.Time.HasValue)
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeTimeAttribute, cloudEvent.Time.Value.ToString("O")));
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeDataContentTypeAttribute, cloudEvent.DataContentType));
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeSubjectAttribute, cloudEvent.Subject));
		}

		if (cloudEvent.DataSchema is not null)
		{
			properties.Add(new MQTTnet.Packets.MqttUserProperty(CeDataSchemaAttribute, cloudEvent.DataSchema.ToString()));
		}

		foreach (var extension in cloudEvent.ExtensionAttributes)
		{
			var value = cloudEvent[extension.Name];
			if (value is null)
			{
				continue;
			}

			var attributeName = extension.Name;
			if (IsRequiredCloudEventAttribute(attributeName))
			{
				continue;
			}

			properties.Add(new MQTTnet.Packets.MqttUserProperty(attributeName, extension.Format(value)));
		}
	}

	private void ApplyDispatchEnvelopeUserProperties(List<MQTTnet.Packets.MqttUserProperty> properties, CloudEvent cloudEvent)
	{
		AddDispatchUserProperty(properties, cloudEvent, "correlationid");
		AddDispatchUserProperty(properties, cloudEvent, "tenantid");
		AddDispatchUserProperty(properties, cloudEvent, "userid");
		AddDispatchUserProperty(properties, cloudEvent, TraceParentAttribute);
		AddDispatchUserProperty(properties, cloudEvent, "deliverycount");
	}

	private void AddDispatchUserProperty(List<MQTTnet.Packets.MqttUserProperty> properties, CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[DispatchPrefix + attributeName] ?? cloudEvent[attributeName];
		if (value is null)
		{
			return;
		}

		properties.Add(new MQTTnet.Packets.MqttUserProperty(DispatchPrefix + attributeName, value.ToString()!));
	}
}
