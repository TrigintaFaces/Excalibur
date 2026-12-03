// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.LeaderElection.Fencing;

/// <summary>
/// Optional capability of an <see cref="ILeaderElection"/> whose token counter can be raised to a high-water
/// mark that a fenced resource has already recorded.
/// </summary>
/// <remarks>
/// A fenced resource refuses every token at or below its high-water. When the election's counter is behind that
/// mark (a restored or re-created counter store), each new tenure mints one above the counter and is refused
/// again. Raising the counter first makes the next tenure mint <c>max(counter, observed) + 1</c>, so a single
/// re-acquisition is admitted. Callers raise the counter while the current tenure is still held, so no
/// competing acquisition mints during the raise.
/// </remarks>
public interface IFencingTokenFloor
{
	/// <summary>
	/// Raises the election's token counter so that its next minted token is greater than
	/// <paramref name="observedHighWater"/>. Never lowers the counter.
	/// </summary>
	/// <param name="observedHighWater">The high-water mark a fenced resource reported.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// <see langword="true"/> when the counter now stands at or above <paramref name="observedHighWater"/>;
	/// <see langword="false"/> when this election's counter cannot be raised (no fencing configured, or an issuer
	/// the election does not own).
	/// </returns>
	ValueTask<bool> AdvanceFencingTokenAsync(long observedHighWater, CancellationToken cancellationToken);
}
