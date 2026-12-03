// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Amazon.SimpleNotificationService.Model;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Aws;

/// <summary>
/// AWS SNS implementation of <see cref="ICloudEventEncoder{TOutbound}" />.
/// </summary>
internal sealed class AwsSnsCloudEventAdapter : ICloudEventEncoder<PublishRequest>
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
	private readonly ILogger<AwsSnsCloudEventAdapter> _logger;
	private readonly AwsSnsCloudEventOptions _snsOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="AwsSnsCloudEventAdapter" /> class.
	/// </summary>
	public AwsSnsCloudEventAdapter(
		IOptions<CloudEventOptions> options,
		CloudEventSerializer serializer,
		ILogger<AwsSnsCloudEventAdapter> logger,
		IOptions<AwsSnsCloudEventOptions>? snsOptions = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);

		_serializer = serializer;
		ArgumentNullException.ThrowIfNull(logger);

		Options = options.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger;
		_snsOptions = snsOptions?.Value ?? new AwsSnsCloudEventOptions();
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
	public async Task<PublishRequest> ToTransportMessageAsync(
		CloudEvent cloudEvent,
		CloudEventMode mode,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(cloudEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var request = new PublishRequest
		{
			TopicArn = string.Empty,
			MessageAttributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal),
		};

		ApplyCloudEventAttributes(request.MessageAttributes, cloudEvent);
		ApplyDispatchAttributes(request.MessageAttributes, cloudEvent);

		switch (mode)
		{
			case CloudEventMode.Structured:
				var payload = _serializer.Formatter.EncodeStructuredModeMessage(cloudEvent, out _);
				request.Message = Encoding.UTF8.GetString(payload.Span);
				request.MessageAttributes[StructuredContentTypeAttribute] =
					CreateStringAttribute(CloudEventsStructuredContentType);
				break;

			case CloudEventMode.Binary:
				request.Message = EncodeBinaryBody(cloudEvent);
				break;

			default:
				throw new NotSupportedException($"CloudEvent mode '{mode}' is not supported for AWS SNS.");
		}

		ApplyProviderOptions(request, cloudEvent);

		_logger.LogDebug(
			"Converted CloudEvent {EventId} to SNS transport message using {Mode} mode",
			cloudEvent.Id,
			mode);

		return await Task.FromResult(request).ConfigureAwait(false);
	}

	/// <summary>
	/// Convenience API to convert a CloudEvent to an SNS <see cref="PublishRequest" /> for a specific topic.
	/// </summary>
	/// <returns> A <see cref="Task" /> representing the asynchronous operation. </returns>
	public async Task<PublishRequest> ToSnsMessageAsync(
		CloudEvent cloudEvent,
		string topicArn,
		CancellationToken cancellationToken,
		CloudEventMode mode = CloudEventMode.Structured)
	{
		ArgumentException.ThrowIfNullOrEmpty(topicArn);

		var request = await ToTransportMessageAsync(cloudEvent, mode, cancellationToken).ConfigureAwait(false);
		request.TopicArn = topicArn;
		return request;
	}

	private string EncodeBinaryBody(CloudEvent cloudEvent) => cloudEvent.Data switch
	{
		null => string.Empty,
		string text => text,
		byte[] bytes => Encoding.UTF8.GetString(bytes),
		ReadOnlyMemory<byte> memory => Encoding.UTF8.GetString(memory.Span),
		_ => _serializer.SerializePayload(cloudEvent.Data),
	};

	private static MessageAttributeValue CreateStringAttribute(string value) =>
		new() { DataType = StringAttributeType, StringValue = value };

	private void ApplyCloudEventAttributes(
		IDictionary<string, MessageAttributeValue> attributes,
		CloudEvent cloudEvent)
	{
		var specVersion = cloudEvent.SpecVersion?.VersionId ?? Options.SpecVersion.VersionId;
		attributes[CeSpecVersionAttribute] = CreateStringAttribute(specVersion);

		if (!string.IsNullOrWhiteSpace(cloudEvent.Type))
		{
			attributes[CeTypeAttribute] = CreateStringAttribute(cloudEvent.Type);
		}

		if (cloudEvent.Source is not null)
		{
			attributes[CeSourceAttribute] = CreateStringAttribute(cloudEvent.Source.ToString());
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Id))
		{
			attributes[CeIdAttribute] = CreateStringAttribute(cloudEvent.Id);
		}

		if (cloudEvent.Time.HasValue)
		{
			attributes[CeTimeAttribute] = CreateStringAttribute(cloudEvent.Time.Value.ToString("O"));
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.DataContentType))
		{
			attributes[CeDataContentTypeAttribute] = CreateStringAttribute(cloudEvent.DataContentType);
		}

		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			attributes[CeSubjectAttribute] = CreateStringAttribute(cloudEvent.Subject);
		}

		if (cloudEvent.DataSchema is not null)
		{
			attributes[CeDataSchemaAttribute] = CreateStringAttribute(cloudEvent.DataSchema.ToString());
		}

		var timeout = GetStringAttribute(cloudEvent, "timeout");
		if (!string.IsNullOrWhiteSpace(timeout))
		{
			attributes[CeTimeoutAttribute] = CreateStringAttribute(timeout);
		}

		var traceParent = GetStringAttribute(cloudEvent, TraceParentAttribute);
		if (!string.IsNullOrWhiteSpace(traceParent))
		{
			attributes[TraceParentAttribute] = CreateStringAttribute(traceParent);
		}

		foreach (var extension in cloudEvent.ExtensionAttributes)
		{
			var value = cloudEvent[extension.Name];
			if (value is null)
			{
				continue;
			}

			var attributeName = $"ce-{extension.Name}";
			if (attributes.ContainsKey(attributeName))
			{
				continue;
			}

			attributes[attributeName] = CreateStringAttribute(value.ToString()!);
		}
	}

	private void ApplyDispatchAttributes(
		IDictionary<string, MessageAttributeValue> attributes,
		CloudEvent cloudEvent)
	{
		AddDispatchAttribute(attributes, cloudEvent, "correlationid");
		AddDispatchAttribute(attributes, cloudEvent, "tenantid");
		AddDispatchAttribute(attributes, cloudEvent, "userid");
		AddDispatchAttribute(attributes, cloudEvent, TraceParentAttribute);
		AddDispatchAttribute(attributes, cloudEvent, "deliverycount");
		AddDispatchAttribute(attributes, cloudEvent, "scheduledtime");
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

	private void ApplyProviderOptions(PublishRequest request, CloudEvent cloudEvent)
	{
		if (!string.IsNullOrWhiteSpace(cloudEvent.Subject))
		{
			request.Subject = cloudEvent.Subject;
		}
		else if (!string.IsNullOrWhiteSpace(_snsOptions.DefaultSubject))
		{
			request.Subject = _snsOptions.DefaultSubject;
		}

		if (_snsOptions.UseFifoFeatures)
		{
			request.MessageGroupId ??= GetStringAttribute(cloudEvent, "messagegroupid")
									   ?? _snsOptions.DefaultMessageGroupId;

			if (_snsOptions.EnableContentBasedDeduplication)
			{
				request.MessageDeduplicationId ??= GetStringAttribute(cloudEvent, "deduplicationid")
												   ?? cloudEvent.Id
												   ?? Guid.NewGuid().ToString();
			}
		}

		if (!_snsOptions.IncludeMessageAttributes)
		{
			request.MessageAttributes.Clear();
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
