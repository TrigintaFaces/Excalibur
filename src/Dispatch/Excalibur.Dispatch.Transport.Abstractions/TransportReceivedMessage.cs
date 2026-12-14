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
	/// Gets or sets an identifier for THIS DELIVERY, for correlating a log line or a trace with it.
	/// </summary>
	/// <value>
	/// The producer's own identifier when the message carried one, otherwise a provider-supplied value
	/// that is distinct per delivery.
	/// </value>
	/// <remarks>
	/// <para>
	/// <b>It names a delivery, not a message, and it is NOT a deduplication key.</b> Two redeliveries of
	/// one message have two distinct values here, and two concurrent receivers of one queue may report the
	/// same value for two distinct messages. So it is neither stable across redeliveries nor injective
	/// across receivers, and keying an idempotency store on it admits <b>both</b> duplicate execution
	/// <b>and</b> suppression of a message that was never seen. The deduplication key is
	/// <see cref="MessageId"/>, and it is the only member of this type that may be used as one.
	/// </para>
	/// <para>
	/// <b>Distinctness is the MINTER's obligation, not the receiver's.</b> Where the wire carries no
	/// identifier a provider mints one and distinct deliveries get distinct values. Where the producer
	/// supplied one, this is that value — so two messages published with the same identifier arrive with
	/// the same value here, and no receiver can prevent that. Do not read this member as a uniqueness
	/// guarantee the framework enforces.
	/// </para>
	/// <para>
	/// <b>It is not unique across receiver instances or processes.</b> A RabbitMQ delivery tag is
	/// per-channel and starts at 1, so two consumers of one queue in two processes can each report 1 for two
	/// distinct messages. A value unique only within a process cannot key a store shared across processes.
	/// </para>
	/// </remarks>
	public string DeliveryId { get; set; } = string.Empty;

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
	/// <para>
	/// <b>A PROVIDER MUST NEVER POPULATE THIS WITH A PER-DELIVERY VALUE.</b> A provider that cannot obtain
	/// an identifier the producer supplied, or one the broker repeats across redeliveries, leaves this
	/// <see langword="null"/>. It does not fall back to <see cref="DeliveryId"/>, to a delivery tag, to a
	/// receipt handle, or to a freshly generated value. This is stated as a prohibition rather than as a
	/// preference because the wrong fix looks helpful: a contributor seeing a null value here beside a
	/// populated <see cref="DeliveryId"/> may wire the two together and believe a gap was closed. Doing so
	/// makes every redelivery present a new key, so an inbox keyed on this deduplicates nothing while
	/// appearing to — the failure is silent and nothing downstream ever learns of it.
	/// </para>
	/// <para>
	/// <b>Null is the honest answer and it is safe.</b> It means the message has no identity that survives
	/// redelivery, so <b>no deduplication can apply to it at all</b> — the message is delivered
	/// at-least-once with no duplicate suppression available, and a handler for it must be idempotent by
	/// some key of its own or by none. The framework does not substitute a value: the receive path assigns
	/// the dispatch identity only when this member is present and otherwise records an unkeyed delivery, so
	/// the weaker guarantee is visible on a counter rather than hidden behind a key nobody can trust.
	/// </para>
	/// <para>
	/// <b>A broker-derived identifier is stable only within one topic incarnation on one cluster.</b> A
	/// Kafka <c>topic:partition:offset</c> names a record's position in its partition, so it survives a
	/// rebalance, a consumer-group reset and compaction — but a topic deleted and re-created under the same
	/// name restarts its offsets, and a copy of a topic on another cluster does not preserve them. Across
	/// either boundary a value here can name a different message than it did before. Deduplicating across
	/// a cluster migration or a topic re-creation requires a producer-supplied identifier.
	/// </para>
	/// <para>
	/// <b>Where the producer supplied the identifier, distinctness is the PRODUCER's obligation.</b> Two
	/// distinct messages published with one identifier are indistinguishable here, and an inbox will
	/// suppress the second as a duplicate.
	/// </para>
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
	/// <para>
	/// Transport implementations store their native acknowledgment tokens here.
	/// For example, AWS SQS stores <c>ReceiptHandle</c>, Azure Service Bus stores <c>LockToken</c>,
	/// Kafka stores <c>Offset</c> and <c>Partition</c>.
	/// </para>
	/// <para>
	/// <b>Key names, their presence and their value types belong to the transport, not to this contract.</b>
	/// Every lookup is miss-possible and a reader must not fail on an absent key. The names a consumer may
	/// rely on are published as constants — see <see cref="TransportOrderingMetadata"/>; anything else is
	/// an implementation detail of one provider and may change.
	/// </para>
	/// <para>
	/// <b>It carries the live settlement token, and it is valid only for the duration of the dispatch.</b>
	/// Nothing outside the owning provider may mutate it: overwriting or clearing an entry here can make
	/// every subsequent acknowledgement fail permanently, so the message is never settled and the broker
	/// redelivers it. Capturing it beyond the receive callback's return is undefined — after settlement the
	/// entries may name a reused or released broker resource.
	/// </para>
	/// </remarks>
	/// <value>The provider-specific data dictionary.</value>
	public Dictionary<string, object> ProviderData { get; init; } = [];
}
