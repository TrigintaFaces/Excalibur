// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch;

/// <summary>
/// Provides administrative and query operations for inbox store management.
/// </summary>
/// <remarks>
/// <para>
/// These operations are used by background services, health checks, retry processors,
/// and administrative tooling. They are NOT needed for normal inbox message flow
/// (create, check, mark processed/failed).
/// </para>
/// <para>
/// This follows the same ISP pattern as <see cref="IOutboxStoreAdmin"/> for the base
/// <see cref="IOutboxStore"/>. Implementations should register this sub-interface
/// separately in DI so consumers can resolve it independently.
/// </para>
/// <para>
/// <strong>Interface split:</strong>
/// <list type="bullet">
/// <item><see cref="IInboxStore"/> -- Core: create, check, mark processed/failed, get entry (6 methods, hot path)</item>
/// <item><see cref="IInboxStoreAdmin"/> -- Admin: bulk queries, statistics, cleanup and recovery outcomes (7 methods, operational)</item>
/// </list>
/// </para>
/// </remarks>
public interface IInboxStoreAdmin
{
	/// <summary>Finds unfinished background recovery work across every tenant, without a failure-count ceiling.</summary>
	/// <remarks>
	/// Returns existing Failed entries and, on leased stores, Processing entries with an expired recorded
	/// lease, whose recovery disposition is None. Missing legacy dispositions mean None. Received,
	/// Processed, live leases and Processing entries without a lease are excluded. Honor any supported
	/// persisted retry schedule and the exclusive last-attempt floor; a null LastAttemptAt passes that
	/// floor. This read takes no ownership;
	/// leased callers must use <see cref="ILeasedInboxStore.TryAcquireRecoveryLeaseAsync"/> before acting.
	/// Re-establish each returned entry's own tenant before mutation. Existing max-filtered inventory
	/// retains its separate semantics and does not apply the recovery-disposition filter.
	/// </remarks>
	/// <param name="olderThan">Exclusive last-attempt bound, or null for no additional age filter.</param>
	/// <param name="batchSize">Positive maximum number of returned entries.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Unfinished recovery candidates, across all tenants.</returns>
	ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
		DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken);

	/// <summary>Records an acknowledged recovery outcome under exclusive caller-controlled entry access.</summary>
	/// <remarks>
	/// The caller must exclude every competing operation on this entry's entire lifecycle, including
	/// inbound admission, administration and deletion/recreation. One background processor alone does
	/// not satisfy this precondition. Leased callers must use the ownership-fenced overload instead.
	/// Atomically require an existing Failed or Processing entry, the expected failure count, and a None
	/// recovery disposition. Otherwise return false without mutation. On success set Failed, the supplied
	/// disposition and error, and clear ownership and the retry schedule. When recordFailure is true,
	/// increment the count once with overflow checking and update LastAttemptAt using the provider clock;
	/// otherwise preserve both. Preserve payload, metadata, identity, tenant and reception time.
	/// The caller records an outcome only after acknowledgement or an explicit discard decision. An
	/// acknowledgement promises the selected queue's retention contract, not universal durable custody.
	/// A false result after an ambiguous exception does not establish whether the earlier write committed.
	/// This introduces no new retention or cleanup policy. Ordinary successful admission, MarkProcessing,
	/// MarkFailed and successful completion clear the disposition as part of their atomic transition.
	/// </remarks>
	/// <param name="tenant">The entry's explicit tenant partition.</param>
	/// <param name="messageId">Stored message identity.</param>
	/// <param name="handlerType">Stored handler identity.</param>
	/// <param name="expectedRetryCount">Nonnegative failure count observed by the exclusive caller.</param>
	/// <param name="disposition">DeadLetterAcknowledged or Discarded; None and undefined values are rejected.</param>
	/// <param name="recordFailure">Whether this outcome also records one just-failed handler invocation.</param>
	/// <param name="errorMessage">Non-null outcome description.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>True when applied; false without mutation when the current entry does not match.</returns>
	/// <exception cref="ArgumentException">An identity is empty.</exception>
	/// <exception cref="ArgumentNullException">The outcome description is null.</exception>
	/// <exception cref="ArgumentOutOfRangeException">The count is negative, the disposition is invalid, or recording a failure would overflow.</exception>
	ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken);

	/// <summary>
	/// Retrieves message entries eligible for retry, across <b>every</b> tenant.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Scope: estate-wide.</b> The status, retry-count and age filters below are the only predicates
	/// applied; no tenant term is applied and none can be. This is the retry sweeper's read, and the sweeper
	/// runs on a background loop with no ambient tenant to scope it by — a tenant-confined variant could only
	/// drain the one partition that happened to be current, leaving every other tenant's failed entries to
	/// accumulate unattended.
	/// </para>
	/// <para>
	/// <b>This read takes no ownership term.</b> It is a plain query: it writes nothing, and two callers
	/// issuing it concurrently receive the same entries. It therefore does not, and cannot, prevent two
	/// processors from dispatching the same entry. A caller that needs that exclusion must take it itself,
	/// through <see cref="ILeasedInboxStore.TryAcquireLeaseAsync"/> on a store that offers it.
	/// </para>
	/// <para>
	/// <b>Which statuses are eligible depends on whether the store declares the lease protocol, and this
	/// is a required behaviour, not an implementation liberty.</b> A store that implements
	/// <see cref="ILeasedInboxStore"/> MUST return, in addition to <see cref="InboxStatus.Failed"/>
	/// entries, any <see cref="InboxStatus.Processing"/> entry whose lease has <b>expired</b> — compared
	/// against the store's own clock, as everywhere else in the lease protocol. A store that does not
	/// implement the lease protocol returns <see cref="InboxStatus.Failed"/> entries only.
	/// </para>
	/// <para>
	/// The expired-lease arm is what keeps the two properties from trading against each other. A leasing
	/// caller moves an entry to <see cref="InboxStatus.Processing"/> before invoking its handler; if that
	/// caller then dies, a read admitting only <see cref="InboxStatus.Failed"/> would never select the
	/// entry again, and it would be reachable solely by a redelivery that a message already consumed off
	/// the transport never receives. Omitting this arm therefore converts a bounded duplicate dispatch into
	/// permanent silent loss, which is the worse failure of the two.
	/// </para>
	/// <para>
	/// An entry that is <see cref="InboxStatus.Processing"/> with <b>no</b> lease recorded was claimed
	/// through the term-less claim protocol, which is held until its own caller finalizes or releases it.
	/// Absent is "no expiry", never "expired": such an entry MUST NOT be returned.
	/// </para>
	/// <para>
	/// The name is the safety control. The returned entries span partitions, so a caller must re-establish
	/// each entry's own tenant from <see cref="InboxEntry.TenantId"/> before acting on it, rather than
	/// processing the batch under whatever scope happened to be ambient at the call site.
	/// </para>
	/// </remarks>
	/// <param name="maxRetries">Maximum number of retry attempts to consider.</param>
	/// <param name="olderThan">Only return entries older than this timestamp.</param>
	/// <param name="batchSize">Maximum number of entries to return.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>Collection of failed inbox entries eligible for retry, from every tenant.</returns>
	ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken);

	/// <summary>
	/// Marks an existing inbox entry in <paramref name="tenant"/> as failed/retryable, setting its retry count
	/// <strong>exactly</strong> to <paramref name="retryCount"/> without auto-incrementing, and reports which of
	/// the three possible things actually happened.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is a retry-processor operation for the transient-failure case: a short-circuit (e.g. an open
	/// circuit breaker) is not a delivery attempt, so it must leave the message re-admittable for retry
	/// <em>without</em> consuming an attempt. Unlike the core
	/// <see cref="IInboxStore.MarkFailedAsync(string, string, string, CancellationToken)"/> (which increments
	/// the retry count), this overload sets the count exactly — symmetric with
	/// <see cref="IOutboxStore.MarkFailedAsync(string, string, int, CancellationToken)"/>.
	/// </para>
	/// <para>
	/// <b>Scope: exactly one tenant, and the caller names it.</b> Like recovery disposition recording,
	/// this mutation takes an explicit tenant parameter. Estate-wide readers announce their breadth
	/// by being called "AllTenants"; this one
	/// announces its narrowness by making the caller construct the partition it means. There is no inhabitant
	/// of <see cref="KeyedTenantPartition"/> that means "whatever tenant happens to be ambient", so a caller
	/// cannot reach a partition it did not choose — which is what an operator listing failed entries
	/// estate-wide and then marking one needs, because the two calls would otherwise address different
	/// populations with nothing in either signature to say so. Take the partition from the entry's own
	/// <see cref="InboxEntry.TenantId"/> via <see cref="KeyedTenantPartition.FromStoredValue(string?)"/>,
	/// never from whatever scope happened to be current at the call site.
	/// </para>
	/// <para>
	/// <b>The store decides the outcome inside the statement that performs the write, and reports it rather
	/// than throwing.</b> All three results are ordinary returns: an absent entry is
	/// <see cref="InboxMarkFailedOutcome.EntryNotFound"/>, not an exception, because this call is issued from
	/// inside a drain's failure handling where an exception abandons every other entry the caller still holds.
	/// A store must not classify by reading the entry back after the write — that reads a value from outside
	/// the window it claims to describe, and is wrong exactly when a concurrent finalize makes the refusal
	/// real.
	/// </para>
	/// <para>
	/// No insert or upsert is performed: this is a retry-only path over already-persisted entries.
	/// </para>
	/// </remarks>
	/// <param name="tenant">
	/// The tenant partition the entry lives in. Required; there is no ambient fallback.
	/// </param>
	/// <param name="messageId">The unique identifier of the message that failed.</param>
	/// <param name="handlerType">The handler type the entry is keyed to.</param>
	/// <param name="errorMessage">The error description to record.</param>
	/// <param name="retryCount">The retry count to set on the entry, exactly (not incremented).</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// <see cref="InboxMarkFailedOutcome.Applied"/> when the entry was mutated;
	/// <see cref="InboxMarkFailedOutcome.EntryNotFound"/> when no such entry exists in
	/// <paramref name="tenant"/>; <see cref="InboxMarkFailedOutcome.AlreadyProcessed"/> when the entry is
	/// present but terminal and the transition was refused.
	/// </returns>
	/// <exception cref="ArgumentNullException"><paramref name="tenant"/> is <see langword="null"/>.</exception>
	ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken);

	/// <summary>
	/// Retrieves every inbox entry, across <b>every</b> tenant, for testing and diagnostics.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Scope: estate-wide, and the widest disclosure on this interface.</b> No predicate of any kind is
	/// applied — the read returns the whole store, and each <see cref="InboxEntry"/> carries its payload and
	/// metadata. It observes all partitions and modifies none.
	/// </para>
	/// <para>
	/// The name is the safety control. "GetAll" alone was ambiguous — it read as either "all of this tenant's
	/// entries" or "all entries everywhere" — so the scope is now stated in the name and cannot be reached by
	/// a caller who meant one tenant.
	/// </para>
	/// <para>
	/// An inbox store reads no ambient tenant context, so it cannot honor a tenant it never sees. Should a
	/// tenant-scoped enumeration ever be required, it arrives as an explicit parameter on a distinct
	/// operation — never by inferring a scope from ambient state.
	/// </para>
	/// </remarks>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>Collection of all inbox entries, across all tenants.</returns>
	ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Gets statistics about inbox entries, across <b>every</b> tenant.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Scope: estate-wide.</b> The counters describe the whole store: no tenant discriminator is applied,
	/// and <see cref="InboxStatistics"/> carries no tenant field, so a confined result could not say which
	/// partition it described even if one were produced. It observes all partitions and modifies none.
	/// </para>
	/// <para>
	/// The name is the safety control: estate-wide counters are reachable only by writing "AllTenants" at the
	/// call site. Aggregate counts disclose no message identifiers, payloads, or tenant names — only totals —
	/// so this is a weaker disclosure than <see cref="GetAllTenantsEntriesAsync"/>, which returns whole entries.
	/// </para>
	/// <para>
	/// An inbox store reads no ambient tenant context, so it cannot honor a tenant it never sees. Should
	/// per-tenant counters ever be required, they arrive as an explicit parameter on a distinct operation —
	/// never by inferring a scope from ambient state.
	/// </para>
	/// </remarks>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>Statistics including counts of entries by status, across all tenants.</returns>
	ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Removes processed entries older than the specified timestamp across <b>every</b> tenant.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Scope: estate-wide, and destructive.</b> This is a retention sweep that matches rows by status and
	/// age, not by tenant, so it deletes the qualifying entries of every tenant in the store. It observes and
	/// modifies all partitions.
	/// </para>
	/// <para>
	/// The name is the safety control. An unbounded delete is reachable only by writing "AllTenants" at the
	/// call site — never by omitting a scope, and never by passing a value that happens to mean "everything".
	/// A reviewer reading the call site sees the blast radius without tracing where a scope came from.
	/// </para>
	/// <para>
	/// An inbox store reads no ambient tenant context, so it cannot honor a tenant it never sees. Should
	/// tenant-scoped retention ever be required, it arrives as an explicit parameter on a distinct operation —
	/// never by inferring a scope from ambient state.
	/// </para>
	/// </remarks>
	/// <param name="olderThan">Remove entries processed before this timestamp.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>The number of entries removed, across all tenants.</returns>
	ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken);
}
