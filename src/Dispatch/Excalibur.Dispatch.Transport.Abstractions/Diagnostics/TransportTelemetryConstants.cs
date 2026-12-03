// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Transport.Diagnostics;

/// <summary>
/// Constants for transport-layer OpenTelemetry telemetry names and semantic conventions.
/// Extends the <c>DispatchTelemetryConstants</c> naming standard with transport-specific conventions.
/// </summary>
/// <remarks>
/// <para>
/// Meter names follow the established <c>Excalibur.Dispatch.{Component}</c> pattern:
/// <c>Excalibur.Dispatch.Transport.Kafka</c>, <c>Excalibur.Dispatch.Transport.RabbitMQ</c>, etc.
/// </para>
/// <para>
/// Metric names follow the <c>dispatch.transport.*</c> prefix with dot notation.
/// Tag names use dot notation consistent with the core framework.
/// </para>
/// </remarks>
internal static class TransportTelemetryConstants
{
	/// <summary>
	/// Gets the Meter name for a specific transport.
	/// </summary>
	/// <param name="transportName">The transport name (e.g., "Kafka", "RabbitMQ", "AzureServiceBus").</param>
	/// <returns>The meter name in the format <c>Excalibur.Dispatch.Transport.{transportName}</c>.</returns>
	public static string MeterName(string transportName) => $"Excalibur.Dispatch.Transport.{transportName}";

	/// <summary>
	/// Gets the ActivitySource name for a specific transport.
	/// </summary>
	/// <param name="transportName">The transport name (e.g., "Kafka", "RabbitMQ", "AzureServiceBus").</param>
	/// <returns>The activity source name in the format <c>Excalibur.Dispatch.Transport.{transportName}</c>.</returns>
	public static string ActivitySourceName(string transportName) => $"Excalibur.Dispatch.Transport.{transportName}";

	/// <summary>
	/// Standard metric names for transport operations.
	/// </summary>
	[SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "Logical grouping of telemetry constants")]
	public static class MetricNames
	{
		/// <summary>
		/// OpenTelemetry counter <c>{message}</c>: messages a producer attempted to send; a failed attempt carries
		/// <c>error.type</c>.
		/// </summary>
		public const string ClientSentMessages = "messaging.client.sent.messages";

		/// <summary>
		/// OpenTelemetry counter <c>{message}</c>: messages delivered to the consumer, once per delivery.
		/// </summary>
		public const string ClientConsumedMessages = "messaging.client.consumed.messages";

		/// <summary>
		/// OpenTelemetry histogram <c>s</c>: duration of processing a delivered message; a failure carries <c>error.type</c>.
		/// </summary>
		public const string ProcessDuration = "messaging.process.duration";

		/// <summary>
		/// Counter: total messages acknowledged.
		/// </summary>
		public const string MessagesAcknowledged = "dispatch.transport.messages.acknowledged";

		/// <summary>
		/// Counter: total messages rejected.
		/// </summary>
		public const string MessagesRejected = "dispatch.transport.messages.rejected";

		/// <summary>
		/// Counter: total messages routed to dead letter queue.
		/// </summary>
		public const string MessagesDeadLettered = "dispatch.transport.messages.dead_lettered";

		/// <summary>
		/// Histogram: number of messages in a batch operation.
		/// </summary>
		public const string BatchSize = "dispatch.transport.batch.size";

		/// <summary>
		/// Counter: total messages requeued for redelivery.
		/// </summary>
		public const string MessagesRequeued = "dispatch.transport.messages.requeued";
	}

	/// <summary>
	/// Standard tag names for transport telemetry.
	/// </summary>
	[SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "Logical grouping of telemetry constants")]
	public static class Tags
	{
		/// <summary>
		/// The transport provider name (e.g., "Kafka", "AzureServiceBus").
		/// </summary>
		public const string TransportName = "dispatch.transport.name";

		/// <summary>
		/// The destination queue or topic name.
		/// </summary>
		public const string Destination = "dispatch.transport.destination";

		/// <summary>
		/// The source queue or subscription name.
		/// </summary>
		public const string Source = "dispatch.transport.source";

		/// <summary>
		/// The operation being performed (e.g., "send", "receive", "acknowledge").
		/// </summary>
		public const string Operation = "dispatch.transport.operation";

		/// <summary>
		/// The message type.
		/// </summary>
		public const string MessageType = "message.type";

		/// <summary>
		/// The error type.
		/// </summary>
		public const string ErrorType = "error.type";

		/// <summary>
		/// Whether the error is retryable.
		/// </summary>
		public const string IsRetryable = "error.retryable";
	}

	/// <summary>
	/// OpenTelemetry messaging semantic-convention attribute keys and well-known values.
	/// These keys follow the OTel <c>messaging.*</c> semantic conventions (attribute names as of semantic
	/// conventions v1.45.0) so that producer and consumer spans are interoperable with standard tracing
	/// backends, independent of the framework-specific <see cref="Tags"/> above.
	/// </summary>
	[SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "Logical grouping of telemetry constants")]
	public static class MessagingConventions
	{
		/// <summary>
		/// The messaging system identifier (e.g. "rabbitmq", "kafka", "gcp.pubsub", "azure.servicebus", "aws.sqs", "aws.sns").
		/// </summary>
		public const string System = "messaging.system.name";

		/// <summary>
		/// The message destination name (queue, topic, exchange, or ARN).
		/// </summary>
		public const string DestinationName = "messaging.destination.name";

		/// <summary>
		/// The type of messaging operation ("create", "send", "receive", "process" or "settle").
		/// </summary>
		public const string Operation = "messaging.operation.type";

		/// <summary>
		/// The system-specific name of the messaging operation; also the first word of the span name.
		/// </summary>
		public const string OperationName = "messaging.operation.name";

		/// <summary>
		/// The message identifier, when available.
		/// </summary>
		public const string MessageId = "messaging.message.id";

		/// <summary>
		/// The <see cref="Operation"/> value for a producer send.
		/// </summary>
		public const string OperationSend = "send";

		/// <summary>
		/// The <see cref="Operation"/> value for a pull-based receive.
		/// </summary>
		public const string OperationReceive = "receive";

		/// <summary>
		/// Well-known <see cref="System"/> values for the built-in transports.
		/// </summary>
		[SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "Logical grouping of telemetry constants")]
		public static class Systems
		{
			/// <summary>RabbitMQ messaging system.</summary>
			public const string RabbitMq = "rabbitmq";

			/// <summary>Apache Kafka messaging system.</summary>
			public const string Kafka = "kafka";

			/// <summary>Apache Pulsar messaging system.</summary>
			public const string Pulsar = "pulsar";

			/// <summary>Google Cloud Pub/Sub messaging system.</summary>
			public const string GooglePubSub = "gcp.pubsub";

			/// <summary>Azure Service Bus messaging system.</summary>
			public const string AzureServiceBus = "azure.servicebus";

			/// <summary>AWS SQS messaging system.</summary>
			public const string AwsSqs = "aws.sqs";

			/// <summary>AWS SNS messaging system.</summary>
			public const string AwsSns = "aws.sns";

			/// <summary>
			/// Maps a transport name (e.g. <c>"Kafka"</c>, <c>"AzureServiceBus"</c>) to its <c>messaging.system.name</c>
			/// value; a transport with no registered value reports its name in lower case.
			/// </summary>
			public static string For(string transportName) => Excalibur.Dispatch.Transport.TransportMeter.MessagingSystemFor(transportName);
		}
	}

	/// <summary>
	/// Well-known property keys set by decorators and read by transport implementations.
	/// These keys are used in <see cref="TransportMessage.Properties"/> to pass transport-specific hints
	/// without polluting the core interface.
	/// </summary>
	[SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "Logical grouping of telemetry constants")]
	public static class PropertyKeys
	{
		/// <summary>
		/// Ordering key for message ordering (maps to Kafka message key, AWS MessageGroupId, Azure SessionId, Google ordering key).
		/// </summary>
		public const string OrderingKey = "dispatch.ordering.key";

		/// <summary>
		/// Partition key for message routing (maps to Kafka partition, Azure PartitionKey).
		/// </summary>
		public const string PartitionKey = "dispatch.partition.key";

		/// <summary>
		/// Deduplication identifier (maps to AWS MessageDeduplicationId, Azure MessageId for dedup).
		/// </summary>
		public const string DeduplicationId = "dispatch.deduplication.id";

		/// <summary>
		/// Scheduled delivery time as an ISO 8601 string (maps to Azure ScheduledEnqueueTime, Google publish time).
		/// </summary>
		public const string ScheduledTime = "dispatch.scheduled.time";

		/// <summary>
		/// Message priority level (maps to RabbitMQ BasicProperties.Priority).
		/// </summary>
		public const string Priority = "dispatch.priority";

		/// <summary>
		/// Delay in seconds before message becomes visible (maps to AWS DelaySeconds).
		/// </summary>
		public const string DelaySeconds = "dispatch.delay.seconds";
	}
}
