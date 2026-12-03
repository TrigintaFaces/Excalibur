// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Dispatches messages a serverless trigger has already received to their handlers and says how the trigger
/// must settle each one. The receive loop belongs to the platform; the settlement rules are the inbound
/// pump's.
/// </summary>
/// <remarks>
/// Resolve one by its endpoint name (<c>AddTransportInboundDispatcher</c>) from a function that receives a
/// batch, and hand the returned actions to the trigger: report a <see cref="MessageAction.Requeue"/> as a
/// failed item (Lambda <c>batchItemFailures</c>) or abandon it, dead-letter a
/// <see cref="MessageAction.Reject"/>, and complete an <see cref="MessageAction.Acknowledge"/>. Delivery is at
/// least once; handlers must be idempotent.
/// </remarks>
public interface ITransportInboundDispatcher
{
	/// <summary>
	/// Dispatches a received batch and returns one settlement per message, in the order of
	/// <paramref name="messages"/>.
	/// </summary>
	/// <param name="messages">The messages the trigger received.</param>
	/// <param name="cancellationToken">Cancelled when the invocation must stop; unfinished messages are requeued.</param>
	/// <returns>The action for each message, at the same index as the message.</returns>
	/// <remarks>
	/// Messages sharing an ordering key (<see cref="TransportReceivedMessage.MessageGroupId"/>, else
	/// <see cref="TransportReceivedMessage.PartitionKey"/>) are dispatched one at a time in batch order, and once
	/// one of them is not acknowledged every later message with that key is requeued without being dispatched.
	/// The attempt count is the trigger's <see cref="TransportReceivedMessage.DeliveryCount"/>.
	/// </remarks>
	ValueTask<IReadOnlyList<MessageAction>> DispatchBatchAsync(
		IReadOnlyList<TransportReceivedMessage> messages,
		CancellationToken cancellationToken);
}
