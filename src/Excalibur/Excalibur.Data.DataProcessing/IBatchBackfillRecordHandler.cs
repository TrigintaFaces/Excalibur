// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.DataProcessing;

/// <summary>Optionally checks coverage for a consumer batch with one destination operation.</summary>
/// <typeparam name="TRecord">The source record type.</typeparam>
public interface IBatchBackfillRecordHandler<TRecord> : IBackfillRecordHandler<TRecord>
{
    /// <summary>Checks coverage for every input position, preserving duplicates and order.</summary>
    /// <param name="records">The input records, valid only until this operation completes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Exactly one coverage result for each input position in the same order.</returns>
    /// <remarks>The batch probe has a separate scope from each record write. A false result still requires an atomic insertion.</remarks>
    Task<IReadOnlyList<bool>> ExistsBatchAsync(IReadOnlyList<TRecord> records, CancellationToken cancellationToken);
}
