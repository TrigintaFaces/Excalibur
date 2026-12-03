// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// The durable schedule of workflow instances: which instances are unfinished, when each is next due, and
/// which worker holds the lease on it.
/// </summary>
/// <remarks>
/// <para>
/// The journal is the single source of truth for what an instance has done; this index only says when to
/// run it next. Every write is a conditional write the store performs against its own clock: a claim
/// increments the fencing token and takes the lease, and renew and release succeed only for the
/// (owner, token) pair that holds it. No caller ever supplies a token.
/// </para>
/// <para>
/// <see cref="WakeAsync"/> increments the entry's wake sequence and makes it due now, also while it is
/// leased. A release writes the caller's next wake time only when the wake sequence still equals the one
/// read at claim; otherwise it writes "due now", so a signal admitted during an episode is never lost to
/// that episode's release.
/// </para>
/// <para>
/// A <see cref="WorkflowIndexStatus.Suspended"/> entry is never claimed: a wake records its wake sequence but
/// leaves it suspended, and only <see cref="ResumeAsync"/> makes it active again.
/// </para>
/// <para>
/// An implementation must compare against the store's clock inside each conditional write. A store that
/// cannot do so cannot implement this contract.
/// </para>
/// </remarks>
public interface IWorkflowInstanceIndex
{
	/// <summary>
	/// Inserts an entry for a new instance, due now, leased to <paramref name="owner"/> with fencing token 1.
	/// </summary>
	/// <param name="key">The tenant-qualified instance key.</param>
	/// <param name="workflowName">The registered workflow name.</param>
	/// <param name="owner">The claiming worker's identity.</param>
	/// <param name="lease">The lease period.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The claim, or <see langword="null"/> when an entry for the key already exists.</returns>
	ValueTask<WorkflowIndexClaim?> CreateAndClaimAsync(
		WorkflowIndexKey key,
		string workflowName,
		string owner,
		TimeSpan lease,
		CancellationToken cancellationToken);

	/// <summary>
	/// Claims up to <paramref name="max"/> active entries that are due and unleased (or whose lease has
	/// expired), incrementing each entry's fencing token.
	/// </summary>
	/// <param name="owner">The claiming worker's identity.</param>
	/// <param name="max">The number of free episode slots the caller has.</param>
	/// <param name="lease">The lease period.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The claims taken, earliest due first.</returns>
	ValueTask<IReadOnlyList<WorkflowIndexClaim>> ClaimDueAsync(
		string owner,
		int max,
		TimeSpan lease,
		CancellationToken cancellationToken);

	/// <summary>Extends the lease of a claim that is still held.</summary>
	/// <param name="claim">The claim to renew.</param>
	/// <param name="lease">The new lease period, from the store's now.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns><see langword="true"/> when the claim was still held and was renewed.</returns>
	ValueTask<bool> RenewAsync(WorkflowIndexClaim claim, TimeSpan lease, CancellationToken cancellationToken);

	/// <summary>Releases a claim that is still held, recording the instance's status and next wake time.</summary>
	/// <param name="claim">The claim to release.</param>
	/// <param name="next">The status and next wake time to record.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns><see langword="true"/> when the claim was still held and was released.</returns>
	ValueTask<bool> ReleaseAsync(WorkflowIndexClaim claim, WorkflowIndexRelease next, CancellationToken cancellationToken);

	/// <summary>
	/// Makes an entry due now and increments its wake sequence. It does not change the entry's status, so a
	/// <see cref="WorkflowIndexStatus.Suspended"/> entry stays unclaimable. A missing entry is left missing.
	/// </summary>
	/// <param name="key">The tenant-qualified instance key.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>A task that completes when the wake is recorded.</returns>
	ValueTask WakeAsync(WorkflowIndexKey key, CancellationToken cancellationToken);

	/// <summary>
	/// A wake that also returns a <see cref="WorkflowIndexStatus.Suspended"/> entry to
	/// <see cref="WorkflowIndexStatus.Active"/>: the entry is due now and its wake sequence increments. On an
	/// active entry it is exactly <see cref="WakeAsync"/>. A missing entry is left missing.
	/// </summary>
	/// <param name="key">The tenant-qualified instance key.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>A task that completes when the resumption is recorded.</returns>
	ValueTask ResumeAsync(WorkflowIndexKey key, CancellationToken cancellationToken);
}

/// <summary>The tenant-qualified identity of a workflow instance in the index.</summary>
/// <param name="TenantId">The tenant partition the instance belongs to.</param>
/// <param name="InstanceId">The workflow instance identifier.</param>
public readonly record struct WorkflowIndexKey(string TenantId, string InstanceId);

/// <summary>A lease on one index entry, as granted by the store.</summary>
/// <param name="Key">The instance key.</param>
/// <param name="WorkflowName">The registered workflow name.</param>
/// <param name="Owner">The worker holding the lease.</param>
/// <param name="FencingToken">The store-assigned fencing token; strictly greater than every earlier claim's.</param>
/// <param name="WakeSeqAtClaim">The entry's wake sequence when it was claimed.</param>
/// <param name="StoreNow">The store's clock when the claim was taken.</param>
public sealed record WorkflowIndexClaim(
	WorkflowIndexKey Key,
	string WorkflowName,
	string Owner,
	long FencingToken,
	long WakeSeqAtClaim,
	DateTimeOffset StoreNow);

/// <summary>The status and next wake time a release records.</summary>
/// <param name="Status">The instance's index status.</param>
/// <param name="NextWakeAt">When the instance is next due, or <see langword="null"/> when only a wake can make it due.</param>
public readonly record struct WorkflowIndexRelease(WorkflowIndexStatus Status, DateTimeOffset? NextWakeAt)
{
	/// <summary>Gets how the instance ended, recorded with a terminal release for visibility.</summary>
	/// <value>The terminal status, or <see langword="null"/> for an active release.</value>
	public WorkflowStatus? Outcome { get; init; }
}

/// <summary>The status of an index entry.</summary>
public enum WorkflowIndexStatus
{
	/// <summary>The instance is unfinished and may be claimed when due.</summary>
	Active,

	/// <summary>The instance's journal is terminal; the entry is never claimed again.</summary>
	Terminal,

	/// <summary>
	/// The instance is suspended; the entry is never claimed until <see cref="IWorkflowInstanceIndex.ResumeAsync"/>
	/// returns it to <see cref="Active"/>. A release with this status that a wake overtook records
	/// <see cref="Active"/>, due now, instead.
	/// </summary>
	Suspended,
}
