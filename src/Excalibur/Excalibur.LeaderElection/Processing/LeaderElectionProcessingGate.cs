// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.Outbox.Processing;

namespace Excalibur.LeaderElection.Processing;

/// <summary>
/// Processing gate backed directly by <see cref="ILeaderElection.CurrentLeadership"/> — the atomic,
/// fencing-token-carrying leadership snapshot — rather than the advisory <see cref="ILeaderElection.IsLeader"/>
/// bool.
/// </summary>
/// <remarks>
/// Gating on <see cref="ILeaderElection.CurrentLeadership"/> instead of <see cref="ILeaderElection.IsLeader"/>
/// is deliberate: <c>CurrentLeadership</c> is <see langword="null"/> IFF this instance is not the leader, and a
/// <see langword="null"/> snapshot fails the gate closed. Gating on the advisory bool instead would be
/// split-brain-vulnerable — the whole point of this type is to make that mistake unreachable on the default path.
/// </remarks>
internal sealed class LeaderElectionProcessingGate : ILeaderProcessingGate, ILeaderProcessingAuthorityDomain
{
	private readonly ILeaderElection _leaderElection;

	/// <summary>
	/// Initializes a new instance of the <see cref="LeaderElectionProcessingGate"/> class.
	/// </summary>
	/// <param name="leaderElection">The leader election instance backing this gate.</param>
	public LeaderElectionProcessingGate(ILeaderElection leaderElection)
	{
		_leaderElection = leaderElection ?? throw new ArgumentNullException(nameof(leaderElection));
	}

	/// <inheritdoc/>
	public object AuthorityDomain => _leaderElection;

	/// <inheritdoc/>
	public bool ShouldProcess => _leaderElection.CurrentLeadership is not null;

	/// <inheritdoc/>
	public long? FencingToken => _leaderElection.CurrentLeadership?.FencingToken;

	/// <inheritdoc />
	/// <remarks>
	/// Raises the election's counter to the observed high-water while this tenure still holds the lock (so no
	/// competing acquisition mints during the raise), then stops the election, which releases the lock, and
	/// starts it again so the next acquisition mints <c>max(counter, observed) + 1</c>. An election that cannot
	/// raise its counter mints from its own counter.
	/// </remarks>
	public async ValueTask RelinquishAsync(long? observedHighWater, CancellationToken cancellationToken)
	{
		if (observedHighWater is { } highWater && _leaderElection is IFencingTokenFloor floor)
		{
			_ = await floor.AdvanceFencingTokenAsync(highWater, cancellationToken).ConfigureAwait(false);
		}

		await _leaderElection.StopAsync(cancellationToken).ConfigureAwait(false);
		await _leaderElection.StartAsync(cancellationToken).ConfigureAwait(false);
	}
}
