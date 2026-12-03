// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// An optional outbox store capability that reports how long a claim taken by
/// <see cref="IOutboxStore.GetUnsentMessagesAsync"/> stays exclusive.
/// </summary>
/// <remarks>
/// Discovered through <see cref="IServiceProvider.GetService(Type)"/> on the store, so a decorated store still
/// reports it. A drain that knows the lease stops publishing a claimed batch while enough of the lease is left
/// that no other poller can have re-claimed the remaining rows; the rows it does not reach stay claimed until
/// the lease lapses and are then claimed again. A store that does not report its lease is drained without
/// that bound.
/// </remarks>
public interface IOutboxClaimLease
{
	/// <summary>
	/// Gets how long a claimed row stays exclusive to the claimant before another poller may claim it.
	/// </summary>
	/// <value>The store's configured claim lease.</value>
	TimeSpan ClaimLease { get; }
}
