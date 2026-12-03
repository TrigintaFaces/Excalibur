// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Represents a message received from a transport.
/// This is the slim replacement for <c>MessageEnvelope</c> in the transport layer,
/// following the Microsoft.Extensions.AI minimal-type pattern.
/// </summary>
/// <remarks>
/// Provider-specific data (lock tokens, receipt handles, consumer offsets, delivery tags)
/// flows via <see cref="ProviderData"/> so the core interface stays transport-agnostic.
/// </remarks>
public sealed class TransportReceivedMessage
{
	/// <summary>
	/// Gets or sets an identifier for this received message, for correlation and diagnostics.
	/// </summary>
	/// <value>
	/// The producer's own identifier when the message carried one, otherwise a provider-supplied value
	/// that is distinct per broker record.
	/// </value>
	/// <remarks>
	/// <para>
	/// <b>Guarantee:</b> two distinct messages never receive the same value <b>within one receiver
	/// instance</b>. A provider populates it from the producer's identifier where the wire carries one, and
	/// otherwise from something distinct per broker record — an append position, a receipt, a delivery tag.
	/// </para>
	/// <para>
	/// <b>It is not unique across receiver instances or processes.</b> A RabbitMQ delivery tag is
	/// per-channel and starts at 1, so two consumers of one queue in two processes can each report 1 for two
	/// distinct messages. A value unique only within a process cannot key a store shared across processes.
	/// </para>
	/// <para>
	/// <b>It is not promised to be the same across redeliveries of one message.</b> A provider falling
	/// back to a per-record value gives a redelivery a different identifier, because the record is
	/// different. Use it to correlate a log line or a trace with a delivery, not as a deduplication key;
	/// the deduplication key is <see cref="MessageId"/>.
	/// </para>
	/// </remarks>
	public string Id { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the identity of the message, stable across every redelivery of it: the key an inbox
	/// deduplicates on.
	/// </summary>
	/// <value>
	/// The producer's identifier when the message carried one; otherwise a broker identifier that names the
	/// same record on every redelivery (a Kafka <c>topic:partition:offset</c>, an SQS message id); otherwise
	/// <see langword="null"/>.
	/// </value>
	/// <remarks>
	/// A <see langword="null"/> value means the message has no identity that survives redelivery, so no
	/// deduplication can apply to it. A delivery-scoped value, such as a RabbitMQ delivery tag, is never
	/// reported here.
	/// </remarks>
	public string? MessageId { get; set; }

	/// <summary>
	/// Gets or sets the message body content.
	/// </summary>
	/// <value>The message body as a byte buffer.</value>
	public ReadOnlyMemory<byte> Body { get; set; }

	/// <summary>
	/// Gets or sets the content type of the message body.
	/// </summary>
	/// <value>The MIME content type of the body.</value>
	public string? ContentType { get; set; }

	/// <summary>
	/// Gets or sets the message type identifier for routing and processing.
	/// </summary>
	/// <value>The message type identifier.</value>
	public string? MessageType { get; set; }

	/// <summary>
	/// Gets or sets the correlation identifier for message tracking across services.
	/// </summary>
	/// <value>The correlation identifier.</value>
	public string? CorrelationId { get; set; }

	/// <summary>
	/// Gets or sets the subject/label of the message.
	/// </summary>
	/// <value>The message subject.</value>
	public string? Subject { get; set; }

	/// <summary>
	/// Gets or sets the number of times the broker has delivered this message, counting this delivery.
	/// </summary>
	/// <value>
	/// The broker's delivery count, 1 on the first delivery; or <see langword="null"/> when the broker does
	/// not report one for this message.
	/// </value>
	/// <remarks>
	/// A <see langword="null"/> count is not zero: it means nobody counted. A retry policy with a terminal
	/// attempt limit must keep its own durable count for such a message; reading the absence as a low count
	/// retries a failing message forever.
	/// </remarks>
	public int? DeliveryCount { get; set; }

	/// <summary>
	/// Gets or sets the time when the message was enqueued at the broker.
	/// </summary>
	/// <value>The enqueue timestamp.</value>
	public DateTimeOffset EnqueuedAt { get; set; }

	/// <summary>
	/// Gets or sets the source queue or subscription where this message was received.
	/// </summary>
	/// <value>The source name.</value>
	public string? Source { get; set; }

	/// <summary>
	/// Gets or sets the partition key for the message.
	/// </summary>
	/// <value>The partition key.</value>
	public string? PartitionKey { get; set; }

	/// <summary>
	/// Gets or sets the message group ID (session ID in Azure, ordering key in Google).
	/// </summary>
	/// <value>The message group identifier.</value>
	public string? MessageGroupId { get; set; }

	/// <summary>
	/// Gets or sets the time when the message lock expires (for peek-lock scenarios).
	/// </summary>
	/// <value>The lock expiration timestamp, or <see langword="null"/> if not locked.</value>
	public DateTimeOffset? LockExpiresAt { get; set; }

	/// <summary>
	/// Gets the message properties/attributes received from the broker.
	/// </summary>
	/// <value>The read-only message properties dictionary.</value>
	public IReadOnlyDictionary<string, object> Properties { get; init; } =
		new Dictionary<string, object>(StringComparer.Ordinal);

	/// <summary>
	/// Gets provider-specific data: lock tokens, receipt handles, consumer offsets, delivery tags.
	/// </summary>
	/// <remarks>
	/// Transport implementations store their native acknowledgment tokens here.
	/// For example, AWS SQS stores <c>ReceiptHandle</c>, Azure Service Bus stores <c>LockToken</c>,
	/// Kafka stores <c>Offset</c> and <c>Partition</c>.
	/// </remarks>
	/// <value>The provider-specific data dictionary.</value>
	public Dictionary<string, object> ProviderData { get; init; } = [];
}
