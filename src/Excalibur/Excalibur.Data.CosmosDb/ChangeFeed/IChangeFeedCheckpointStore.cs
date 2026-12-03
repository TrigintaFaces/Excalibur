// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Subscriptions;

namespace Excalibur.Data.CosmosDb;

/// <summary>
/// Persists Cosmos DB change-feed continuation tokens so a subscription resumes from where it left
/// off after a process restart, instead of replaying from the beginning of the feed.
/// </summary>
/// <remarks>
/// <para>
/// The pull-model change-feed subscriptions track their continuation token in memory; on restart that
/// progress is lost and the feed is re-read from the configured start position (or the beginning),
/// reprocessing already-handled changes. A durable checkpoint store closes that gap.
/// </para>
/// <para>
/// The default registration (<see cref="InMemoryChangeFeedCheckpointStore"/>) is process-local and
/// therefore preserves the existing non-durable behavior; register a durable implementation (e.g. a
/// Cosmos-container-backed store) to survive restarts. Implementations MUST be safe for concurrent use,
/// including by several processes sharing one subscription identifier.
/// </para>
/// <para>
/// No conformance kit ships for this contract. An implementer must test it themselves, and in particular
/// the concurrent case: of several simultaneous <see cref="AdvanceAsync"/> calls stating the same expected
/// token, exactly one may be accepted. A store that reads, compares and then writes passes every
/// single-caller test and fails that one.
/// </para>
/// </remarks>
public interface IChangeFeedCheckpointStore
{
    /// <summary>
    /// Loads the last accepted continuation token for the given subscription, or
    /// <see langword="null"/> if none has been checkpointed yet.
    /// </summary>
    /// <param name="subscriptionId">A stable identifier for the subscription (lease/processor name).</param>
    /// <param name="cancellationToken">A token to observe while waiting for the load to complete.</param>
    /// <returns>
    /// Exactly the token last accepted by <see cref="AdvanceAsync"/> for this identifier, or
    /// <see langword="null"/> when nothing is stored.
    /// </returns>
    /// <remarks>
    /// The token is returned as it was accepted: no trimming, truncation, case change or other
    /// normalisation. Tokens are opaque and compared ordinally, so a store that returns anything other
    /// than the accepted characters makes the caller's next <see cref="AdvanceAsync"/> stale. "Nothing
    /// stored" is <see langword="null"/> and never an empty string. Subscription identifiers are
    /// independent and compared ordinally.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="subscriptionId"/> is null or empty.</exception>
    Task<string?> LoadAsync(string subscriptionId, CancellationToken cancellationToken);

    /// <summary>
    /// Advances the persisted continuation token for the given subscription, but only while the store
    /// still holds the token the caller last observed.
    /// </summary>
    /// <param name="subscriptionId">A stable identifier for the subscription (lease/processor name).</param>
    /// <param name="expectedContinuationToken">
    /// The token the caller believes is stored now: the one it last loaded or last successfully advanced
    /// to. <see langword="null"/> when the caller believes no checkpoint has been stored yet. An empty
    /// string is rejected: it is neither a token nor "nothing stored".
    /// </param>
    /// <param name="newContinuationToken">The non-empty continuation token to persist.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the advance to complete.</param>
    /// <returns>
    /// <see cref="CheckpointAdvanceOutcome.Advanced"/> when the stored token matched
    /// <paramref name="expectedContinuationToken"/> and <paramref name="newContinuationToken"/> was
    /// persisted, or <see cref="CheckpointAdvanceOutcome.Superseded"/> when it did not match, in which
    /// case NOTHING was written.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This is a compare-and-set rather than a write. A blind write lets a second instance of the same
    /// subscription, or one that paused and resumed, replace a newer token with the one it read earlier;
    /// the checkpoint then moves backwards and every change between the two tokens is delivered again on
    /// the next restart. Continuation tokens are opaque and carry no order a store could compare, so the
    /// only available protection is to refuse a writer whose view of the stored token is stale.
    /// </para>
    /// <para>
    /// The comparison has exactly these cases. Expected <see langword="null"/> and nothing stored: accepted.
    /// Expected <see langword="null"/> and a token stored: superseded. Expected a token and nothing
    /// stored: superseded, and nothing is created. Expected a token and a different token stored,
    /// including one that differs only in case: superseded. Expected equal to the stored token: accepted,
    /// including when <paramref name="newContinuationToken"/> equals it, in which case the stored value
    /// does not change.
    /// </para>
    /// <para>
    /// Implementations MUST make the comparison and the write one atomic step against the durable store
    /// (a conditional write, or a write conditioned on the version of the record that was compared), and
    /// MUST compare tokens ordinally. An implementation that reads, compares and then writes
    /// unconditionally satisfies this signature while losing the property.
    /// </para>
    /// <para>
    /// A caller receiving <see cref="CheckpointAdvanceOutcome.Superseded"/> must stop treating the feed as
    /// its own and must not retry the same write: another writer has moved the checkpoint, and the caller
    /// has to load the stored token again before it continues. The outcome is not a lease and does not
    /// prove that the other writer is still running.
    /// </para>
    /// <para>
    /// Cancellation and store failures are not outcomes. An <see cref="OperationCanceledException"/> or a
    /// store exception propagates to the caller, and the write may or may not have been applied; the
    /// caller must load the stored token before deciding what it expects next.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="subscriptionId"/> or <paramref name="newContinuationToken"/> is null or empty, or
    /// <paramref name="expectedContinuationToken"/> is an empty string.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. Whether the write was applied is unknown.
    /// </exception>
    Task<CheckpointAdvanceOutcome> AdvanceAsync(
        string subscriptionId,
        string? expectedContinuationToken,
        string newContinuationToken,
        CancellationToken cancellationToken);
}
