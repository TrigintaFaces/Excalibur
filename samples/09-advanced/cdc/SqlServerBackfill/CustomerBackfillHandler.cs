// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Data.DataProcessing;
using Excalibur.Data.SqlServer;

namespace SqlServerBackfill;

internal sealed record CustomerSnapshot(Guid TenantId, long CustomerId, string? DisplayName);

/// <summary>Adapts the SQL provider's missing-only operations to a DataProcessor backfill handler.</summary>
internal sealed class CustomerBackfillHandler(SqlServerBackfillStore<CustomerSnapshot> store)
    : IBatchBackfillRecordHandler<CustomerSnapshot>
{
    public Task<bool> ExistsAsync(CustomerSnapshot record, CancellationToken cancellationToken) =>
        store.ExistsAsync(record, cancellationToken);

    public Task<IReadOnlyList<bool>> ExistsBatchAsync(IReadOnlyList<CustomerSnapshot> records, CancellationToken cancellationToken) =>
        store.ExistsBatchAsync(records, cancellationToken);

    public async Task<BackfillInsertResult> InsertIfMissingAsync(CustomerSnapshot record, CancellationToken cancellationToken) =>
        await store.TryInsertIfMissingAsync(record, cancellationToken).ConfigureAwait(false)
            ? BackfillInsertResult.Applied
            : BackfillInsertResult.AlreadyCovered;
}
