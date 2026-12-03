// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>Executes one immutable provider-owned atomic submission.</summary>
/// <remarks>
/// This capability must not be implemented by transaction-only handles. Retain this handle for retries;
/// preparing again can change encoded metadata, ciphertext, timestamps or admission identity.
/// </remarks>
public interface IPreparedOutboxStage : IPreparedOutboxWrite
{
    /// <summary>Gets the fixed UTC deadline after which an absent receipt cannot authorize a new insert.</summary>
    /// <remarks>
    /// This is admission validity, not delivery expiry or a scheduled delivery time. It participates in
    /// canonical identity. Providers compare deadlines and clean receipts using one authoritative clock
    /// and atomic coordination. A retained receipt may establish acceptance after this deadline.
    /// </remarks>
    DateTimeOffset AdmissionExpiresAt { get; }

    /// <summary>Executes or reconciles the exact prepared submission through its owning provider.</summary>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>The submission outcome under the owning provider's storage-lifetime guarantees.</returns>
    /// <remarks>
    /// Message rows, transport rows and receipt evidence must be accepted atomically.
    /// Durable providers retain this evidence across restart. In-memory test providers retain it only
    /// for their store instance lifetime and do not provide crash recovery. A duplicate identifier,
    /// exception type or missing row alone never establishes equivalent acceptance. After uncertain commit,
    /// failure to reconcile stays unknown. Expired admission without evidence never inserts again.
    /// </remarks>
    ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken);
}
