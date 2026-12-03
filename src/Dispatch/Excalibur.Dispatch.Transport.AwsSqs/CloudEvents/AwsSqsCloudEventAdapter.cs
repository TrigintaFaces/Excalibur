// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text;

using Amazon.SQS.Model;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Aws;

/// <summary>
/// AWS SQS implementation of <see cref="ICloudEventEncoder{TOutbound}" /> that supports both structured and binary CloudEvents encodings.
/// </summary>
internal sealed class AwsSqsCloudEventAdapter : ICloudEventEncoder<SendMessageRequest>
{
	private const string CloudEventsStructuredContentType = "application/cloudevents+json";
	private const string StructuredContentTypeAttribute = "contentType";

	private const string CeSpecVersionAttribute = "ce-specversion";
	private const string CeTypeAttribute = "ce-type";
	private const string CeSourceAttribute = "ce-source";
	private const string CeIdAttribute = "ce-id";
	private const string CeTimeAttribute = "ce-time";
	private const string CeDataContentTypeAttribute = "ce-datacontenttype";
	private const string CeSubjectAttribute = "ce-subject";
	private const string CeDataSchemaAttribute = "ce-dataschema";
	private const string CeTimeoutAttribute = "ce-timeout";

	private const string TraceParentAttribute = "traceparent";
	private const string StringAttributeType = "String";

	private readonly CloudEventSerializer _serializer;
	private readonly ILogger<AwsSqsCloudEventAdapter> _logger;
	private readonly AwsSqsCloudEventOptions _sqsOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="AwsSqsCloudEventAdapter" /> class.
	/// </summary>
	/// <param name="options"> The CloudEvents configuration options. </param>
	/// <param name="serializer"> The decided CloudEvents serializer, carrying the resolver the consumer configured. </param>
	/// <param name="logger"> Logger used for diagnostics. </param>
	/// <param name="sqsOptions"> Provider specific CloudEvent options. </param>
	public AwsSqsCloudEventAdapter(
		IOptions<CloudEventOptions> options,
		CloudEventSerializer serializer,
		ILogger<AwsSqsCloudEventAdapter> logger,
		IOptions<AwsSqsCloudEventOptions>? sqsOptions = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);

		_serializer = serializer;
		ArgumentNullException.ThrowIfNull(logger);

		Options = options.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger;
		_sqsOptions = sqsOptions?.Value ?? new AwsSqsCloudEventOptions();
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
	public async Task<SendMessageRequest> ToTransportMessageAsync(
		CloudEvent cloudEvent,
		CloudEventMode mode,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var request = new SendMessageRequest
		{
			QueueUrl = string.Empty,
			MessageAttributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal),
		};

		ApplyCloudEventAttributes(request.MessageAttributes, cloudEvent);
		ApplyDispatchEnvelopeAttributes(request.MessageAttributes, cloudEvent);

		switch (mode)
		{
			case CloudEventMode.Structured:
				var payload = _serializer.Formatter.EncodeStructuredModeMessage(cloudEvent, out _);
				request.MessageBody = Encoding.UTF8.GetString(payload.Span);
				request.MessageAttributes[StructuredContentTypeAttribute] =
					CreateStringAttribute(CloudEventsStructuredContentType);
				break;

			case CloudEventMode.Binary:
				request.MessageBody = EncodeBinaryBody(cloudEvent);
				break;

			default:
				throw new NotSupportedException($"CloudEvent mode '{mode}' is not supported for AWS SQS.");
		}

		ApplyProviderOptions(request, cloudEvent);

		_logger.LogDebug(
			"Converted CloudEvent {EventId} to SQS transport message using {Mode} mode",
			cloudEvent.Id,
			mode);

		return await Task.FromResult(request).ConfigureAwait(false);
	}

	/// <summary>
	/// Converts a CloudEvent into an SQS <see cref="SendMessageRequest" /> targeted at the provided queue URL.
	/// </summary>
	/// <returns> A <see cref="Task" /> representing the asynchronous operation. </returns>
	public async Task<SendMessageRequest> ToSqsMessageAsync(
		CloudEvent cloudEvent,
		string queueUrl,
		CancellationToken cancellationToken,
		CloudEventMode mode = CloudEventMode.Structured)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);

		var request = await ToTransportMessageAsync(cloudEvent, mode, cancellationToken).ConfigureAwait(false);
		request.QueueUrl = queueUrl;
		return request;
	}

	/// <summary>
	/// Converts a batch of CloudEvents into an SQS batch request respecting provider options.
	/// </summary>
	/// <returns> A <see cref="Task" /> representing the asynchronous operation. </returns>
	public async Task<SendMessageBatchRequest> ToBatchSqsMessageAsync(
		IEnumerable<CloudEvent> cloudEvents,
		string queueUrl,
		CancellationToken cancellationToken,
		CloudEventMode mode = CloudEventMode.Structured)
	{
		ArgumentNullException.ThrowIfNull(cloudEvents);
		ArgumentException.ThrowIfNullOrWhiteSpace(queueUrl);

		var batch = new SendMessageBatchRequest { QueueUrl = queueUrl, Entries = new List<SendMessageBatchRequestEntry>() };

		var entryId = 0;
		foreach (var cloudEvent in cloudEvents.Take(_sqsOptions.MaxBatchSize))
		{
			var singleMessage = await ToTransportMessageAsync(cloudEvent, mode, cancellationToken)
				.ConfigureAwait(false);

			batch.Entries.Add(new SendMessageBatchRequestEntry
			{
				Id = entryId.ToString(CultureInfo.InvariantCulture),
				MessageBody = singleMessage.MessageBody,
				MessageAttributes = CloneAttributes(singleMessage.MessageAttributes),
				DelaySeconds = singleMessage.DelaySeconds,
				MessageDeduplicationId = singleMessage.MessageDeduplicationId,
				MessageGroupId = singleMessage.MessageGroupId,
			});

			entryId++;
		}

		_logger.LogDebug(
			"Created SQS batch request containing {Count} CloudEvent entries",
			batch.Entries.Count);

		return batch;
	}

	private string EncodeBinaryBody(CloudEvent cloudEvent) => cloudEvent.Data switch
	{
		null => string.Empty,
		byte[] binary => Convert.ToBase64String(binary),
		ReadOnlyMemory<byte> rom => Convert.ToBase64String(rom.Span),
		string text => text,
		_ => _serializer.SerializePayload(cloudEvent.Data),
	};

	private static MessageAttributeValue CreateStringAttribute(string value) =>
		new() { DataType = StringAttributeType, StringValue = value };

	private static Dictionary<string, MessageAttributeValue> CloneAttributes(
		IDictionary<string, MessageAttributeValue>? source)
	{
		if (source is null || source.Count == 0)
		{
			return new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal);
		}

		var clone = new Dictionary<string, MessageAttributeValue>(source.Count, StringComparer.Ordinal);
		foreach (var attribute in source)
		{
			clone[attribute.Key] = new MessageAttributeValue
			{
				DataType = attribute.Value.DataType,
				BinaryListValues = attribute.Value.BinaryListValues,
				BinaryValue = attribute.Value.BinaryValue,
				StringListValues = attribute.Value.StringListValues,
				StringValue = attribute.Value.StringValue,
			};
		}

		return clone;
	}

	private void ApplyCloudEventAttributes(
		IDictionary<string, MessageAttributeValue> messageAttributes,
		CloudEvent cloudEvent)
	{
		var specVersion = cloudEvent.SpecVersion?.VersionId ?? Options.SpecVersion.VersionId;
		messageAttributes[CeSpecVersionAttribute] = CreateStringAttribute(specVersion);

		if (!string.IsNullOrWhiteSpace(cloudEvent.Type))
		{
			messageAttributes[CeTypeAttribute] = CreateStringAttribute(cloudEvent.Type);
		}

		if (cloudEvent.Source is not null)
		{
			messageAttributes[CeSourceAttribute] = CreateStringAttribute(cloudEvent.Source.ToString());
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Id))
		{
			messageAttributes[CeIdAttribute] = CreateStringAttribute(cloudEvent.Id);
		}

		if (cloudEvent.Time.HasValue)
		{
			messageAttributes[CeTimeAttribute] = CreateStringAttribute(cloudEvent.Time.Value.ToString("O"));
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
		{
			messageAttributes[CeDataContentTypeAttribute] = CreateStringAttribute(cloudEvent.DataContentType);
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			messageAttributes[CeSubjectAttribute] = CreateStringAttribute(cloudEvent.Subject);
		}

		if (cloudEvent.DataSchema is not null)
		{
			messageAttributes[CeDataSchemaAttribute] = CreateStringAttribute(cloudEvent.DataSchema.ToString());
		}

		var timeout = GetStringAttribute(cloudEvent, "timeout");
		if (!string.IsNullOrWhiteSpace(timeout))
		{
			messageAttributes[CeTimeoutAttribute] = CreateStringAttribute(timeout);
		}

		var traceParent = GetStringAttribute(cloudEvent, TraceParentAttribute);
		if (!string.IsNullOrWhiteSpace(traceParent))
		{
			messageAttributes[TraceParentAttribute] = CreateStringAttribute(traceParent);
		}

		foreach (var extension in cloudEvent.ExtensionAttributes)
		{
			var value = cloudEvent[extension.Name];
			if (value is null)
			{
				continue;
			}

			var attributeName = $"ce-{extension.Name}";
			if (messageAttributes.ContainsKey(attributeName))
			{
				continue;
			}

			messageAttributes[attributeName] = CreateStringAttribute(value.ToString()!);
		}
	}

	private void ApplyDispatchEnvelopeAttributes(
		IDictionary<string, MessageAttributeValue> messageAttributes,
		CloudEvent cloudEvent)
	{
		AddDispatchAttribute(messageAttributes, cloudEvent, "correlationid");
		AddDispatchAttribute(messageAttributes, cloudEvent, "tenantid");
		AddDispatchAttribute(messageAttributes, cloudEvent, "userid");
		AddDispatchAttribute(messageAttributes, cloudEvent, TraceParentAttribute);
		AddDispatchAttribute(messageAttributes, cloudEvent, "deliverycount");
		AddDispatchAttribute(messageAttributes, cloudEvent, "scheduledtime");
	}

	private void AddDispatchAttribute(
		IDictionary<string, MessageAttributeValue> attributes,
		CloudEvent cloudEvent,
		string attributeName)
	{
		var value = cloudEvent[DispatchPrefix + attributeName]
					?? cloudEvent[DispatchPrefixWithoutSeparator + attributeName]
					?? cloudEvent[attributeName];

		if (value is null)
		{
			return;
		}

		attributes[DispatchPrefix + attributeName] = CreateStringAttribute(value.ToString()!);
	}

	private void ApplyProviderOptions(SendMessageRequest request, CloudEvent cloudEvent)
	{
		if (_sqsOptions.DelaySeconds > 0)
		{
			request.DelaySeconds = _sqsOptions.DelaySeconds;
		}

		if (_sqsOptions.UseFifoFeatures)
		{
			request.MessageGroupId ??= GetStringAttribute(cloudEvent, "messagegroupid")
									   ?? _sqsOptions.DefaultMessageGroupId;

			if (_sqsOptions.EnableContentBasedDeduplication)
			{
				request.MessageDeduplicationId ??= GetStringAttribute(cloudEvent, "deduplicationid")
												   ?? cloudEvent.Id
												   ?? Guid.NewGuid().ToString();
			}
		}
	}

	private string? GetStringAttribute(CloudEvent cloudEvent, string attributeName)
	{
		var value = cloudEvent[DispatchPrefix + attributeName]
					?? cloudEvent[DispatchPrefixWithoutSeparator + attributeName]
					?? cloudEvent[attributeName];

		return value switch
		{
			null => null,
			string text => text,
			_ => value.ToString(),
		};
	}
}
