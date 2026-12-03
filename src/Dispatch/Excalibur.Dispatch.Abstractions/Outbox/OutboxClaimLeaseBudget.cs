// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// The part of a claim's lease a drain may still publish under. Started before the claim statement is sent,
/// so the local clock can only over-count the time the store has charged against the lease.
/// </summary>
internal readonly struct OutboxClaimLeaseBudget
{
	// A fifth of the lease is held back: a publish that starts inside it could still be in flight when the
	// lease lapses and another poller claims and publishes the same row.
	// ponytail: fixed fraction, not an option; make it configurable if a consumer needs a different margin.
	private const int SafetyMarginDivisor = 5;

	private readonly TimeProvider? _timeProvider;
	private readonly long _startedAt;
	private readonly TimeSpan _usable;

	private OutboxClaimLeaseBudget(TimeProvider timeProvider, TimeSpan lease)
	{
		_timeProvider = timeProvider;
		_startedAt = timeProvider.GetTimestamp();
		_usable = lease - (lease / SafetyMarginDivisor);
	}

	/// <summary>
	/// Starts the budget for a claim about to be taken, or an unbounded budget when the store reports no lease.
	/// </summary>
	internal static OutboxClaimLeaseBudget Start(IOutboxStore store, TimeProvider timeProvider) =>
		store.GetService(typeof(IOutboxClaimLease)) is IOutboxClaimLease { ClaimLease: var lease } && lease > TimeSpan.Zero
			? new OutboxClaimLeaseBudget(timeProvider, lease)
			: default;

	/// <summary>
	/// Gets a value indicating whether too little of the lease is left to start another publish under it.
	/// </summary>
	internal bool IsSpent => _timeProvider is not null && _timeProvider.GetElapsedTime(_startedAt) >= _usable;
}
