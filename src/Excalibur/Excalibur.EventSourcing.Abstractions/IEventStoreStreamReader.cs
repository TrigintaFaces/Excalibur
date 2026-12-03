// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>Optional authoritative, tenant-bound, bounded reader for one event stream.</summary>
/// <remarks>
/// Resolve only through the selected outer <see cref="IEventStore"/>. Providers authorize the supplied
/// partition, then bind that exact value throughout each operation; later ambient tenancy cannot redirect
/// a read. Tenant and aggregate-type identity are ordinal. The physical destination remains the same
/// logical store. Restricting, encrypting and tiering decorators must mediate this capability or deny it;
/// forwarding a raw inner reader does not preserve the outer store's contract.
/// Each call observes committed state at a point between invocation and completion. Earlier snapshots,
/// ambient transactions, caches and lagging replicas must not determine visibility. Connection ownership
/// alone does not prove these guarantees. Separate calls do not form one snapshot or fence later erasure.
/// Pages preserve the outer store's payload representation, metadata and erasure markers.
/// The bound limits row count before materialization, not bytes, latency or payload size.
/// </remarks>
public interface IEventStoreStreamReader
{
    /// <summary>Observes the highest committed version, including retained archive and erasure markers.</summary>
    /// <param name="tenant">Verified partition within the caller's authority.</param>
    /// <param name="aggregateId">Nonblank aggregate identifier.</param>
    /// <param name="aggregateType">Nonblank, case-sensitive aggregate type.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The highest version, or -1 for an empty stream.</returns>
    ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId, string aggregateType,
        CancellationToken cancellationToken);

    /// <summary>Reads the earliest contiguous prefix strictly after the supplied stream version.</summary>
    /// <param name="tenant">Verified partition within the caller's authority.</param>
    /// <param name="aggregateId">Nonblank aggregate identifier.</param>
    /// <param name="aggregateType">Nonblank, case-sensitive aggregate type.</param>
    /// <param name="afterVersion">Exclusive cursor, at least -1; long.MaxValue returns an empty page.</param>
    /// <param name="maxCount">Positive maximum row count, including tombstones.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// At most maxCount rows with consecutive versions starting at afterVersion + 1, or an empty page
    /// when no later events are observed. A missing intervening version must fail, never yield an ordered
    /// subset that skips the gap. Cancellation, authorization and storage failures throw, not empty pages.
    /// </returns>
    /// <remarks>
    /// An empty page is a temporary observation, not permanent exhaustion. If a prior observation
    /// established later history but this read cannot establish its next prefix, the caller must keep
    /// the operation unresolved; it must not advance the cursor or treat the history as delivered.
    /// Global positions need not be consecutive. Returned buffers must not expose mutable provider state.
    /// </remarks>
    ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string aggregateId,
        string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken);
}
