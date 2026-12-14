// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch;

/// <summary>
/// An optional capability for <see cref="IInboxStore"/> implementations that support a self-expiring
/// <b>lease</b> idempotency protocol: acquire a lease that expires on its own, hold it across handler
/// execution, then finalize under the term the acquisition returned.
/// </summary>
/// <remarks>
/// <para>
/// This is the self-governing counterpart to <see cref="IClaimableInboxStore"/>, whose claim never
/// auto-expires and whose TTL the caller governs. The two protocols are separate interfaces because a
/// store supports one, the other, both, or neither — and a caller must be able to tell which it holds
/// before it calls. Admission and expired-lease reclaim collapse into a <b>single</b> atomic
/// compare-and-set, making both the double-admission race and the permanently-stuck claim
/// inexpressible.
/// </para>
/// <para>
/// <b>A claim is a term.</b> Acquisition returns a <see cref="LeaseToken"/>, and the failure write carries
/// it as a predicate the store enforces inside its own atomic step. Completion does not: the processed
/// mark is recorded by whoever finishes (see <see cref="CompleteAsync"/>). A caller whose lease has
/// lapsed therefore cannot fail the record of the caller that replaced it: it presents the
/// term of the lease it lost, which matches no row. This is why the protocol does not rely on a status
/// predicate — at the instant of the bad write the entry is legitimately
/// <see cref="InboxStatus.Processing"/>, its successor's, so status protects the terminal <i>state</i>
/// and never the <i>term</i>.
/// </para>
/// <para>
/// <b>Every fenced operation returns a <see cref="bool"/>, never <see langword="void"/>.</b> A write
/// rejected for a stale term must be distinguishable from one that took effect; a silent no-op would
/// leave a caller believing it finalized a message it had already lost.
/// </para>
/// <para>
/// Admission and ownership comparisons are atomic. Lease timing is provider-specific: providers use
/// database/server time where supported, the in-memory store uses its TimeProvider, and DynamoDB uses
/// application UTC timestamps and depends on synchronized application clocks for the intended duration.
/// This interface does not promise clock-skew-independent timing across every provider. Failure checks
/// the current ownership term rather than requiring its deadline to remain in the future.
/// </para>
/// <para>
/// An explicit <see cref="IInboxStoreCapabilities.SupportsLeasedClaim"/> report overrides interface
/// presence. When that report is false, callers must not invoke this protocol, including through a
/// decorator that implements the interface to forward it conditionally.
/// </para>
/// <para>
/// <b>Ownership identity is separate from expiry.</b> Every successful acquisition must use a fresh
/// term, including readmission after failure and entry deletion/recreation. Two such acquisitions can
/// have equal deadlines, so an expiry timestamp alone does not establish this property. Providers may
/// use a non-reused sequence or an independent random identity; the latter relies on the uniqueness
/// assumption of its identity generator. Terms must remain opaque to callers.
/// Coordinated upgrades must stop old writers whose failure predicates use the former deadline-only
/// identity before new writers grant independent terms; mixed old/new writers do not establish this guarantee.
/// </para>
/// <para>
/// Only <see cref="InboxStatus.Processed"/> is terminal. A handler failure leaves the entry
/// <see cref="InboxStatus.Failed"/> and clears the lease term — a failed entry has no holder — so a
/// redelivery re-admits it for retry and a failure never silently drops the message.
/// </para>
/// </remarks>
public interface ILeasedInboxStore
{
	/// <summary>Atomically admits unfinished background recovery without a failure-count ceiling.</summary>
	/// <remarks>
	/// Require an existing Failed entry or an expired Processing lease, a None recovery disposition,
	/// a null LastAttemptAt or one strictly before the supplied floor, and any supported retry schedule
	/// to be due. Missing legacy dispositions mean None. Never insert a missing entry or admit Received,
	/// Processed, live leases or Processing without a recorded lease. Return ownership and the current
	/// failure count from the same atomic operation; do not increment or replace message content.
	/// Provider timestamp-resolution qualifications on retry admission also apply here. Existing ordinary
	/// and max-filtered retry admission retain their predicates and clear the disposition when successful.
	/// </remarks>
	/// <param name="messageId">Stored message identity.</param>
	/// <param name="handlerType">Stored handler identity.</param>
	/// <param name="leaseDuration">Positive lease duration.</param>
	/// <param name="lastAttemptBefore">Exclusive last-attempt bound.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The atomic ownership/count receipt, or null when the entry is missing or ineligible.</returns>
	/// <exception cref="ArgumentException">An identity is empty.</exception>
	/// <exception cref="ArgumentOutOfRangeException">The duration is not positive.</exception>
	ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(
		string messageId, string handlerType, TimeSpan leaseDuration,
		DateTimeOffset lastAttemptBefore, CancellationToken cancellationToken);

	/// <summary>Records an acknowledged recovery outcome for the current ownership and failure-count receipt.</summary>
	/// <remarks>
	/// Atomically require Processing, the receipt's ownership term and failure count, and a None recovery
	/// disposition. Return false without mutation on mismatch. An expired but unreplaced holder may settle.
	/// On success set Failed, the disposition and error, and clear ownership and the retry schedule.
	/// Increment the count once with overflow checking and update LastAttemptAt only when recordFailure is
	/// true; otherwise preserve both. Preserve identity, tenant, payload, metadata and reception time.
	/// Invoke only after the selected queue acknowledges enqueue or after an explicit discard decision;
	/// acknowledgement is governed by that queue's retention contract. Unknown acknowledgement leaves the
	/// entry unsettled and replayable. A later false result does not disambiguate a previous storage error.
	/// Successful completion remains unfenced and dominant. Ordinary successful admission, MarkProcessing
	/// and MarkFailed clear any earlier recovery disposition; there is no new TTL or cleanup policy.
	/// </remarks>
	/// <param name="messageId">Stored message identity.</param>
	/// <param name="handlerType">Stored handler identity.</param>
	/// <param name="lease">Unchanged atomic admission receipt.</param>
	/// <param name="disposition">DeadLetterAcknowledged or Discarded; None and undefined values are rejected.</param>
	/// <param name="recordFailure">Whether this outcome also records one just-failed handler invocation.</param>
	/// <param name="errorMessage">Non-null outcome description.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>True when applied; false without mutation when state, ownership or count differs.</returns>
	/// <exception cref="ArgumentException">An identity is empty.</exception>
	/// <exception cref="ArgumentNullException">The outcome description is null.</exception>
	/// <exception cref="ArgumentOutOfRangeException">The receipt count is negative, the disposition is invalid, or recording a failure would overflow.</exception>
	ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken);

	/// <summary>
	/// Atomically acquires a self-expiring lease on a message for a specific handler, returning the
	/// ownership term to present on finalization.
	/// </summary>
	/// <remarks>
	/// Succeeds when no entry exists, the entry is <see cref="InboxStatus.Received"/>, the entry is
	/// <see cref="InboxStatus.Failed"/> (re-admitted for retry), or the entry is
	/// <see cref="InboxStatus.Processing"/> with an expired lease (reclaiming a dead processor's stuck
	/// claim). A terminal <see cref="InboxStatus.Processed"/> entry is never reclaimed.
	/// </remarks>
	/// <param name="messageId">The unique identifier of the message.</param>
	/// <param name="handlerType">The fully qualified type name of the handler processing the message.</param>
	/// <param name="leaseDuration">How long the lease is held before another processor may reclaim it.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// The <see cref="LeaseToken"/> identifying this holder when the caller acquired the lease, reclaimed
	/// an expired one, or re-admitted a previously <see cref="InboxStatus.Failed"/> entry for retry (it is
	/// now the sole processor); <see langword="null"/> if a live lease is held elsewhere, or the entry is
	/// terminal <see cref="InboxStatus.Processed"/>.
	/// </returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="messageId"/> or <paramref name="handlerType"/> is null or empty.</exception>
	ValueTask<LeaseToken?> TryAcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		CancellationToken cancellationToken);

	/// <summary>
	/// Finalizes a leased message as terminal <see cref="InboxStatus.Processed"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Not fenced by <paramref name="lease"/>: the handler's effects happened whoever holds the lease now, so
	/// the processed mark is recorded by whoever finishes, including a caller whose lease lapsed and was
	/// reclaimed, and it is never undone. <em>This</em> write clears the lease term, so a successor's later
	/// <see cref="FailAsync"/> matches nothing on a row completed through here.
	/// </para>
	/// <para>
	/// <b>A Processed row is NOT guaranteed to be free of a lease term, and a fenced write must check the
	/// status as well as the term.</b> The clearing above is a property of this method, not of the Processed
	/// state: <c>IInboxStore.MarkProcessedAsync</c> also produces a Processed row and does not touch the
	/// term, on any provider — so a row marked through the claim path keeps whatever term it carried. The
	/// combination (Processed, live term) is therefore reachable, and a fenced write that trusted the term
	/// alone would act on an already-terminal row.
	/// </para>
	/// <para>
	/// So a fenced write must check the status as well as the term, and must not treat that check as
	/// redundant: it is the load-bearing half. It is what refuses a lapsed holder's failure write against a
	/// row that is already terminal, in the case where the term happens to match. A provider that fenced on
	/// the term alone would admit that write; every in-box provider checks both.
	/// </para>
	/// <para>
	/// The stricter form is better and is what the document stores do. A <em>negative</em> check
	/// (<c>Status != Processed</c>) admits every other non-holder state; a <em>positive</em> one
	/// (<c>Status == Processing</c>) admits only a row actually being worked, so it needs no amendment when
	/// a new status is added. An implementor writing a tenth provider should fence on
	/// <c>Status == Processing AND term == mine</c>.
	/// </para>
	/// </remarks>
	/// <param name="messageId">The unique identifier of the message.</param>
	/// <param name="handlerType">The fully qualified type name of the handler processing the message.</param>
	/// <param name="lease">The term returned by <see cref="TryAcquireLeaseAsync"/>.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// <see langword="true"/> if the entry is now <see cref="InboxStatus.Processed"/>, whether by this call or
	/// an earlier one; <see langword="false"/> if no entry exists.
	/// </returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="messageId"/> or <paramref name="handlerType"/> is null or empty.</exception>
	ValueTask<bool> CompleteAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		CancellationToken cancellationToken);

	/// <summary>
	/// Records a handler failure against a leased message, leaving it <see cref="InboxStatus.Failed"/> and
	/// re-admittable, but only while <paramref name="lease"/> is still the entry's current term.
	/// </summary>
	/// <remarks>
	/// Clears the entry's lease term on success: a failed entry has no holder, so it must not continue to
	/// carry one that a later comparison could match.
	/// </remarks>
	/// <param name="messageId">The unique identifier of the message.</param>
	/// <param name="handlerType">The fully qualified type name of the handler processing the message.</param>
	/// <param name="lease">The term returned by <see cref="TryAcquireLeaseAsync"/>.</param>
	/// <param name="errorMessage">A description of the handler failure.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// <see langword="true"/> if the caller still held the lease and the failure was recorded;
	/// <see langword="false"/> if the lease had lapsed and been reclaimed, or the entry no longer exists.
	/// </returns>
	/// <exception cref="ArgumentException">Thrown when <paramref name="messageId"/> or <paramref name="handlerType"/> is null or empty.</exception>
	ValueTask<bool> FailAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		CancellationToken cancellationToken);

	/// <summary>
	/// Atomically admits an existing retryable entry and returns its ownership and current failure count.
	/// </summary>
	/// <remarks>
	/// In the same atomic operation that grants ownership, require an existing Failed entry or an
	/// expired Processing lease, a retry count below <paramref name="maxAttempts"/>, and a LastAttemptAt
	/// value that is null or strictly earlier than <paramref name="lastAttemptBefore"/>. A provider that
	/// persists a per-entry retry schedule must also require that schedule to be due. This operation
	/// never inserts a missing entry or admits a Received/Processed entry. It does not increment the
	/// failure count or change message content. A separate read after acquisition cannot implement this
	/// contract: the returned count must be observed by the successful atomic admission itself.
	/// A provider may conservatively defer admission by its documented timestamp resolution, but may
	/// never admit before the supplied floor. For MongoDB's BSON date comparison this deferral is less
	/// than one millisecond as the caller's cutoff advances; callers must not require 100-nanosecond precision.
	/// </remarks>
	/// <param name="messageId">The stored message identifier.</param>
	/// <param name="handlerType">The stored handler identity.</param>
	/// <param name="leaseDuration">A positive lease duration.</param>
	/// <param name="maxAttempts">The positive, exclusive ceiling on the stored failure count.</param>
	/// <param name="lastAttemptBefore">The exclusive upper bound on the last recorded attempt time.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>The atomic admission receipt, or null when the current entry is ineligible or missing.</returns>
	/// <exception cref="ArgumentException">A message or handler identity is empty.</exception>
	/// <exception cref="ArgumentOutOfRangeException">The duration or attempt ceiling is not positive.</exception>
	ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken);

	/// <summary>
	/// Records one failure for the current retry admission, including its supported retry schedule.
	/// </summary>
	/// <remarks>
	/// Atomically require Processing status, the current ownership term and a stored count equal to
	/// <see cref="InboxRetryLease.RetryCount"/>. Then increment once, record the error and attempt time,
	/// apply the supported schedule and clear active ownership. Preserve message identity, tenant,
	/// payload, metadata and reception time. An expired but unreplaced holder may still settle.
	/// A null schedule clears an existing schedule on a scheduling provider; a provider without durable
	/// scheduling must reject a non-null schedule before mutation. After an ambiguous storage exception,
	/// a later false response does not prove that the first failure write never committed.
	/// </remarks>
	/// <param name="messageId">The stored message identifier.</param>
	/// <param name="handlerType">The stored handler identity.</param>
	/// <param name="lease">The unchanged receipt returned by retry admission.</param>
	/// <param name="errorMessage">The recorded failure description.</param>
	/// <param name="nextAttemptAt">The next eligible time, or null for no persisted schedule.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>True when applied; false without mutation when state, ownership or count no longer matches.</returns>
	/// <exception cref="ArgumentException">A message or handler identity is empty.</exception>
	/// <exception cref="ArgumentNullException">The error message is null.</exception>
	/// <exception cref="NotSupportedException">A non-null schedule is supplied to a provider without durable scheduling.</exception>
	ValueTask<bool> FailRetryAsync(
		string messageId,
		string handlerType,
		InboxRetryLease lease,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken);
}
