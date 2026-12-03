// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Workflows;

/// <summary>
/// A dedup-keyed inbox that admits external signals for a workflow instance without writing the instance's
/// own journal. The running instance is the sole journal writer; it drains admitted signals into its journal
/// at a deterministic replay boundary.
/// </summary>
/// <remarks>
/// <para>
/// This mailbox exists so that no external actor addresses the instance journal directly: a signal enters
/// only here, keyed by <c>(instanceId, signalId)</c>, and the instance decides — deterministically, at its
/// own step ordinals — when and in what order to consume it. Admission is a conditional insert, so
/// redelivering the same <c>signalId</c> is idempotent for as long as the admitting inbox retains the key.
/// </para>
/// <para>
/// <strong>Durability is a property of the implementation, not of this contract.</strong> An implementation
/// backed by process memory loses both admitted signals and their deduplication keys when the process ends:
/// a signal admitted but not yet drained is lost, and a producer's redelivery of the same
/// <c>(instanceId, signalId)</c> after a restart is admitted a second time. The idempotence promised by
/// <see cref="TryEnqueueAsync"/> holds for the lifetime of the inbox instance and no longer. Match the
/// inbox's durability to the journal's: a durable journal paired with an in-process inbox is durable only
/// for the workflow's own decisions, never for the signals that reach it.
/// </para>
/// <para>
/// <strong>The mailbox is tenant-owned.</strong> A signal belongs to the tenant whose workflow instance it
/// addresses, and every implementation composes the tenant into the key it admits and drains on, so one
/// tenant can neither observe nor deduplicate against another tenant's signal. The obligation is declared
/// here rather than only asserted where inboxes happen to be registered, so a host that wires an inbox
/// attesting no tenancy mechanism is refused at start rather than silently dropping a second tenant's
/// signal against the first tenant's deduplication key.
/// </para>
/// </remarks>
[TenantOwned]
public interface IWorkflowSignalInbox
{
	/// <summary>
	/// Admits a signal for an instance if one with the same <paramref name="signalId"/> is not already
	/// present. This is a conditional insert (never an upsert), so redelivery is idempotent.
	/// </summary>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="signalId">The stable, producer-supplied signal identifier used for deduplication.</param>
	/// <param name="signalName">The signal name a workflow body awaits.</param>
	/// <param name="payloadJson">The serialized signal payload, if any.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns><see langword="true"/> if the signal was newly admitted; <see langword="false"/> if a signal
	/// with the same identifier was already present.</returns>
	ValueTask<bool> TryEnqueueAsync(
		string instanceId,
		string signalId,
		string signalName,
		string? payloadJson,
		CancellationToken cancellationToken);

	/// <summary>
	/// Returns the admitted signals for an instance in ascending inbox-sequence (arrival) order.
	/// </summary>
	/// <remarks>
	/// Ordering is the inbox's own monotonic append sequence, never a wall-clock timestamp, so consumption
	/// order is deterministic and reproducible across producers and processes.
	/// </remarks>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The admitted signals in arrival order.</returns>
	ValueTask<IReadOnlyList<WorkflowSignalEntry>> DrainAsync(string instanceId, CancellationToken cancellationToken);

	/// <summary>
	/// Deletes admitted signals for an instance, so the inbox holds only signals not yet consumed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The executor calls this only after the journal records the signal as consumed
	/// (<see cref="SignalReceived"/>), or after the instance's journal is terminal and nothing will drain
	/// its inbox again. Deleting a signal before then can lose it: an episode that crashed before its
	/// <see cref="SignalReceived"/> append would find nothing to consume on resume.
	/// </para>
	/// <para>
	/// Once a signal is deleted, its <c>signalId</c> no longer deduplicates in the inbox; a redelivery is
	/// admitted again. The journal then deduplicates it: a signal id already recorded by a
	/// <see cref="SignalReceived"/> is never consumed a second time, and is deleted at the next drain.
	/// </para>
	/// </remarks>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="signalIds">The signals to delete, or <see langword="null"/> to delete every signal the
	/// instance holds.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The number of signals deleted.</returns>
	ValueTask<int> RemoveAsync(string instanceId, IReadOnlyCollection<string>? signalIds, CancellationToken cancellationToken);
}

/// <summary>
/// A single admitted signal in a workflow instance's signal inbox.
/// </summary>
public sealed record WorkflowSignalEntry
{
	/// <summary>
	/// Gets the inbox's monotonic arrival sequence for this entry.
	/// </summary>
	/// <value>The ascending arrival sequence.</value>
	public long Sequence { get; init; }

	/// <summary>
	/// Gets the stable, producer-supplied signal identifier.
	/// </summary>
	/// <value>The producer-supplied signal identifier.</value>
	public string SignalId { get; init; } = string.Empty;

	/// <summary>
	/// Gets the signal name.
	/// </summary>
	/// <value>The signal name.</value>
	public string SignalName { get; init; } = string.Empty;

	/// <summary>
	/// Gets the serialized signal payload, if any.
	/// </summary>
	/// <value>The serialized signal payload, or <see langword="null"/> when there is none.</value>
	public string? PayloadJson { get; init; }
}
