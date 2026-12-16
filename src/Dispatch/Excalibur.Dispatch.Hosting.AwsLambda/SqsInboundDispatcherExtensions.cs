// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Amazon.Lambda.SQSEvents;

using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Hosting.AwsLambda;

/// <summary>
/// Runs an SQS-triggered Lambda batch through an <see cref="ITransportInboundDispatcher"/> and reports its
/// partial failures.
/// </summary>
public static class SqsInboundDispatcherExtensions
{
	private const string BodyEncodingAttribute = "dispatch-body-encoding";

	/// <summary>
	/// Dispatches every message of the event and returns the batch response the function must return.
	/// </summary>
	/// <param name="dispatcher">The endpoint's inbound dispatcher.</param>
	/// <param name="sqsEvent">The event the SQS trigger delivered.</param>
	/// <param name="cancellationToken">Cancelled when the invocation must stop.</param>
	/// <returns>
	/// A response listing every message that was not acknowledged. Lambda deletes the others and leaves these on
	/// the queue.
	/// </returns>
	/// <remarks>
	/// The event source mapping must report batch item failures (<c>FunctionResponseTypes:
	/// ReportBatchItemFailures</c>); otherwise Lambda ignores the response and deletes or retries the whole
	/// batch. A message to dead-letter is reported as failed rather than deleted, so it moves to the queue's
	/// dead-letter queue under the queue's redrive policy (<c>maxReceiveCount</c>); a queue with no redrive policy
	/// redelivers it until its retention period ends. Nothing is deleted that no handler completed.
	/// </remarks>
	public static async Task<SQSBatchResponse> DispatchAsync(
		this ITransportInboundDispatcher dispatcher,
		SQSEvent sqsEvent,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(dispatcher);
		ArgumentNullException.ThrowIfNull(sqsEvent);

		var records = sqsEvent.Records ?? [];
		var messages = new TransportReceivedMessage[records.Count];
		for (var i = 0; i < records.Count; i++)
		{
			messages[i] = ToReceivedMessage(records[i]);
		}

		// The receive paths decode a CloudEvent before a message is processed; a trigger hands over the native
		// record, so the same step is applied here or a CloudEvent arrives as a message of no known type.
		await messages.DecodeCloudEventsAsync(CloudEventBinding.HouseConvention, cancellationToken).ConfigureAwait(false);

		var actions = await dispatcher.DispatchBatchAsync(messages, cancellationToken).ConfigureAwait(false);
		var failures = new List<SQSBatchResponse.BatchItemFailure>();
		for (var i = 0; i < records.Count; i++)
		{
			if (actions[i] != MessageAction.Acknowledge)
			{
				failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = records[i].MessageId });
			}
		}

		return new SQSBatchResponse(failures);
	}

	internal static TransportReceivedMessage ToReceivedMessage(SQSEvent.SQSMessage record)
	{
		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		if (record.MessageAttributes is { } attributes)
		{
			foreach (var attribute in attributes)
			{
				properties[attribute.Key] = attribute.Value?.StringValue ?? string.Empty;
			}
		}

		var system = record.Attributes ?? new Dictionary<string, string>(StringComparer.Ordinal);
		var body = record.Body ?? string.Empty;
		return new TransportReceivedMessage
		{
			DeliveryId = record.MessageId,

			// The producer's id when it sent one; otherwise the SQS message id, which every redelivery keeps.
			MessageId = properties.TryGetValue("message-id", out var producerId) && producerId is string { Length: > 0 } id
				? id
				: record.MessageId,
			Body = properties.TryGetValue(BodyEncodingAttribute, out var encoding)
				&& string.Equals(encoding as string, "base64", StringComparison.OrdinalIgnoreCase)
					? Convert.FromBase64String(body)
					: Encoding.UTF8.GetBytes(body),
			ContentType = properties.TryGetValue("content-type", out var contentType) ? contentType as string : null,
			MessageType = properties.TryGetValue("message-type", out var messageType) ? messageType as string : null,
			CorrelationId = properties.TryGetValue(OutboxHeaderNames.CorrelationId, out var correlationId) ? correlationId as string : null,
			DeliveryCount = system.TryGetValue("ApproximateReceiveCount", out var count) && int.TryParse(count, out var deliveries)
				? deliveries
				: 1,
			MessageGroupId = system.TryGetValue("MessageGroupId", out var group) ? group : null,
			Source = record.EventSourceArn,
			Properties = properties,
		};
	}
}
