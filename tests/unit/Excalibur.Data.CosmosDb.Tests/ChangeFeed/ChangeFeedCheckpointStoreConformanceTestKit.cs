// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CosmosDb;
using Excalibur.EventSourcing.Subscriptions;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

namespace Excalibur.Data.CosmosDb.Tests.ChangeFeed;

/// <summary>
/// Conformance arms for <see cref="IChangeFeedCheckpointStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// A change-feed checkpoint is one opaque continuation token that every instance of a subscription shares
/// and races for. The contract is a COMPARE-AND-SET: the caller states the token it believes is stored,
/// and the store reports whether that belief held. A store that merely writes the token satisfies the
/// signature while losing the property, and the loss is silent: a stale instance moves the checkpoint
/// backwards and every change between the two tokens is redelivered after the next restart.
/// </para>
/// <para>
/// This kit lives in the test tree and is compiled into each deriving project as a linked file, because
/// the contract belongs to a provider package and the shipped conformance package references no provider.
/// </para>
/// <para>
/// Every arm obtains each participant from <see cref="CreateStore"/> separately, so a durable provider is
/// exercised from a cold instance that holds no in-process memory of the document it competes for.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
	Justification = "Test method naming convention")]
public abstract class ChangeFeedCheckpointStoreConformanceTestKit : ConformanceTestKit
{
	private const int Racers = 8;

	/// <summary>
	/// Gets how many times each concurrent arm repeats its race. A store whose operations complete
	/// in-process needs many rounds before a non-atomic compare-then-write is caught interleaving; a
	/// store that makes a network round trip per operation interleaves on the first.
	/// </summary>
	protected virtual int ConcurrencyRounds => 1;

	/// <summary>
	/// Creates a store over the SAME storage as every other call. A durable provider returns a new
	/// instance each time; a process-local one returns its single instance.
	/// </summary>
	protected abstract IChangeFeedCheckpointStore CreateStore();

	/// <summary>The first advance, expecting no checkpoint, is accepted and readable from another instance.</summary>
	public virtual async Task Advance_FromNoCheckpoint_ShouldBeAcceptedAndPersist()
	{
		var id = NewSubscriptionId();

		var outcome = await CreateStore().AdvanceAsync(id, null, "token-1", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Advanced,
			$"The first advance, expecting no checkpoint, must be Advanced but was {outcome}.");
		await RequireStoredAsync(id, "token-1").ConfigureAwait(false);
	}

	/// <summary>An advance stating the token that is stored is accepted, and a load returns the new token.</summary>
	public virtual async Task Advance_WithMatchingExpectedToken_ShouldBeAcceptedAndPersist()
	{
		var id = await SeedAsync("token-1").ConfigureAwait(false);

		var outcome = await CreateStore().AdvanceAsync(id, "token-1", "token-2", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Advanced,
			$"An advance stating the stored token must be Advanced but was {outcome}.");
		await RequireStoredAsync(id, "token-2").ConfigureAwait(false);
	}

	/// <summary>An advance stating a token that is no longer stored is REFUSED, and changes nothing.</summary>
	/// <remarks>The arm the contract exists for: a blind write passes every arm above and fails this one.</remarks>
	public virtual async Task Advance_WithStaleExpectedToken_ShouldBeSupersededAndChangeNothing()
	{
		var id = await SeedAsync("token-1").ConfigureAwait(false);
		_ = await CreateStore().AdvanceAsync(id, "token-1", "token-2", CancellationToken.None).ConfigureAwait(false);

		// A second instance still believes the checkpoint is token-1.
		var outcome = await CreateStore().AdvanceAsync(id, "token-1", "token-stale", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Superseded,
			$"An advance from a stale expected token must be Superseded but was {outcome}.");
		await RequireStoredAsync(id, "token-2").ConfigureAwait(false);
	}

	/// <summary>An advance expecting NO checkpoint is refused once one exists, and changes nothing.</summary>
	/// <remarks>A store that treats the no-checkpoint case as an upsert passes the stale-token arm and fails this one.</remarks>
	public virtual async Task Advance_ExpectingNoCheckpoint_WhenOneExists_ShouldBeSuperseded()
	{
		var id = await SeedAsync("token-1").ConfigureAwait(false);

		var outcome = await CreateStore().AdvanceAsync(id, null, "token-late", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Superseded,
			$"An advance expecting no checkpoint must be Superseded once one exists but was {outcome}.");
		await RequireStoredAsync(id, "token-1").ConfigureAwait(false);
	}

	/// <summary>An advance expecting a token is refused when nothing is stored, and creates nothing.</summary>
	/// <remarks>A store that treats a missing record as a match, or upserts, fails this arm.</remarks>
	public virtual async Task Advance_ExpectingAToken_WhenNoneIsStored_ShouldBeSupersededAndStoreNothing()
	{
		var id = NewSubscriptionId();

		var outcome = await CreateStore().AdvanceAsync(id, "token-1", "token-2", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Superseded,
			$"An advance expecting a token must be Superseded when nothing is stored but was {outcome}.");
		await RequireStoredAsync(id, null).ConfigureAwait(false);
	}

	/// <summary>An advance to the token that is already stored is accepted and leaves it unchanged.</summary>
	/// <remarks>A caller that drains one page in two batches advances to the same token twice.</remarks>
	public virtual async Task Advance_ToTheExpectedToken_ShouldBeAcceptedAndLeaveItUnchanged()
	{
		var id = await SeedAsync("token-1").ConfigureAwait(false);

		var outcome = await CreateStore().AdvanceAsync(id, "token-1", "token-1", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Advanced,
			$"An advance whose new token equals the stored expected token must be Advanced but was {outcome}.");
		await RequireStoredAsync(id, "token-1").ConfigureAwait(false);
	}

	/// <summary>Tokens are compared ordinally: an expected token differing only in case is stale.</summary>
	public virtual async Task Advance_WithExpectedTokenDifferingOnlyInCase_ShouldBeSuperseded()
	{
		var id = await SeedAsync("Token-A").ConfigureAwait(false);

		var outcome = await CreateStore().AdvanceAsync(id, "token-a", "token-b", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Superseded,
			$"An expected token differing from the stored one only in case must be Superseded but was {outcome}.");
		await RequireStoredAsync(id, "Token-A").ConfigureAwait(false);
	}

	/// <summary>An empty expected token is rejected before anything is written.</summary>
	/// <remarks>"Nothing stored" is null and only null; a store that reads empty as null hides a stored record.</remarks>
	public virtual async Task Advance_WithEmptyExpectedToken_ShouldBeRejectedAndStoreNothing()
	{
		var id = NewSubscriptionId();

		try
		{
			_ = await CreateStore().AdvanceAsync(id, string.Empty, "token-1", CancellationToken.None).ConfigureAwait(false);
		}
		catch (ArgumentException)
		{
			await RequireStoredAsync(id, null).ConfigureAwait(false);
			return;
		}

		throw new TestFixtureAssertionException("An empty expected token must be rejected with an ArgumentException.");
	}

	/// <summary>A load for a subscription that was never checkpointed returns null, not an empty token.</summary>
	public virtual Task Load_ForAnUnknownSubscription_ShouldReturnNull() =>
		RequireStoredAsync(NewSubscriptionId(), null);

	/// <summary>Two subscription identifiers on one store keep independent checkpoints.</summary>
	public virtual async Task Advance_ForOneSubscription_ShouldNotAffectAnother()
	{
		var first = await SeedAsync("first-1").ConfigureAwait(false);
		var second = NewSubscriptionId();

		var outcome = await CreateStore().AdvanceAsync(second, null, "second-1", CancellationToken.None).ConfigureAwait(false);
		Require(outcome == CheckpointAdvanceOutcome.Advanced,
			$"A first advance for one subscription must not be refused because another has a checkpoint, but was {outcome}.");

		_ = await CreateStore().AdvanceAsync(first, "first-1", "first-2", CancellationToken.None).ConfigureAwait(false);

		await RequireStoredAsync(first, "first-2").ConfigureAwait(false);
		await RequireStoredAsync(second, "second-1").ConfigureAwait(false);
	}

	/// <summary>A long token with spaces, quotes and non-ASCII characters is stored and compared exactly.</summary>
	public virtual async Task Advance_ThenLoad_ShouldRoundTripAnArbitraryTokenExactly()
	{
		var token = string.Concat(Enumerable.Repeat(
			" {\"lsn\": \"42\", 'range': [\"\", \"FF\"]}\\ éü 日本語 🚀 ", 100));
		var id = await SeedAsync(token).ConfigureAwait(false);
		await RequireStoredAsync(id, token).ConfigureAwait(false);

		// The stored value is also what the next comparison is made against.
		var outcome = await CreateStore().AdvanceAsync(id, token, token + "2", CancellationToken.None).ConfigureAwait(false);

		Require(outcome == CheckpointAdvanceOutcome.Advanced,
			$"An advance stating the exact stored token must be Advanced but was {outcome}.");
		await RequireStoredAsync(id, token + "2").ConfigureAwait(false);
	}

	/// <summary>Of several concurrent advances stating the same stored token, EXACTLY ONE is accepted.</summary>
	public virtual Task ConcurrentAdvances_FromTheSameToken_ShouldAcceptExactlyOne() => RaceAsync("token-1");

	/// <summary>Of several concurrent first advances, each expecting no checkpoint, EXACTLY ONE is accepted.</summary>
	public virtual Task ConcurrentAdvances_FromNoCheckpoint_ShouldAcceptExactlyOne() => RaceAsync(null);

	private static string NewSubscriptionId() => "sub-" + Guid.NewGuid().ToString("N");

	private static void Require(bool condition, string message)
	{
		if (!condition)
		{
			throw new TestFixtureAssertionException(message);
		}
	}

	private async Task<string> SeedAsync(string token)
	{
		var id = NewSubscriptionId();
		var outcome = await CreateStore().AdvanceAsync(id, null, token, CancellationToken.None).ConfigureAwait(false);
		Require(outcome == CheckpointAdvanceOutcome.Advanced, $"Seeding a first checkpoint must be Advanced but was {outcome}.");
		return id;
	}

	private async Task RequireStoredAsync(string id, string? expected)
	{
		var stored = await CreateStore().LoadAsync(id, CancellationToken.None).ConfigureAwait(false);
		Require(string.Equals(stored, expected, StringComparison.Ordinal),
			$"The stored token must be {Describe(expected)} but a fresh load returned {Describe(stored)}. A refused "
			+ "advance that still writes is worse than an accepted one: the caller is told its progress was "
			+ "not recorded when it overwrote someone else's.");
	}

	private static string Describe(string? token) =>
		token is null ? "null" : token.Length > 40 ? $"'{token[..40]}...' ({token.Length} chars)" : $"'{token}'";

	private async Task RaceAsync(string? expected)
	{
		for (var round = 0; round < ConcurrencyRounds; round++)
		{
			var id = expected is null ? NewSubscriptionId() : await SeedAsync(expected).ConfigureAwait(false);

			// Every racer is parked on the barrier and released together, so the advances overlap.
			using var barrier = new Barrier(Racers);
			var racers = Enumerable.Range(1, Racers).Select(i => Task.Run(async () =>
			{
				var store = CreateStore();
				_ = barrier.SignalAndWait(TimeSpan.FromSeconds(30));
				var outcome = await store.AdvanceAsync(id, expected, "racer-" + i, CancellationToken.None).ConfigureAwait(false);
				return (Token: "racer-" + i, Outcome: outcome);
			})).ToArray();

			var results = await Task.WhenAll(racers).ConfigureAwait(false);
			var winners = results.Where(r => r.Outcome == CheckpointAdvanceOutcome.Advanced).ToArray();

			Require(winners.Length == 1,
				$"Exactly one of {Racers} concurrent advances from {Describe(expected)} must be Advanced, but "
				+ $"{winners.Length} were (round {round + 1} of {ConcurrencyRounds}). More than one means the "
				+ "comparison and the write are not one step.");
			await RequireStoredAsync(id, winners[0].Token).ConfigureAwait(false);
		}
	}
}
