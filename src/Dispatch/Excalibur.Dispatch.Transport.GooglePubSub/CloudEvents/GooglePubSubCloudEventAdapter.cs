// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;

using Google.Cloud.PubSub.V1;
using Google.Protobuf;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TransportCompressionAlgorithm = Excalibur.Dispatch.Serialization.CompressionAlgorithm;

namespace Excalibur.Dispatch.Transport.Google;

/// <summary>
/// Maps CloudEvents to Google Pub/Sub <see cref="PubsubMessage" /> instances.
/// </summary>
internal sealed class GooglePubSubCloudEventAdapter : ICloudEventEncoder<PubsubMessage>
{
	private const string CloudEventsStructuredContentType = "application/cloudevents+json";
	private const string StructuredContentTypeAttribute = "content-type";

	private const string CeSpecVersionAttribute = "ce-specversion";
	private const string CeTypeAttribute = "ce-type";
	private const string CeSourceAttribute = "ce-source";
	private const string CeIdAttribute = "ce-id";
	private const string CeTimeAttribute = "ce-time";
	private const string CeDataContentTypeAttribute = "ce-datacontenttype";
	private const string CeSubjectAttribute = "ce-subject";
	private const string CeDataSchemaAttribute = "ce-dataschema";
	private const string CeTimeoutAttribute = "ce-timeout";
	private const string TimeoutExtensionName = "timeout";

	private readonly CloudEventSerializer _serializer;
	private readonly ILogger<GooglePubSubCloudEventAdapter> _logger;
	private readonly GooglePubSubCloudEventOptions _pubSubOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="GooglePubSubCloudEventAdapter" /> class.
	/// </summary>
	/// <param name="options"> CloudEvent serialization options. </param>
	/// <param name="serializer"> The decided CloudEvents serializer, carrying the resolver the consumer configured. </param>
	/// <param name="pubSubOptions"> Google Pub/Sub specific options. </param>
	/// <param name="logger"> Logger for diagnostics. </param>
	public GooglePubSubCloudEventAdapter(
		IOptions<CloudEventOptions> options,
		CloudEventSerializer serializer,
		GooglePubSubCloudEventOptions pubSubOptions,
		ILogger<GooglePubSubCloudEventAdapter> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);

		_serializer = serializer;
		ArgumentNullException.ThrowIfNull(pubSubOptions);
		ArgumentNullException.ThrowIfNull(logger);

		Options = options.Value ?? throw new ArgumentNullException(nameof(options), "Options.Value cannot be null");
		_pubSubOptions = pubSubOptions;
		_logger = logger;
	}

	/// <inheritdoc />
	public CloudEventOptions Options { get; }

	private string DispatchPrefix => string.IsNullOrWhiteSpace(Options.DispatchExtensionPrefix)
		? "dispatch-"
		: Options.DispatchExtensionPrefix.EndsWith('-')
			? Options.DispatchExtensionPrefix
			: Options.DispatchExtensionPrefix + "-";

	private string DispatchPrefixWithoutSeparator => string.IsNullOrWhiteSpace(Options.DispatchExtensionPrefix)
		? "dispatch"
		: Options.DispatchExtensionPrefix.Replace("-", string.Empty, StringComparison.Ordinal);

	/// <inheritdoc />
	public Task<PubsubMessage> ToTransportMessageAsync(
		CloudEvent cloudEvent,
		CloudEventMode mode,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var message = mode switch
		{
			CloudEventMode.Structured => CreateStructuredMessage(cloudEvent),
			CloudEventMode.Binary => CreateBinaryMessage(cloudEvent),
			_ => throw new NotSupportedException($"CloudEvent mode '{mode}' is not supported for Google Pub/Sub."),
		};

		ApplyStandardPubSubProperties(message, cloudEvent);
		ApplyDispatchEnvelopeAttributes(message.Attributes, cloudEvent);
		ApplyCompressionIfConfigured(message);

		_logger.LogDebug(
			"Converted CloudEvent {EventId} to Pub/Sub message {MessageId} using {Mode} mode",
			cloudEvent.Id,
			message.MessageId,
			mode);

		return Task.FromResult(message);
	}

	private ByteString ConvertToByteString(object? data) => data switch
	{
		null => ByteString.Empty,
		ByteString byteString => byteString,
		byte[] bytes => ByteString.CopyFrom(bytes),
		ReadOnlyMemory<byte> memory => ByteString.CopyFrom(memory.Span),
		string text => ByteString.CopyFromUtf8(text),
		_ => ByteString.CopyFrom(_serializer.SerializePayloadToUtf8Bytes(data)),
	};

	private static void ApplyBinaryModeAttributes(IDictionary<string, string> attributes, CloudEvent cloudEvent)
	{
		attributes[CeSpecVersionAttribute] = cloudEvent.SpecVersion.VersionId;

		if (!string.IsNullOrWhiteSpace(cloudEvent.Type))
		{
			attributes[CeTypeAttribute] = cloudEvent.Type!;
		}

		if (cloudEvent.Source is not null)
		{
			attributes[CeSourceAttribute] = cloudEvent.Source.ToString();
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Id))
		{
			attributes[CeIdAttribute] = cloudEvent.Id!;
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
		{
			attributes[CeDataContentTypeAttribute] = cloudEvent.DataContentType!;
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			attributes[CeSubjectAttribute] = cloudEvent.Subject!;
		}

		if (cloudEvent.DataSchema is not null)
		{
			attributes[CeDataSchemaAttribute] = cloudEvent.DataSchema.ToString();
		}

		if (cloudEvent.Time.HasValue)
		{
			attributes[CeTimeAttribute] = cloudEvent.Time.Value.ToString("O", CultureInfo.InvariantCulture);
		}

		foreach (var extension in cloudEvent.ExtensionAttributes)
		{
			var value = cloudEvent[extension.Name];
			if (value is null)
			{
				continue;
			}

			attributes[$"ce-{extension.Name}"] = value.ToString()!;
		}
	}

	private PubsubMessage CreateStructuredMessage(CloudEvent cloudEvent)
	{
		var encoded = _serializer.Formatter.EncodeStructuredModeMessage(cloudEvent, out var contentType);
		var message = new PubsubMessage { Data = ByteString.CopyFrom(encoded.ToArray()) };

		message.Attributes[StructuredContentTypeAttribute] = contentType?.ToString() ?? CloudEventsStructuredContentType;

		return message;
	}

	private PubsubMessage CreateBinaryMessage(CloudEvent cloudEvent)
	{
		var message = new PubsubMessage { Data = ConvertToByteString(cloudEvent.Data) };

		ApplyBinaryModeAttributes(message.Attributes, cloudEvent);

		return message;
	}

	private void ApplyCompressionIfConfigured(PubsubMessage message)
	{
		if (!_pubSubOptions.Transport.EnableCompression || message.Data.IsEmpty)
		{
			return;
		}

		var threshold = _pubSubOptions.Transport.CompressionThreshold;
		if (threshold < 0)
		{
			threshold = 0;
		}

		if (message.Data.Length < threshold)
		{
			return;
		}

		var compressed = GooglePubSubCompression.Compress(
			message.Data.Span,
			TransportCompressionAlgorithm.Gzip);
		message.Data = ByteString.CopyFrom(compressed);
		message.Attributes[GooglePubSubMessageAttributes.Compression] =
			TransportCompressionAlgorithm.Gzip.ToString();
	}

	private void ApplyStandardPubSubProperties(PubsubMessage message, CloudEvent cloudEvent)
	{
		message.MessageId = cloudEvent.Id ?? Guid.NewGuid().ToString();

		if (_pubSubOptions.UseOrderingKeys)
		{
			var partitionKey = GetStringAttribute(cloudEvent, "partitionkey");
			if (!string.IsNullOrWhiteSpace(partitionKey))
			{
				message.OrderingKey = partitionKey;
			}
		}

		if (cloudEvent.Time.HasValue)
		{
			message.Attributes[CeTimeAttribute] = cloudEvent.Time.Value.ToString("O", CultureInfo.InvariantCulture);
		}

		var timeout = GetStringAttribute(cloudEvent, TimeoutExtensionName);
		if (!string.IsNullOrWhiteSpace(timeout))
		{
			message.Attributes[CeTimeoutAttribute] = timeout;
		}
	}

	private void ApplyDispatchEnvelopeAttributes(IDictionary<string, string> attributes, CloudEvent cloudEvent)
	{
		AddDispatchExtension(attributes, cloudEvent, "correlationid");
		AddDispatchExtension(attributes, cloudEvent, "tenantid");
		AddDispatchExtension(attributes, cloudEvent, "userid");
		AddDispatchExtension(attributes, cloudEvent, "traceparent");
		AddDispatchExtension(attributes, cloudEvent, "deliverycount");
		AddDispatchExtension(attributes, cloudEvent, "scheduledtime");
	}

	private void AddDispatchExtension(IDictionary<string, string> attributes, CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[DispatchPrefix + attributeName]
					?? cloudEvent[DispatchPrefixWithoutSeparator + attributeName]
					?? cloudEvent[attributeName];

		if (value is null)
		{
			return;
		}

		attributes[DispatchPrefix + attributeName] = value.ToString()!;
	}

	private string? GetStringAttribute(CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[attributeName]
					?? cloudEvent[DispatchPrefix + attributeName]
					?? cloudEvent[DispatchPrefixWithoutSeparator + attributeName];

		return value switch
		{
			null => null,
			string text => text,
			_ => value.ToString(),
		};
	}
}
