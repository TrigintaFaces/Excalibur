// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch;

/// <summary>
/// Represents an outbound message staged in the outbox for reliable delivery.
/// </summary>
/// <remarks>
/// Outbound messages are created during business operations and staged in the outbox within the same transaction. This ensures that
/// messages are only published if the business operation succeeds, maintaining consistency between state changes and published events.
/// </remarks>
public sealed class OutboundMessage
{
	/// <summary>
	/// Initializes a new instance of the <see cref="OutboundMessage" /> class.
	/// </summary>
	public OutboundMessage()
	{
		Id = Guid.NewGuid().ToString();
		CreatedAt = DateTimeOffset.UtcNow;
		Status = OutboxStatus.Staged;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="OutboundMessage" /> class with specified values.
	/// </summary>
	/// <param name="messageType"> A type name for the message that the message type registry can resolve — its simple name, its assembly-qualified name, or "Namespace.TypeName, AssemblyName". </param>
	/// <param name="payload"> The serialized message payload. </param>
	/// <param name="destination"> The destination where the message should be delivered. </param>
	/// <param name="headers"> Optional message headers and metadata. </param>
	public OutboundMessage(string messageType, byte[] payload, string destination, IDictionary<string, object>? headers = null)
	{
		Id = Guid.NewGuid().ToString();
		MessageType = messageType ?? throw new ArgumentNullException(nameof(messageType));
		Payload = payload ?? throw new ArgumentNullException(nameof(payload));
		Destination = destination ?? throw new ArgumentNullException(nameof(destination));
		Headers = headers ?? new Dictionary<string, object>(StringComparer.Ordinal);
		CreatedAt = DateTimeOffset.UtcNow;
		Status = OutboxStatus.Staged;
	}

	/// <summary>
	/// Creates an <see cref="OutboundMessage" /> from a dispatch message and its processing context,
	/// propagating the cross-cutting context fields (correlation, causation, and tenant) onto the
	/// staged message in a single place.
	/// </summary>
	/// <param name="messageType"> A type name for the message that the message type registry can resolve — its simple name, its assembly-qualified name, or "Namespace.TypeName, AssemblyName". </param>
	/// <param name="payload"> The serialized message payload. </param>
	/// <param name="destination"> The destination where the message should be delivered. </param>
	/// <param name="context"> The message context the cross-cutting fields are copied from. </param>
	/// <param name="headers"> Optional message headers and metadata. </param>
	/// <returns> A staged <see cref="OutboundMessage" /> with context fields applied. </returns>
	/// <remarks>
	/// <para>
	/// This is the single canonical mapping from <see cref="IMessageContext" /> to a staged
	/// <see cref="OutboundMessage" />. Every direct <c>IOutboxStore.EnqueueAsync</c> implementation
	/// MUST create its message through this factory so that tenant scope (and correlation/causation)
	/// cannot be silently dropped on a convenience path — making the cross-tenant misdelivery bug
	/// structurally inexpressible rather than relying on each store to remember to copy the field.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="context" /> is null. </exception>
	public static OutboundMessage FromContext(
		string messageType,
		byte[] payload,
		string destination,
		IMessageContext context,
		IDictionary<string, object>? headers = null)
	{
		ArgumentNullException.ThrowIfNull(context);

		// The values the application marked for propagation are carried HERE, not by each caller. They
		// used to arrive through the optional `headers` parameter, which seven of the nine stores never
		// passed -- so a marked value reached the broker on some providers and was silently dropped on
		// the rest, with nothing downstream able to tell which had happened. An optional parameter is
		// not a postcondition; doing it here is what makes omitting it inexpressible THROUGH THIS
		// FACTORY, for the same reason CorrelationId and TenantId are read from the context rather than
		// asked for. A store that builds an OutboundMessage by hand is still responsible for the
		// postcondition itself -- which is why the postcondition is stated on IOutboxStore.EnqueueAsync.
		var propagated = context.GetPropagatedItems();

		// ALWAYS a fresh bag, even when nothing was marked. Passing the caller's dictionary straight
		// through would make the staged message ALIAS it, so a later write by the caller would change a
		// message already staged -- and the aliasing would hold on exactly the path nothing was marked,
		// which is the common one and the one an arm about marked values cannot see.
		var merged = new Dictionary<string, object>(
			propagated.Count + (headers?.Count ?? 0),
			StringComparer.Ordinal);

		foreach (var entry in propagated)
		{
			merged[entry.Key] = entry.Value;
		}

		// A caller's own envelope keys win: they are this store's framing, not consumer data, and a
		// store's framing must not be forgeable by consumer data. This overlay is now unreachable for a
		// collision, because SetPropagatedItem refuses the reserved names outright -- a consumer learns
		// at the line they wrote rather than discovering on two of nine providers that their value
		// vanished. It is kept because the reserved set is a list and an overlay is a rule.
		if (headers is not null)
		{
			foreach (var entry in headers)
			{
				merged[entry.Key] = entry.Value;
			}
		}

		return new OutboundMessage(messageType, payload, destination, merged)
		{
			CorrelationId = context.CorrelationId,
			CausationId = context.CausationId,
			TenantId = context.GetTenantId(),
		};
	}

	/// <summary>
	/// The header names an outbox store supplies as its own envelope framing.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Declared once, here, because it is a property of the staging contract rather than of any one
	/// provider. Two of the nine stores supply exactly these five; the other seven supply none. While a
	/// consumer could mark one of these names for propagation, their value reached the broker on the
	/// seven and was silently replaced by the store's on the two — the same consumer code with a
	/// different observable result per provider, which is the defect class the propagation surface
	/// exists to remove, in different keys.
	/// </para>
	/// <para>
	/// <see cref="MessageContextPropagationExtensions.SetPropagatedItem" /> refuses these names, so the
	/// collision is inexpressible rather than resolved by precedence. The precedent is
	/// <c>CloudEventItemAttributes.ReservedNames</c>, which exists for the same reason and records a live
	/// defect in its own remarks.
	/// </para>
	/// </remarks>
	internal static readonly string[] ReservedHeaderNames =
	[
		"MessageId",
		"CorrelationId",
		"CausationId",
		"MessageType",
		"Timestamp",
	];

	/// <summary>
	/// Gets or sets the unique identifier of the outbound message.
	/// </summary>
	/// <value> A unique message identifier, typically a GUID. </value>
	public string Id { get; set; }

	/// <summary>
	/// Gets or sets the name under which the message's .NET type is registered.
	/// </summary>
	/// <value>
	/// A type name the message type registry can resolve, used to reconstruct the message when the entry is
	/// dispatched. The framework's own
	/// writers are not uniform — outbox staging from the dispatch pipeline stores the simple name
	/// (<c>Type.Name</c>), while direct publication through the message-bus publisher stores
	/// <c>Type.FullName</c>. Both resolve.
	/// An ambiguous simple name — one shared by two registered types — resolves to
	/// <b>nothing</b> rather than to either of them, so a collision fails loudly at resolution rather
	/// than deserializing the payload as the wrong type.
	/// </value>
	public string MessageType { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the serialized message payload.
	/// </summary>
	/// <value> The message data as bytes, typically JSON or binary format. </value>
	public byte[] Payload { get; set; } = [];

	/// <summary>
	/// Gets the message headers and metadata.
	/// </summary>
	/// <value> Dictionary containing routing information, correlation IDs, and other message properties. </value>
	public IDictionary<string, object> Headers { get; init; } = new Dictionary<string, object>(StringComparer.Ordinal);

	/// <summary>
	/// Gets or sets the destination where the message should be delivered.
	/// </summary>
	/// <value> Queue name, topic, endpoint, or routing key for message delivery. </value>
	public string Destination { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the timestamp when the message was created.
	/// </summary>
	/// <value> UTC timestamp of message creation. </value>
	public DateTimeOffset CreatedAt { get; set; }

	/// <summary>
	/// Gets or sets the timestamp when the message should be delivered.
	/// </summary>
	/// <value> UTC timestamp for scheduled delivery, null for immediate delivery. </value>
	public DateTimeOffset? ScheduledAt { get; set; }

	/// <summary>
	/// Gets or sets the timestamp when the message was successfully sent.
	/// </summary>
	/// <value> UTC timestamp of successful delivery, null if not yet sent. </value>
	public DateTimeOffset? SentAt { get; set; }

	/// <summary>
	/// Gets or sets the current delivery status of the message.
	/// </summary>
	/// <value> The outbox status indicating the delivery state. </value>
	public OutboxStatus Status { get; set; }

	/// <summary>
	/// Gets or sets the number of delivery attempts made.
	/// </summary>
	/// <value> The retry count, starting from 0 for the first attempt. </value>
	public int RetryCount { get; set; }

	/// <summary>
	/// Gets or sets how many times the message has been claimed for delivery, including the claim that returned it.
	/// </summary>
	/// <remarks>
	/// Unlike <see cref="RetryCount"/>, which counts recorded failures, this counts every claim, so it also
	/// counts a delivery whose publish never reported back because the process stopped. Set by the store's claim
	/// statement; <c>0</c> on a store that does not count claims.
	/// </remarks>
	/// <value> The number of claims, or <c>0</c> when the store does not count them. </value>
	public int DeliveryCount { get; set; }

	/// <summary>
	/// Gets or sets the error message if delivery failed.
	/// </summary>
	/// <value> Error description or exception message, null if no error occurred. </value>
	public string? LastError { get; set; }

	/// <summary>
	/// Gets or sets the timestamp of the last delivery attempt.
	/// </summary>
	/// <value> UTC timestamp of the most recent delivery attempt. </value>
	public DateTimeOffset? LastAttemptAt { get; set; }

	/// <summary>
	/// Gets or sets the identifier of the claim under which this message was handed to the caller.
	/// </summary>
	/// <value>
	/// The claim stamp recorded on the row when this message was claimed, or <see langword="null"/> when the
	/// message was not obtained through a claim.
	/// </value>
	/// <remarks>
	/// <para>
	/// This identifies the CLAIM, not the process. Two claims made by the same processor -- a message whose
	/// lease lapsed while a dispatch hung, then re-claimed by the next drain cycle -- carry different values,
	/// which is the whole point: a completion reported against a claim that has since been superseded must be
	/// distinguishable from one reported by the current holder, and a per-process identity cannot tell them
	/// apart.
	/// </para>
	/// <para>
	/// Callers pass it back on the completion members so the store can decline a write from a caller that no
	/// longer holds the claim. It travels ON the claimed message deliberately: a lookup keyed by message id
	/// would be overwritten by the re-claim, and the stale caller would then read the winner's stamp and pass
	/// the very guard it is meant to fail.
	/// </para>
	/// </remarks>
	public string? DispatcherId { get; set; }

	/// <summary>
	/// Gets or sets the correlation identifier for tracing.
	/// </summary>
	/// <value> Correlation ID for distributed tracing and message flow tracking. </value>
	public string? CorrelationId { get; set; }

	/// <summary>
	/// Gets or sets the causation identifier linking to the triggering message.
	/// </summary>
	/// <value> ID of the message that caused this message to be created. </value>
	public string? CausationId { get; set; }

	/// <summary>
	/// Gets or sets the tenant identifier this message belongs to.
	/// </summary>
	/// <value>
	/// The tenant identifier. Settable as <see langword="null"/> when staging a message that carries no
	/// tenant; on the way back out of a store it is never <see langword="null"/> — see the remarks.
	/// </value>
	/// <remarks>
	/// <para>
	/// <b>Staging accepts an absence; the drain never returns one.</b> A message staged with
	/// <see langword="null"/> here is drained carrying <see cref="TenantScope.UntenantedSentinel"/> — the
	/// reserved untenanted partition — on every conformant store. Untenanted is a <em>value</em>, not an
	/// absence: a second spelling of "no tenant" is a fold, and every fold is a place two paths can
	/// disagree about which partition a message belongs to.
	/// </para>
	/// <para>
	/// So a handler must not branch on <c>TenantId is null</c> to mean untenanted. Compare against
	/// <see cref="TenantScope.UntenantedSentinel"/>, or route the value through
	/// <see cref="KeyedTenantPartition.FromStoredValue(string?)"/>, which is total over every spelling.
	/// </para>
	/// <para>
	/// This postcondition is a contract on the store, enforced by the published outbox conformance kit
	/// rather than by this type — the property is settable so that staging can express "no tenant", which
	/// means the type itself cannot make the absence unrepresentable.
	/// </para>
	/// <para>
	/// The setter accepts any string; the outbox does not. An identifier with leading or trailing
	/// whitespace is refused with an <see cref="ArgumentException"/> when the message is staged — never
	/// trimmed, because trimming would stage it under a different tenant. A message already stored under
	/// such an identifier is still drained and reports it here unchanged.
	/// </para>
	/// </remarks>
	public string? TenantId { get; set; }

	/// <summary>
	/// Gets or sets the message priority for delivery ordering.
	/// </summary>
	/// <value> Priority level, with higher values indicating higher priority. </value>
	public int Priority { get; set; }

	/// <summary>
	/// Gets or sets the partition key for ordered delivery within the same partition.
	/// </summary>
	/// <remarks>
	/// Messages with the same partition key are guaranteed to be delivered in order.
	/// Maps to Kafka partition key, Azure Service Bus session ID, or SQS message group ID.
	/// When null, the transport uses its default partitioning strategy.
	/// </remarks>
	/// <value> The partition key string, or null for default partitioning. </value>
	public string? PartitionKey { get; set; }

	/// <summary>
	/// Gets or sets the group key for logical message grouping.
	/// </summary>
	/// <remarks>
	/// Used for message deduplication and logical grouping across partitions.
	/// Maps to Kafka message key, Azure Service Bus message group, or SQS deduplication ID prefix.
	/// When null, no grouping is applied.
	/// </remarks>
	/// <value> The group key string, or null for no grouping. </value>
	public string? GroupKey { get; set; }

	/// <summary>
	/// Gets or sets the monotonically increasing sequence number for ordering guarantees.
	/// </summary>
	/// <remarks>
	/// <para>
	/// When <see cref="PartitionKey"/> is set, messages with the same partition key MUST be
	/// delivered in ascending <see cref="SequenceNumber"/> order. Outbox processors use this
	/// value to restore ordering after batch failures and retries.
	/// </para>
	/// <para>
	/// The value is typically assigned by the outbox store during staging. A value of 0 means
	/// no explicit sequencing was requested -- ordering falls back to <see cref="CreatedAt"/>.
	/// </para>
	/// </remarks>
	/// <value> A monotonically increasing sequence value, or 0 for unsequenced messages. </value>
	public long SequenceNumber { get; set; }

	/// <summary>
	/// Gets or sets the list of target transports for this message.
	/// </summary>
	/// <value> A comma-separated list of transport names, or null for default routing. </value>
	public string? TargetTransports { get; set; }

	/// <summary>
	/// Gets or sets whether this message requires delivery to multiple transports.
	/// </summary>
	/// <value> True if multi-transport delivery is enabled. </value>
	public bool IsMultiTransport { get; set; }

	/// <summary>
	/// Gets the per-transport delivery records.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Tracks the delivery status of the message to each target transport independently, for multi-transport
	/// fan-out.
	/// </para>
	/// <para>
	/// Per-transport delivery state is persisted in a <strong>separate per-transport delivery table</strong>,
	/// not as a column on the single-message outbox row — so it is intentionally <em>not</em> a field on the
	/// message read/query projection. The single-message read path leaves this collection empty; the publisher
	/// then loads the per-transport deliveries on demand by message id when it needs them. Adding a delivered
	/// transport to this collection is what marks the message multi-transport (see <see cref="AddTransport"/>).
	/// </para>
	/// </remarks>
	public ICollection<OutboundMessageTransport> TransportDeliveries { get; } = [];

	/// <summary>
	/// Adds a target transport for delivery.
	/// </summary>
	/// <param name="transportName">The transport name.</param>
	/// <param name="destination">Optional transport-specific destination.</param>
	/// <returns>The created transport delivery record.</returns>
	public OutboundMessageTransport AddTransport(string transportName, string? destination = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var delivery = new OutboundMessageTransport(Id, transportName) { Destination = destination ?? Destination };

		TransportDeliveries.Add(delivery);
		IsMultiTransport = true;

		// Update TargetTransports string
		UpdateTargetTransportsString();

		return delivery;
	}

	/// <summary>
	/// Gets the delivery record for a specific transport.
	/// </summary>
	/// <param name="transportName">The transport name.</param>
	/// <returns>The transport delivery record, or null if not found.</returns>
	public OutboundMessageTransport? GetTransportDelivery(string transportName)
	{
		foreach (var delivery in TransportDeliveries)
		{
			if (string.Equals(delivery.TransportName, transportName, StringComparison.OrdinalIgnoreCase))
			{
				return delivery;
			}
		}

		return null;
	}

	/// <summary>
	/// Gets all pending transport deliveries.
	/// </summary>
	/// <returns>Transport deliveries that are pending.</returns>
	public IEnumerable<OutboundMessageTransport> GetPendingTransportDeliveries()
	{
		foreach (var delivery in TransportDeliveries)
		{
			if (delivery.Status == TransportDeliveryStatus.Pending)
			{
				yield return delivery;
			}
		}
	}

	/// <summary>
	/// Gets all failed transport deliveries.
	/// </summary>
	/// <returns>Transport deliveries that have failed.</returns>
	public IEnumerable<OutboundMessageTransport> GetFailedTransportDeliveries()
	{
		foreach (var delivery in TransportDeliveries)
		{
			if (delivery.Status == TransportDeliveryStatus.Failed)
			{
				yield return delivery;
			}
		}
	}

	/// <summary>
	/// Determines if all transport deliveries are complete.
	/// </summary>
	/// <returns>True if all transports have been sent or skipped.</returns>
	public bool AreAllTransportsComplete()
	{
		if (!IsMultiTransport || TransportDeliveries.Count == 0)
		{
			return Status == OutboxStatus.Sent;
		}

		foreach (var delivery in TransportDeliveries)
		{
			if (delivery.Status is not (TransportDeliveryStatus.Sent or TransportDeliveryStatus.Skipped))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Updates the aggregate status based on transport delivery statuses.
	/// </summary>
	public void UpdateAggregateStatus()
	{
		if (!IsMultiTransport || TransportDeliveries.Count == 0)
		{
			return;
		}

		var allFailed = true;
		var failedCount = 0;
		var allComplete = true;

		foreach (var delivery in TransportDeliveries)
		{
			var status = delivery.Status;
			if (status == TransportDeliveryStatus.Sending)
			{
				Status = OutboxStatus.Sending;
				return;
			}

			if (status == TransportDeliveryStatus.Failed)
			{
				failedCount++;
			}
			else
			{
				allFailed = false;
			}

			if (status is not (TransportDeliveryStatus.Sent or TransportDeliveryStatus.Skipped))
			{
				allComplete = false;
			}
		}

		if (allComplete)
		{
			MarkSent();
		}
		else if (allFailed)
		{
			Status = OutboxStatus.Failed;
			LastError = "All transport deliveries failed";
		}
		else if (failedCount > 0)
		{
			Status = OutboxStatus.PartiallyFailed;
			LastError = $"{failedCount} of {TransportDeliveries.Count} transports failed";
		}
	}

	/// <summary>
	/// Marks the message as currently being sent.
	/// </summary>
	public void MarkSending()
	{
		Status = OutboxStatus.Sending;
		LastAttemptAt = DateTimeOffset.UtcNow;
	}

	/// <summary>
	/// Marks the message as successfully sent.
	/// </summary>
	public void MarkSent()
	{
		Status = OutboxStatus.Sent;
		SentAt = DateTimeOffset.UtcNow;
		LastError = null;
	}

	/// <summary>
	/// Marks the message as failed with the specified error.
	/// </summary>
	/// <param name="error"> The error description. </param>
	public void MarkFailed(string error)
	{
		ArgumentException.ThrowIfNullOrEmpty(error);

		Status = OutboxStatus.Failed;
		LastError = error;
		RetryCount++;
		LastAttemptAt = DateTimeOffset.UtcNow;
	}

	/// <summary>
	/// Determines if the message is ready for delivery.
	/// </summary>
	/// <returns> True if the message can be sent now, false otherwise. </returns>
	public bool IsReadyForDelivery()
	{
		if (Status != OutboxStatus.Staged)
		{
			return false;
		}

		if (ScheduledAt > DateTimeOffset.UtcNow)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// Determines if the message is eligible for retry delivery.
	/// </summary>
	/// <param name="maxRetries"> Maximum number of retry attempts allowed. </param>
	/// <param name="retryDelayMinutes"> Minimum delay between retry attempts in minutes. </param>
	/// <param name="useExponentialBackoff"> Whether to use exponential backoff for retry delays. </param>
	/// <param name="maxRetryDelayMinutes"> Maximum retry delay in minutes when using exponential backoff. </param>
	/// <returns> True if the message can be retried, false otherwise. </returns>
	public bool IsEligibleForRetry(int maxRetries = 3, int retryDelayMinutes = 5, bool useExponentialBackoff = false, int maxRetryDelayMinutes = 30)
	{
		if (Status != OutboxStatus.Failed)
		{
			return false;
		}

		if (RetryCount >= maxRetries)
		{
			return false;
		}

		if (LastAttemptAt.HasValue)
		{
			double delayMinutes = retryDelayMinutes;

			if (useExponentialBackoff && RetryCount > 0)
			{
				// Exponential backoff: baseDelay * 2^(retryCount-1)
				delayMinutes = retryDelayMinutes * Math.Pow(2, RetryCount - 1);
				delayMinutes = Math.Min(delayMinutes, maxRetryDelayMinutes);
			}

			var nextRetryTime = LastAttemptAt.Value.AddMinutes(delayMinutes);
			return DateTimeOffset.UtcNow >= nextRetryTime;
		}

		return true;
	}

	/// <summary>
	/// Gets the age of the message since creation.
	/// </summary>
	/// <returns> The time elapsed since the message was created. </returns>
	public TimeSpan GetAge() => DateTimeOffset.UtcNow - CreatedAt;

	/// <summary>
	/// Gets the age of the message since last delivery attempt.
	/// </summary>
	/// <returns> The time elapsed since the last delivery attempt, null if never attempted. </returns>
	public TimeSpan? GetTimeSinceLastAttempt() => LastAttemptAt.HasValue ? DateTimeOffset.UtcNow - LastAttemptAt.Value : null;

	/// <inheritdoc />
	public override string ToString() => $"OutboundMessage[{Id}]: {MessageType} -> {Destination} - {Status}";

	private void UpdateTargetTransportsString()
	{
		TargetTransports = BuildTargetTransportsString(TransportDeliveries);
	}

	private static string BuildTargetTransportsString(ICollection<OutboundMessageTransport> transportDeliveries)
	{
		if (transportDeliveries.Count == 0)
		{
			return string.Empty;
		}

		var distinctNames = new HashSet<string>(StringComparer.Ordinal);
		var orderedNames = new List<string>(transportDeliveries.Count);
		var combinedNameLength = 0;

		if (transportDeliveries is IReadOnlyList<OutboundMessageTransport> deliveryList)
		{
			for (var i = 0; i < deliveryList.Count; i++)
			{
				AddDistinctTransportName(deliveryList[i].TransportName, distinctNames, orderedNames, ref combinedNameLength);
			}
		}
		else
		{
			foreach (var delivery in transportDeliveries)
			{
				AddDistinctTransportName(delivery.TransportName, distinctNames, orderedNames, ref combinedNameLength);
			}
		}

		if (orderedNames.Count == 0)
		{
			return string.Empty;
		}

		var totalLength = combinedNameLength + orderedNames.Count - 1;
		return string.Create(totalLength, orderedNames, static (span, names) =>
		{
			var writeIndex = 0;
			for (var i = 0; i < names.Count; i++)
			{
				var name = names[i];
				name.AsSpan().CopyTo(span.Slice(writeIndex));
				writeIndex += name.Length;

				if (i < names.Count - 1)
				{
					span[writeIndex++] = ',';
				}
			}
		});
	}

	private static void AddDistinctTransportName(
		string transportName,
		HashSet<string> distinctNames,
		List<string> orderedNames,
		ref int combinedNameLength)
	{
		if (!distinctNames.Add(transportName))
		{
			return;
		}

		orderedNames.Add(transportName);
		combinedNameLength += transportName.Length;
	}
}
