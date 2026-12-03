// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Represents the result of a message send operation.
/// Replaces <c>PublishResult</c> with cleaner naming aligned to the <see cref="ITransportSender"/> contract.
/// </summary>
/// <remarks>
/// A result is produced only by the <c>Success</c> and <c>Failure</c> factories. A success always names
/// the message and never carries an error; a failure always carries an error. There is no public
/// constructor and no settable member, so no other combination can be built.
/// </remarks>
public sealed class SendResult
{
	private SendResult(
		string? messageId,
		SendError? error,
		long? sequenceNumber,
		string? partition,
		DateTimeOffset? acceptedAt)
	{
		MessageId = messageId;
		Error = error;
		SequenceNumber = sequenceNumber;
		Partition = partition;
		AcceptedAt = acceptedAt;
	}

	/// <summary>
	/// Gets a value indicating whether the send operation was successful.
	/// </summary>
	/// <value>
	/// <see langword="true"/> if the send succeeded, in which case <see cref="MessageId"/> is set and
	/// <see cref="Error"/> is <see langword="null"/>; otherwise <see langword="false"/>, in which case
	/// <see cref="Error"/> is set.
	/// </value>
	[MemberNotNullWhen(true, nameof(MessageId))]
	[MemberNotNullWhen(false, nameof(Error))]
	public bool IsSuccess => Error is null;

	/// <summary>
	/// Gets the identifier of the message this result is about.
	/// </summary>
	/// <value>
	/// For a success, the identifier the broker assigned, or the sender's own identifier where the broker
	/// assigns none; never <see langword="null"/> or empty. For a failure, the identifier of the input
	/// message when the transport supplied one (so a failed batch entry can be matched to its input), or
	/// <see langword="null"/>.
	/// </value>
	public string? MessageId { get; }

	/// <summary>
	/// Gets the sequence number assigned by the broker (if supported).
	/// </summary>
	/// <value>The sequence number, or <see langword="null"/> if not applicable.</value>
	public long? SequenceNumber { get; }

	/// <summary>
	/// Gets the partition or shard where the message was stored.
	/// </summary>
	/// <value>The partition identifier, or <see langword="null"/> if not applicable.</value>
	public string? Partition { get; }

	/// <summary>
	/// Gets the timestamp when the message was accepted by the broker.
	/// </summary>
	/// <value>The acceptance timestamp, or <see langword="null"/> if not available.</value>
	public DateTimeOffset? AcceptedAt { get; }

	/// <summary>
	/// Gets the error information if the send failed.
	/// </summary>
	/// <value>The error details, or <see langword="null"/> if the send succeeded.</value>
	public SendError? Error { get; }

	/// <summary>
	/// Creates a successful send result accepted now.
	/// </summary>
	/// <param name="messageId">The message ID assigned by the broker.</param>
	/// <returns>A successful <see cref="SendResult"/> whose <see cref="AcceptedAt"/> is the current time.</returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="messageId"/> is null or empty.</exception>
	public static SendResult Success(string messageId)
	{
		ArgumentException.ThrowIfNullOrEmpty(messageId);
		return new(messageId, error: null, sequenceNumber: null, partition: null, DateTimeOffset.UtcNow);
	}

	/// <summary>
	/// Creates a successful send result carrying what the broker reported about where and when the
	/// message was stored.
	/// </summary>
	/// <param name="messageId">The message ID assigned by the broker.</param>
	/// <param name="sequenceNumber">
	/// The sequence number or offset the broker assigned, or <see langword="null"/> if it assigns none.
	/// </param>
	/// <param name="partition">
	/// The partition or shard the message was stored in, or <see langword="null"/> if not applicable.
	/// </param>
	/// <param name="acceptedAt">
	/// When the broker accepted the message, or <see langword="null"/> if the transport cannot state it.
	/// The value is recorded as given; it is not defaulted to the current time.
	/// </param>
	/// <returns>A successful <see cref="SendResult"/>.</returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="messageId"/> is null or empty.</exception>
	public static SendResult Success(string messageId, long? sequenceNumber, string? partition, DateTimeOffset? acceptedAt)
	{
		ArgumentException.ThrowIfNullOrEmpty(messageId);
		return new(messageId, error: null, sequenceNumber, partition, acceptedAt);
	}

	/// <summary>
	/// Creates a failed send result.
	/// </summary>
	/// <param name="error">The error that occurred.</param>
	/// <returns>A failed <see cref="SendResult"/> with no <see cref="MessageId"/>.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="error"/> is null.</exception>
	public static SendResult Failure(SendError error)
	{
		ArgumentNullException.ThrowIfNull(error);
		return new(messageId: null, error, sequenceNumber: null, partition: null, acceptedAt: null);
	}

	/// <summary>
	/// Creates a failed send result that names the input message it is about.
	/// </summary>
	/// <param name="messageId">
	/// The identifier of the input message that failed. Use this for a batch entry, so the caller can tell
	/// which of its own messages to retry. A null or empty identifier is recorded as no identifier: this
	/// factory runs on failure paths and does not add a second failure to the one being reported.
	/// </param>
	/// <param name="error">The error that occurred.</param>
	/// <returns>A failed <see cref="SendResult"/> carrying <paramref name="messageId"/>.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="error"/> is null.</exception>
	public static SendResult Failure(string? messageId, SendError error)
	{
		ArgumentNullException.ThrowIfNull(error);
		return new(
			string.IsNullOrEmpty(messageId) ? null : messageId,
			error,
			sequenceNumber: null,
			partition: null,
			acceptedAt: null);
	}
}
