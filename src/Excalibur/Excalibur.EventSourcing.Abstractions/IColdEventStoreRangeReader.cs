// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>Optional bounded range reading implemented by the selected cold event store.</summary>
/// <remarks>
/// Probe the selected <see cref="IColdEventStore"/> itself. A decorator must mediate this capability
/// or deny it; callers must not unwrap it to find a raw provider. Results are sparse archive evidence,
/// not an authoritative event stream or proof of erasure. Full archive validation remains required,
/// including malformed or conflicting rows outside the requested range. The bound limits materialized
/// event rows, not archive bytes, scanning time or identity-validation memory. Implementations must not
/// load all events and then slice the resulting collection. Returned collections and buffers are detached.
/// </remarks>
public interface IColdEventStoreRangeReader
{
    /// <summary>Reads all available archived rows in one explicit, bounded version interval.</summary>
    /// <param name="tenant">Verified owning partition, bound throughout the operation.</param>
    /// <param name="aggregateId">Nonblank aggregate identifier.</param>
    /// <param name="aggregateType">Nonblank ordinal aggregate type.</param>
    /// <param name="afterVersion">Exclusive lower bound, at least -1.</param>
    /// <param name="throughVersion">Inclusive upper bound, greater than the lower bound.</param>
    /// <param name="maxCount">Positive maximum materialized row count; the interval width must not exceed it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// All available rows in ascending version order, with no duplicate versions or event IDs. Missing
    /// versions are permitted; consumers must independently establish stream membership. Empty intervals
    /// are invalid arguments. A valid interval with no archived rows returns an empty collection.
    /// Storage, authorization, cancellation and validation failures throw rather than appear absent.
    /// </returns>
    ValueTask<IReadOnlyList<StoredEvent>> ReadRangeAsync(KeyedTenantPartition tenant, string aggregateId,
        string aggregateType, long afterVersion, long throughVersion, int maxCount, CancellationToken cancellationToken);
}
