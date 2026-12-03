// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// A processing gate that additionally exposes a fencing token for the current processing cycle, so
/// callers can fence downstream mutations to the current tenure.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FencingToken"/> is independent of <see cref="IProcessingGate.ShouldProcess"/>: the latter
/// is the authorization decision (should this cycle run at all), while the former is the value to stamp
/// on any protected mutation performed during this cycle. A <see langword="null"/> token means no
/// fencing applies to this instance — for example, single-instance deployments or configurations with no
/// leader election — and any consumer of the token must treat <see langword="null"/> as "no fencing",
/// never as "processing is disallowed".
/// </para>
/// </remarks>
public interface ILeaderProcessingGate : IProcessingGate
{
	/// <summary>
	/// Gets the fencing token to stamp on this cycle's protected mutations.
	/// </summary>
	/// <value>
	/// The fencing token for the current tenure, or <see langword="null"/> when no fencing applies
	/// (for example, a single-instance deployment or no leader election configured).
	/// </value>
	long? FencingToken { get; }

	/// <summary>
	/// Gives up the current tenure because a protected resource refused its fencing token as stale, so that
	/// the next acquisition mints a fresh token.
	/// </summary>
	/// <param name="observedHighWater">
	/// The high-water mark the refusing resource reported, or <see langword="null"/> when it is unknown.
	/// </param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>A task that completes when the tenure has been given up and a new acquisition has been requested.</returns>
	/// <remarks>
	/// A leader whose token a resource has refused stays refused for as long as it holds that token: renewing
	/// the lease keeps the token, and only a new acquisition mints a higher one. Callers invoke this when the
	/// gate still reports the refused token as current. When <paramref name="observedHighWater"/> is supplied
	/// and the election can raise its counter, the next acquisition mints above it, so one relinquish is enough
	/// even when the counter is far behind the resource. Otherwise the next token comes from the election's own
	/// counter. An implementation with no tenure to give up (a single-instance deployment, a pinned token)
	/// completes without effect.
	/// </remarks>
	ValueTask RelinquishAsync(long? observedHighWater, CancellationToken cancellationToken);
}
