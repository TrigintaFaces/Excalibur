// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Action to take after processing a received message in an <see cref="ITransportSubscriber"/> handler.
/// </summary>
public enum MessageAction
{
	/// <summary>
	/// Acknowledge the message (mark as successfully processed).
	/// </summary>
	Acknowledge,

	/// <summary>
	/// Reject the message (mark as failed, do not requeue).
	/// </summary>
	/// <remarks>
	/// This is the dead-letter outcome: the message goes to the transport's dead-letter destination where one
	/// is configured. Where none is, the behaviour is per transport: Kafka and Pulsar keep the message (a
	/// receiver refuses the reject; a subscriber redelivers it), IBM MQ throws, and the remaining brokers
	/// discard it with a warning. Check <see cref="TransportReceiverCapabilities.HasDeadLetterDestination"/>. See
	/// <see cref="ITransportReceiver.RejectAsync"/>.
	/// </remarks>
	Reject,

	/// <summary>
	/// Requeue the message for redelivery.
	/// </summary>
	Requeue,
}
