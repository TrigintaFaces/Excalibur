// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Defines a store for message deduplication tracking.
/// </summary>
/// <remarks>
/// <para>
/// <b>The <c>messageId</c> parameter is NOT a message id.</b> It is an opaque composed identity carrying
/// the resolved tenant, the message id and the handler type, joined so that no term can forge a
/// boundary. Treat it as a single opaque key: do not parse it, do not split it, and do not assume the
/// bare message id can be recovered from it. The parameter keeps its name because this is shipped public
/// API; the name is historical and the contract below is authoritative.
/// </para>
/// <para>
/// <b>Two obligations fall on an implementation and neither is expressible in these signatures.</b>
/// </para>
/// <para>
/// <b>Ordinal equality.</b> Identities MUST be compared byte-for-byte. A store that case-folds, trims or
/// Unicode-normalises keys re-collides identities the framework deliberately separated, because tenant
/// ids and handler type names can differ only in case. The collision then happens inside the store,
/// where nothing in the framework can observe it, and its effect is a message marked handled whose
/// handler never ran.
/// </para>
/// <para>
/// <b>No truncation.</b> An identity is materially longer than a bare message id, because it carries a
/// fully-qualified handler type name. An implementation MUST NOT silently shorten or fold one to fit a
/// bounded key such as a fixed-width column, a bounded document id or a hash bucket. Throwing on an
/// over-long key is correct and loud. Truncating is silent, and it reintroduces the cross-tenant
/// collision the composed identity exists to prevent.
/// </para>
/// <para>
/// Recording an identity does NOT give the caller exactly-once delivery: the framework writes the record
/// after the handler returns, so a process that dies between the two re-delivers. Consumers must remain
/// idempotent.
/// </para>
/// </remarks>
public interface IDeduplicationStore
{
	/// <summary>
	/// Checks if a message has been processed.
	/// </summary>
	/// <param name="messageId"> The opaque composed identity. See the interface remarks: it is not a bare message id, and an implementation owes ordinal comparison and no truncation. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> True if the message has been processed; otherwise, false. </returns>
	Task<bool> ContainsAsync(string messageId, CancellationToken cancellationToken);

	/// <summary>
	/// Marks a message as processed.
	/// </summary>
	/// <param name="messageId"> The opaque composed identity. See the interface remarks: it is not a bare message id, and an implementation owes ordinal comparison and no truncation. </param>
	/// <param name="expiry"> Optional expiry time for the deduplication entry. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	Task AddAsync(string messageId, TimeSpan? expiry, CancellationToken cancellationToken);

	/// <summary>
	/// Removes a message from the deduplication store.
	/// </summary>
	/// <param name="messageId"> The opaque composed identity. See the interface remarks: it is not a bare message id, and an implementation owes ordinal comparison and no truncation. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> True if the message was removed; otherwise, false. </returns>
	Task<bool> RemoveAsync(string messageId, CancellationToken cancellationToken);

	/// <summary>
	/// Clears expired entries from the store.
	/// </summary>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> The number of entries removed. </returns>
	Task<int> ClearExpiredAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Checks if a message has been processed and marks it as processed if not.
	/// </summary>
	/// <remarks>
	/// <b>The inbox drain deliberately does NOT use this member, and the reason is a correctness one
	/// rather than an oversight.</b> It marks at CHECK time. A handler that then faults leaves a durable
	/// record asserting the message was handled, while the entry is re-admitted for another attempt — so
	/// the next drain reads the record, treats the delivery as a duplicate, and finalizes it as processed
	/// with the handler never having succeeded. That is the same unrecoverable loss the composed identity
	/// exists to prevent, reached through a different door.
	/// <para>
	/// The drain therefore calls <see cref="ContainsAsync"/> before invoking the handler and
	/// <see cref="AddAsync"/> only after it returns. That pair is not atomic and does not need to be: the
	/// store's lease protocol provides the atomic claim, and it precedes the check. An unused atomic
	/// primitive sitting beside a non-atomic pair reads as a smell, which is why this is written here
	/// rather than left for someone to "fix".
	/// </para>
	/// </remarks>
	/// <param name="messageId"> The opaque composed identity. See the interface remarks: it is not a bare message id, and an implementation owes ordinal comparison and no truncation. </param>
	/// <param name="context"> The deduplication context. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A result indicating whether the message is a duplicate. </returns>
	Task<DeduplicationResult> CheckAndMarkAsync(string messageId, DeduplicationContext context,
		CancellationToken cancellationToken);
}
