// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Messaging.ServiceBus;

using Excalibur.Dispatch.Transport;

using Microsoft.Azure.Functions.Worker;

namespace Excalibur.Dispatch.Hosting.AzureFunctions;

/// <summary>
/// Runs a Service Bus–triggered function's messages through an <see cref="ITransportInboundDispatcher"/> and
/// settles each one through the trigger's message actions.
/// </summary>
public static class ServiceBusInboundDispatcherExtensions
{
	/// <summary>
	/// Dispatches the messages and completes, abandons or dead-letters each one.
	/// </summary>
	/// <param name="dispatcher">The endpoint's inbound dispatcher.</param>
	/// <param name="messages">The messages the trigger delivered.</param>
	/// <param name="messageActions">The trigger's settlement actions.</param>
	/// <param name="cancellationToken">Cancelled when the invocation must stop.</param>
	/// <returns>A task that completes when every message is settled.</returns>
	/// <remarks>
	/// The trigger must not settle messages itself: set <c>AutoCompleteMessages = false</c> on the
	/// <c>ServiceBusTrigger</c>. An acknowledged message is completed, a requeued one abandoned (Service Bus
	/// redelivers it and counts the delivery), and a rejected one dead-lettered with the reason.
	/// </remarks>
	public static async Task DispatchAsync(
		this ITransportInboundDispatcher dispatcher,
		IReadOnlyList<ServiceBusReceivedMessage> messages,
		ServiceBusMessageActions messageActions,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(dispatcher);
		ArgumentNullException.ThrowIfNull(messages);
		ArgumentNullException.ThrowIfNull(messageActions);

		var received = new TransportReceivedMessage[messages.Count];
		for (var i = 0; i < messages.Count; i++)
		{
			received[i] = ToReceivedMessage(messages[i]);
		}

		// The receive paths decode a CloudEvent before a message is processed; a trigger hands over the native
		// message, so the same step is applied here or a CloudEvent arrives as a message of no known type.
		await received.DecodeCloudEventsAsync(CloudEventBinding.Amqp10, cancellationToken).ConfigureAwait(false);

		var actions = await dispatcher.DispatchBatchAsync(received, cancellationToken).ConfigureAwait(false);
		for (var i = 0; i < messages.Count; i++)
		{
			// Settled on a token of its own: a message the handler finished is completed even when the
			// invocation is being cancelled, and one that is not is still handed back.
			switch (actions[i])
			{
				case MessageAction.Acknowledge:
					await messageActions.CompleteMessageAsync(messages[i], CancellationToken.None).ConfigureAwait(false);
					break;
				case MessageAction.Reject:
					await messageActions.DeadLetterMessageAsync(
						messages[i],
						deadLetterReason: "rejected by the inbound dispatcher",
						cancellationToken: CancellationToken.None).ConfigureAwait(false);
					break;
				default:
					await messageActions.AbandonMessageAsync(messages[i], cancellationToken: CancellationToken.None).ConfigureAwait(false);
					break;
			}
		}
	}

	internal static TransportReceivedMessage ToReceivedMessage(ServiceBusReceivedMessage message)
	{
		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (var property in message.ApplicationProperties)
		{
			if (property.Value is not null)
			{
				properties[property.Key] = property.Value;
			}
		}

		return new TransportReceivedMessage
		{
			DeliveryId = message.MessageId,
			// Set by the sender and unchanged on redelivery, so it is the key a redelivery is recognised by.
			MessageId = string.IsNullOrEmpty(message.MessageId) ? null : message.MessageId,
			Body = message.Body.ToMemory(),
			ContentType = message.ContentType,
			MessageType = properties.TryGetValue("message-type", out var messageType) ? messageType as string : null,
			CorrelationId = message.CorrelationId,
			Subject = message.Subject,
			DeliveryCount = message.DeliveryCount,
			EnqueuedAt = message.EnqueuedTime,
			MessageGroupId = message.SessionId,
			PartitionKey = message.PartitionKey,
			LockExpiresAt = message.LockedUntil,
			Properties = properties,
		};
	}
}
