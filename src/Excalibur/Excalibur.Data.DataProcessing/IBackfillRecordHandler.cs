// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.DataProcessing;

/// <summary>Defines consumer-owned coverage checks and atomic missing-only writes.</summary>
/// <typeparam name="TRecord">The source record type.</typeparam>
/// <remarks>
/// Coverage includes authoritative existing records and durable deletion markers. Checks are an
/// optimization, not permission to overwrite: the insertion must atomically recheck coverage using
/// the same logical identity (including tenant identity where applicable). Hard deletes require a
/// retained coverage marker to prevent historical rows from being resurrected. Exceptions must
/// propagate; never translate a failed read or write into coverage or absence.
/// Each record write uses its own dependency-injection scope.
/// </remarks>
public interface IBackfillRecordHandler<in TRecord>
{
    /// <summary>Determines whether the destination already covers this logical record.</summary>
    /// <param name="record">The source record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True to skip the record; false to attempt atomic insertion.</returns>
    Task<bool> ExistsAsync(TRecord record, CancellationToken cancellationToken);

    /// <summary>Atomically inserts a missing record without replacing existing data or deletion coverage.</summary>
    /// <param name="record">The source record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the insert was applied or the record was already covered at the atomic write.</returns>
    Task<BackfillInsertResult> InsertIfMissingAsync(TRecord record, CancellationToken cancellationToken);
}

/// <summary>The successful outcomes of an atomic missing-only write.</summary>
public enum BackfillInsertResult
{
    /// <summary>The missing record was inserted.</summary>
    Applied = 0,
    /// <summary>An existing record or durable deletion marker covered the identity; nothing was changed.</summary>
    AlreadyCovered = 1,
}
