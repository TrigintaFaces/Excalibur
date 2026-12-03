// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// What a transport receiver can do with a message beyond receiving it, as configured. A receiver reports it
/// through <see cref="ITransportReceiver.GetService(Type)"/>; a receiver that reports none is treated as
/// having none of these capabilities.
/// </summary>
/// <remarks>
/// The inbound pump reads these at startup to refuse configurations that would lose messages, rather than
/// discovering them on the first failure.
/// </remarks>
public sealed class TransportReceiverCapabilities
{
	/// <summary>
	/// Gets a value indicating whether a reject without requeue moves the message to a dead-letter destination.
	/// </summary>
	/// <value>
	/// <see langword="true"/> when a dead-letter destination is configured; otherwise <see langword="false"/>,
	/// and a reject without requeue is refused or, on some brokers, discards the message.
	/// </value>
	public bool HasDeadLetterDestination { get; init; }

	/// <summary>
	/// Gets a value indicating whether the broker reports a reliable delivery count on every message.
	/// </summary>
	/// <value>
	/// <see langword="true"/> when <see cref="TransportReceivedMessage.DeliveryCount"/> is always set and counts
	/// every delivery; otherwise <see langword="false"/>, and a terminal retry policy must keep a durable count.
	/// </value>
	public bool ReportsDeliveryCount { get; init; }

	/// <summary>
	/// Gets a value indicating whether a reject with requeue already waits the redelivery backoff before the
	/// message can be delivered again.
	/// </summary>
	/// <value>
	/// <see langword="true"/> when the receiver delays a requeue itself (natively, or in process); otherwise
	/// <see langword="false"/>, and a caller that wants spaced retries must wait before requeueing.
	/// </value>
	public bool PacesRedelivery { get; init; }

	/// <summary>
	/// Gets the capabilities reported by <paramref name="receiver"/>, or an instance reporting none.
	/// </summary>
	/// <param name="receiver">The receiver to ask.</param>
	/// <returns>The receiver's capabilities.</returns>
	public static TransportReceiverCapabilities Of(ITransportReceiver receiver)
	{
		ArgumentNullException.ThrowIfNull(receiver);
		return receiver.GetService(typeof(TransportReceiverCapabilities)) as TransportReceiverCapabilities ?? None;
	}

	private static TransportReceiverCapabilities None { get; } = new();
}
