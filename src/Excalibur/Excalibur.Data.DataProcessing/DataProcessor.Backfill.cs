// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Data.DataProcessing;

public abstract partial class DataProcessor<TRecord>
{
    private async Task<bool[]?> CheckBatchCoverageAsync(PagedRecord[] batch, int length, CancellationToken cancellationToken)
    {
        var recordCount = 0;
        for (var i = 0; i < length; i++)
        {
            if (batch[i].HasRecord) { recordCount++; }
        }
        if (recordCount == 0) { return null; }

        await using var scope = _serviceProvider.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<IBackfillRecordHandler<TRecord>>();
        if (handler is not IBatchBackfillRecordHandler<TRecord> batchHandler) { return null; }
        var records = new List<TRecord>(recordCount);
        for (var i = 0; i < length; i++)
        {
            if (batch[i].HasRecord) { records.Add(batch[i].Record!); }
        }
        var coverage = await batchHandler.ExistsBatchAsync(records.AsReadOnly(), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (coverage is null || coverage.Count != records.Count)
        {
            throw new InvalidOperationException("A backfill batch coverage check must return exactly one result per input position.");
        }
        // Copy before disposing the probe scope; scoped readers/buffers must not escape into record writes.
        var snapshot = new bool[records.Count];
        for (var i = 0; i < snapshot.Length; i++) { snapshot[i] = coverage[i]; }
        return snapshot;
    }

    private async Task ProcessBackfillRecordAsync(TRecord record, bool? covered, CancellationToken cancellationToken)
    {
        if (covered == true) { return; }
        await using var scope = _serviceProvider.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<IBackfillRecordHandler<TRecord>>();
        if (covered is null && await handler.ExistsAsync(record, cancellationToken).ConfigureAwait(false)) { return; }
        cancellationToken.ThrowIfCancellationRequested();
        var outcome = await handler.InsertIfMissingAsync(record, cancellationToken).ConfigureAwait(false);
        if (outcome is not (BackfillInsertResult.Applied or BackfillInsertResult.AlreadyCovered))
        {
            throw new InvalidOperationException("The backfill writer returned an unknown insertion outcome.");
        }
    }
}
