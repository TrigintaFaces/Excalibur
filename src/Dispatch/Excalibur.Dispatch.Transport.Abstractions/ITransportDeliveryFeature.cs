// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// What the transport knows about the delivery a message arrived on, readable from a handler.
/// </summary>
/// <remarks>
/// <para>
/// Read it with <see cref="TransportDeliveryContextExtensions.GetTransportDeliveryFeature"/>. It is a
/// typed context feature rather than an <see cref="IMessageContext.Items"/> entry, so nothing a sender
/// puts on the wire can forge it.
/// </para>
/// <para>
/// <b>It is <see langword="null"/> unless the inbound pump built the context, and <see langword="null"/>
/// does NOT mean the message was dispatched in-process.</b> Several transports hand the pipeline an
/// already-deserialized message with no broker metadata to report, and a message received that way reads
/// <see langword="null"/> here. The question "did this come from outside the process?" is answered by
/// <see cref="Features.IMessageDirectionFeature"/>, not by this feature's presence.
/// </para>
/// <para>
/// <b>Lifetime: the dispatch.</b> The values are the provider's own and are valid while the handler runs.
/// Capturing the feature beyond the handler's return is undefined — the provider may by then have settled
/// the delivery and released or reused what these values name.
/// </para>
/// <para>
/// <b>No collection is exposed, deliberately.</b> The provider's property and provider-data maps are the
/// live ones it settles the delivery from, so handing them out as <c>IReadOnlyDictionary</c> would let a
/// cast reach the settlement token and make every later acknowledgement fail. Reading through
/// <see cref="TryGetProviderValue"/> costs no copy and makes that unreachable.
/// </para>
/// </remarks>
public interface ITransportDeliveryFeature
{
	/// <summary>
	/// Gets the name the host configured this transport under.
	/// </summary>
	/// <value>
	/// The pump's name for the transport, never the broker's own. It is stable for the life of the
	/// receiver, so it is safe to key a metric on.
	/// </value>
	string TransportName { get; }

	/// <summary>
	/// Gets the identifier of THIS DELIVERY.
	/// </summary>
	/// <value>
	/// The value of <see cref="TransportReceivedMessage.DeliveryId"/>; read its remarks before using it.
	/// </value>
	/// <remarks>
	/// <b>Never key an idempotency store on this.</b> It is neither stable across redeliveries of one
	/// message nor injective across concurrent receivers, so doing so admits both duplicate execution and
	/// suppression of a message that was never seen. Use it to correlate a log line or a trace with a
	/// delivery. <see cref="MessageId"/> is the only member here that may key deduplication.
	/// </remarks>
	string DeliveryId { get; }

	/// <summary>
	/// Gets the identity of the message, stable across every redelivery of it.
	/// </summary>
	/// <value>
	/// The value of <see cref="TransportReceivedMessage.MessageId"/>, or <see langword="null"/>.
	/// </value>
	/// <remarks>
	/// <see langword="null"/> means this message has no identity that survives redelivery, so no
	/// deduplication can apply to it at all — not that one was merely unavailable here.
	/// </remarks>
	string? MessageId { get; }

	/// <summary>
	/// Looks up a property the message arrived with — a broker attribute or a sender-supplied header.
	/// </summary>
	/// <param name="key"> The property name. </param>
	/// <param name="value"> The value when present; otherwise <see langword="null"/>. </param>
	/// <returns> <see langword="true"/> when the property is present; otherwise <see langword="false"/>. </returns>
	/// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
	bool TryGetProperty(string key, out object? value);

	/// <summary>
	/// Looks up one of the transport's native values — a Kafka partition or offset, an Azure Service Bus
	/// sequence number.
	/// </summary>
	/// <remarks>
	/// Key names belong to the transport, so every lookup is miss-possible and a caller must not fail on an
	/// absent key. The names a consumer may rely on are published as constants — see
	/// <see cref="TransportOrderingMetadata"/> for the monotonic sequences; Kafka also reports its partition
	/// under <see cref="TransportOrderingMetadata.KafkaPartitionKey"/>.
	/// </remarks>
	/// <param name="key"> The provider-data key. </param>
	/// <param name="value"> The value when present; otherwise <see langword="null"/>. </param>
	/// <returns> <see langword="true"/> when the key is present; otherwise <see langword="false"/>. </returns>
	/// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
	bool TryGetProviderValue(string key, out object? value);
}
