// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// Provides batch and transactional operations for outbox stores.
/// Implementations that support efficient batch operations should implement this interface
/// alongside <see cref="IOutboxStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Cancellation: key off YOUR token, never off the exception type.</b> When the token you pass is
/// cancelled, an operation on this interface may surface either an
/// <see cref="OperationCanceledException"/> or the backing provider's own fault type. The class is
/// deliberately UNSPECIFIED, because each provider sits on a different client library and those
/// libraries disagree: some raise a cancellation exception, some raise an ordinary error carrying a
/// provider-specific cancellation signature, and whether a token is attached to the exception at all
/// depends on where in the call the cancellation landed. A caller that types its filter on
/// <see cref="OperationCanceledException"/> will therefore miss real cancellations on some providers.
/// </para>
/// <para>
/// The portable test is your own token, which you already hold:
/// </para>
/// <code>
/// try
/// {
///     _ = await store.TryMarkSentAndReceivedAsync(messageId, entry, stoppingToken);
/// }
/// catch (Exception) when (stoppingToken.IsCancellationRequested)
/// {
///     // A clean stop. Do not record a delivery failure and do not trip a breaker.
///     break;
/// }
/// </code>
/// <para>
/// Note also what NOT to read from the exception: an <see cref="OperationCanceledException"/>'s own
/// <see cref="OperationCanceledException.CancellationToken"/> is informational and is frequently absent.
/// A client entered with an already-cancelled token commonly throws with no token attached, so
/// <c>exception.CancellationToken.IsCancellationRequested</c> reads <see langword="false"/> on a genuine
/// cancellation. Ask your own token instead.
/// </para>
/// <para>
/// <b>On any fault the outcome is INDETERMINATE.</b> A cancellation or error raised while a write is in
/// flight does not establish that nothing was written — the fault may arrive after the store's commit
/// reached the server. A caller must not infer "nothing happened" from a thrown exception. Where it
/// matters, re-read the state rather than assuming it. These operations are safe to retry: a repeat
/// mark-sent for a message already marked is accepted rather than treated as an error.
/// </para>
/// </remarks>
public interface IOutboxStoreBatch
{
	/// <summary>Marks a batch of messages as successfully sent.</summary>
	/// <param name="messageIds">The identifiers to mark. An empty list is a no-op, not an error.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>A task that completes when every named message is marked.</returns>
	/// <remarks>
	/// Already-sent identifiers are accepted rather than refused, so a retried batch converges instead of
	/// failing. An identifier that does not exist is ignored. See the interface remarks for the
	/// cancellation contract and for why a fault leaves the outcome indeterminate.
	/// </remarks>
	ValueTask MarkBatchSentAsync(IReadOnlyList<string> messageIds, CancellationToken cancellationToken);

	/// <summary>Marks a batch of messages as failed.</summary>
	/// <param name="messageIds">The identifiers to mark. An empty list is a no-op, not an error.</param>
	/// <param name="reason">The failure reason recorded against each message.</param>
	/// <param name="retryCount">The attempt count recorded against each message.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>A task that completes when every named message is marked.</returns>
	/// <remarks>
	/// See the interface remarks for the cancellation contract. In particular, a caller must NOT call this
	/// because its own token was cancelled: a cancellation is not a delivery failure, and recording one
	/// consumes an attempt and can advance a message toward its dead-letter threshold on nothing worse
	/// than a shutdown.
	/// </remarks>
	ValueTask MarkBatchFailedAsync(IReadOnlyList<string> messageIds, string reason, int retryCount, CancellationToken cancellationToken);

	/// <summary>Atomically marks message as sent and creates the inbox entry in one transaction, so a redelivery is skipped rather than reprocessed (effectively-once processing; delivery remains at-least-once).</summary>
	/// <param name="messageId">The outbox message to mark as sent.</param>
	/// <param name="inboxEntry">The inbox entry written in the same transaction.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> when the message was marked and the inbox entry written together;
	/// <see langword="false"/> when the message was not in a state that could be marked.
	/// </returns>
	/// <remarks>
	/// <para>
	/// Both writes commit together or neither does, which is what makes a redelivery skippable: an inbox
	/// entry can never exist for a message whose outbox row was not marked, and the reverse cannot happen
	/// either.
	/// </para>
	/// <para>
	/// <b>A thrown exception does not mean the transaction was rolled back.</b> The fault may arrive after
	/// the commit reached the server, in which case the store cannot distinguish "rolled back" from
	/// "committed, and the acknowledgement was lost" — and reports both the same way. Treat a fault as
	/// indeterminate and re-read if the distinction matters to you. See the interface remarks for the
	/// cancellation contract.
	/// </para>
	/// </remarks>
	ValueTask<bool> TryMarkSentAndReceivedAsync(string messageId, InboxEntry inboxEntry, CancellationToken cancellationToken);
}
