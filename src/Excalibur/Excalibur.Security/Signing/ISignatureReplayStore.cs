// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Security;

/// <summary>
/// Records which signed messages have been accepted, so a replay inside the replay window is refused across
/// every receiver that shares the store.
/// </summary>
/// <remarks>
/// <para>
/// A key moves through two states. <strong>Claimed</strong>: a receiver is handling the message, for at most
/// the lease passed to <see cref="TryClaimAsync"/>; a claim whose lease has passed may be taken over.
/// <strong>Consumed</strong>: a handler succeeded; the mark lasts for the retention passed to
/// <see cref="CompleteAsync"/>.
/// </para>
/// <para>
/// Every expiry is measured on the store's own clock. Recording success does not require holding the claim,
/// because success is a fact about the message; removing a claim does.
/// </para>
/// </remarks>
public interface ISignatureReplayStore
{
	/// <summary>
	/// Claims <paramref name="key"/> if it is absent or its claim has lapsed, as one atomic step.
	/// </summary>
	/// <param name="key">The replay key of the signed content.</param>
	/// <param name="lease">How long the claim lasts if the holder never completes or releases it.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see cref="SignatureReplayOutcome.Claimed"/> with the new claim's token; otherwise
	/// <see cref="SignatureReplayOutcome.InFlight"/> or <see cref="SignatureReplayOutcome.Consumed"/>.
	/// </returns>
	ValueTask<SignatureReplayClaim> TryClaimAsync(string key, TimeSpan lease, CancellationToken cancellationToken);

	/// <summary>
	/// Marks <paramref name="key"/> consumed for <paramref name="retainFor"/>, unless it is already consumed.
	/// </summary>
	/// <param name="key">The replay key.</param>
	/// <param name="claimToken">The token the caller's claim was issued.</param>
	/// <param name="retainFor">How long the consumed mark lasts, from now on the store's clock.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> when this replaced a live claim held by another caller, which means the message
	/// was handled more than once; otherwise <see langword="false"/>.
	/// </returns>
	ValueTask<bool> CompleteAsync(string key, string claimToken, TimeSpan retainFor, CancellationToken cancellationToken);

	/// <summary>
	/// Removes the caller's own claim on <paramref name="key"/>, so a redelivery can be handled.
	/// </summary>
	/// <param name="key">The replay key.</param>
	/// <param name="claimToken">The token the caller's claim was issued.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns><see langword="true"/> if the caller's claim was present and removed.</returns>
	ValueTask<bool> ReleaseAsync(string key, string claimToken, CancellationToken cancellationToken);
}

/// <summary>
/// What a replay claim found.
/// </summary>
public enum SignatureReplayOutcome
{
	/// <summary>The caller now holds the claim and should handle the message.</summary>
	Claimed = 0,

	/// <summary>Another caller holds a live claim; the message is still being handled.</summary>
	InFlight = 1,

	/// <summary>The message was handled successfully already.</summary>
	Consumed = 2,
}

/// <summary>
/// The result of <see cref="ISignatureReplayStore.TryClaimAsync"/>.
/// </summary>
/// <param name="Outcome">What the claim found.</param>
/// <param name="Token">The caller's claim token when <paramref name="Outcome"/> is Claimed; otherwise <see langword="null"/>.</param>
public readonly record struct SignatureReplayClaim(SignatureReplayOutcome Outcome, string? Token);
