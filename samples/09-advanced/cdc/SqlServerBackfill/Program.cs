// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Data;

using Excalibur.Data.DataProcessing;
using Excalibur.Data.SqlServer;

using Microsoft.Data.SqlClient;

using SqlServerBackfill;

var connectionString = Environment.GetEnvironmentVariable("BACKFILL_SQL")
    ?? throw new InvalidOperationException("Set BACKFILL_SQL to your dedicated sample database after applying setup.sql.");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var cancellationToken = timeout.Token;
var options = new SqlServerBackfillOptions<CustomerSnapshot>("dbo", "CustomerBackfill", "IsDeleted",
    [new("TenantId", SqlDbType.UniqueIdentifier, static row => row.TenantId),
        new("CustomerId", SqlDbType.BigInt, static row => row.CustomerId)],
    [new("DisplayName", SqlDbType.NVarChar, static row => row.DisplayName, size: 80)]);

// Validate the deployed schema once at startup. Every operation obtains and owns a fresh closed connection.
var store = await SqlServerBackfillStore<CustomerSnapshot>.CreateAsync(
    () => new SqlConnection(connectionString), options, cancellationToken);
var handler = new CustomerBackfillHandler(store);
var tenant = Guid.NewGuid();
CustomerSnapshot[] history = [new(tenant, 1, "Historical customer"), new(tenant, 2, "Deleted customer")];
var before = await handler.ExistsBatchAsync(history, cancellationToken);
if (before.Any(static covered => covered))
{
    throw new InvalidOperationException("The generated demo identity unexpectedly existed.");
}

var inserted = await handler.InsertIfMissingAsync(history[0], cancellationToken);
// A CDC delete uses the same identity. It retains a tombstone even if the customer was never backfilled.
await store.MarkDeletedAsync(history[1], cancellationToken);
var deleted = await handler.InsertIfMissingAsync(history[1], cancellationToken);
var retry = await handler.InsertIfMissingAsync(history[0] with { DisplayName = "Stale retry" }, cancellationToken);
var after = await handler.ExistsBatchAsync([history[1], history[0], history[1]], cancellationToken);
if (inserted != BackfillInsertResult.Applied || deleted != BackfillInsertResult.AlreadyCovered ||
    retry != BackfillInsertResult.AlreadyCovered || !after.SequenceEqual(new[] { true, true, true }))
{
    throw new InvalidOperationException("The missing-only/tombstone contract did not hold.");
}
Console.WriteLine($"SQL backfill demo passed. Tenant {tenant}: one live row, one retained tombstone; duplicates keep their input positions.");
