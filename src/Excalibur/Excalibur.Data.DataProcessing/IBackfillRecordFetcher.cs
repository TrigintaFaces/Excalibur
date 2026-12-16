// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.DataProcessing;

/// <summary>Fetches historical records using the consumer's source date and stable ordering.</summary>
/// <typeparam name="TRecord">The source record type.</typeparam>
public interface IBackfillRecordFetcher<TRecord>
{
    /// <summary>Fetches one page in the half-open interval [FromUtc, CutoffUtc).</summary>
    /// <param name="window">The persisted window; a null lower bound means all earlier history.</param>
    /// <param name="cursor">The opaque cursor from this same window, or null initially.</param>
    /// <param name="batchSize">The maximum number of records to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The page and next cursor; a null next cursor terminates the run.</returns>
    /// <remarks>
    /// The consumer selects the source date column and must enforce the bounds. Use a deterministic
    /// total order (for example date plus unique key), including when traversing newest to oldest.
    /// The framework cannot infer date semantics or validate an opaque source cursor.
    /// </remarks>
    Task<CursorFetchResult<TRecord>> FetchBatchAsync(BackfillWindow window, string? cursor, int batchSize,
        CancellationToken cancellationToken);
}
