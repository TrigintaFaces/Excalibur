// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Abstractions;

/// <summary>
/// Restarts the lease of a claimed timeout. Discover through the selected
/// <see cref="ISagaTimeoutStore"/>'s <see cref="IServiceProvider.GetService(Type)"/>.
/// </summary>
/// <remarks>
/// <para>
/// Hosted delivery claims a batch of timeouts under one lease and delivers them one at a time. It renews each
/// timeout's lease immediately before delivering it, so the lease bounds a single delivery rather than the
/// whole batch, and it skips a timeout whose claim another processor has already taken over.
/// </para>
/// <para>
/// Renewal is conditional on the claim token, and the new lease is measured on the store's own clock, the
/// same clock the claim is judged by. A store that does not provide this capability is still delivered from;
/// its duplicate window is then the time taken to deliver the claimed batch.
/// </para>
/// </remarks>
public interface ISagaTimeoutClaimRenewal
{
	/// <summary>
	/// Restarts the lease of <paramref name="claim"/> when it is still the current claim on its timeout.
	/// </summary>
	/// <param name="claim">The claim this processor holds, as returned by
	/// <see cref="ISagaTimeoutStore.ClaimDueTimeoutsAsync"/>.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// <see langword="true"/> when the lease was restarted; <see langword="false"/> when the timeout is gone, held,
	/// or claimed by another processor, in which case the caller must not deliver it.
	/// </returns>
	Task<bool> TryRenewClaimAsync(ClaimedSagaTimeout claim, CancellationToken cancellationToken);
}
