// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.EventSourcing.Subscriptions;

namespace Excalibur.Data.CosmosDb;

/// <summary>
/// One subscription's view of its checkpoint: the token it knows the store to hold, and the bookkeeping
/// that turns each processed page into a compare-and-set against that token.
/// </summary>
/// <remarks>
/// <para>
/// Shared by every Cosmos DB change-feed subscription so the decision exists once. It does no logging and
/// stops nothing: it reports the outcome, and the subscription decides what to do with it.
/// </para>
/// <para>
/// An advance that throws leaves its outcome unknown: the write may have been applied. Its token is kept
/// until a later advance settles it. When a later advance is refused, the stored token is read once; if
/// it is one of this instance's own unsettled tokens, that write did apply, so it becomes the expected
/// token and the advance is tried again. Anything else in the store is another reader's write. Only
/// unsettled tokens are adopted this way: a refusal with none outstanding is always another reader, even
/// when that reader wrote an identical token.
/// </para>
/// <para>Not safe for concurrent use; a subscription advances from one reader at a time.</para>
/// </remarks>
internal sealed class ChangeFeedCheckpointCursor
{
	private readonly IChangeFeedCheckpointStore _store;
	private readonly HashSet<string> _unsettled = new(StringComparer.Ordinal);
	private string? _stored;

	/// <summary>
	/// Initializes a new instance of the <see cref="ChangeFeedCheckpointCursor"/> class.
	/// </summary>
	/// <param name="store">The checkpoint store.</param>
	/// <param name="key">The key identifying the subscription in the store.</param>
	public ChangeFeedCheckpointCursor(IChangeFeedCheckpointStore store, string key)
	{
		_store = store ?? throw new ArgumentNullException(nameof(store));
		ArgumentException.ThrowIfNullOrEmpty(key);
		Key = key;
	}

	/// <summary>Gets the key identifying the subscription in the store.</summary>
	public string Key { get; }

	/// <summary>
	/// Loads the stored token and makes it the expected value of the next advance.
	/// </summary>
	/// <param name="cancellationToken">A token to observe while waiting for the load to complete.</param>
	/// <returns>The stored token, or <see langword="null"/> when no checkpoint is stored.</returns>
	public async Task<string?> LoadAsync(CancellationToken cancellationToken)
	{
		_stored = await _store.LoadAsync(Key, cancellationToken).ConfigureAwait(false);
		_unsettled.Clear();
		return _stored;
	}

	/// <summary>
	/// Advances the checkpoint to <paramref name="token"/> if the store still holds the token this
	/// instance expects.
	/// </summary>
	/// <param name="token">The continuation token of the page that has been processed.</param>
	/// <param name="cancellationToken">A token to observe while waiting for the advance to complete.</param>
	/// <returns>
	/// <see cref="CheckpointAdvanceOutcome.Superseded"/> when another reader moved the checkpoint; the
	/// caller must stop and must load again before it continues.
	/// </returns>
	public async Task<CheckpointAdvanceOutcome> AdvanceAsync(string token, CancellationToken cancellationToken)
	{
		var outcome = await AttemptAsync(token, cancellationToken).ConfigureAwait(false);

		if (outcome == CheckpointAdvanceOutcome.Superseded && _unsettled.Count > 0)
		{
			var stored = await _store.LoadAsync(Key, cancellationToken).ConfigureAwait(false);
			if (stored is not null && _unsettled.Contains(stored))
			{
				_stored = stored;
				_unsettled.Clear();
				outcome = await AttemptAsync(token, cancellationToken).ConfigureAwait(false);
			}
		}

		return outcome;
	}

	/// <summary>
	/// Creates the exception a subscription throws when it stops because its checkpoint was superseded.
	/// </summary>
	/// <param name="subscriptionId">The identifier of the subscription instance that is stopping.</param>
	/// <returns>The exception to throw.</returns>
	public ChangeFeedCheckpointSupersededException CreateSupersededException(string subscriptionId) =>
		new(
			$"Another reader advanced the checkpoint '{Key}', so change feed subscription '{subscriptionId}' has "
			+ "stopped. The page it had just read was probably also processed by the other reader; handlers "
			+ "must be idempotent. Start the subscription again, or create a new one, to resume from the "
			+ "stored checkpoint.",
			Key);

	private async Task<CheckpointAdvanceOutcome> AttemptAsync(string token, CancellationToken cancellationToken)
	{
		// Unsettled until the store answers: a throw leaves the token in the set.
		var added = _unsettled.Add(token);
		var outcome = await _store.AdvanceAsync(Key, _stored, token, cancellationToken).ConfigureAwait(false);

		if (outcome == CheckpointAdvanceOutcome.Advanced)
		{
			_stored = token;
			_unsettled.Clear();
		}
		else if (added)
		{
			_ = _unsettled.Remove(token);
		}

		return outcome;
	}
}
