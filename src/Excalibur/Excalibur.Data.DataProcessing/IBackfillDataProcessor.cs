// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.DataProcessing;

/// <summary>Processes missing historical records within a durable source window.</summary>
public interface IBackfillDataProcessor : IDataProcessor
{
    /// <summary>Runs a backfill, accounting for both inserted and already covered records.</summary>
    /// <param name="window">The immutable window stored with the task.</param>
    /// <param name="completedCount">The previously accounted-for record count.</param>
    /// <param name="processedCursor">The last durable page cursor within this window.</param>
    /// <param name="updateCompletedCount">Persists progress after successful processing or skipping.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The cumulative accounted-for count, including replayed records.</returns>
    /// <remarks>Requires a window-aware fetcher and a missing-only handler. Failures propagate without advancing past failed work.</remarks>
    Task<long> RunBackfillAsync(BackfillWindow window, long completedCount, string? processedCursor,
        UpdateCompletedCount updateCompletedCount, CancellationToken cancellationToken);
}
