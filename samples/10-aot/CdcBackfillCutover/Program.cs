// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Cdc.BackfillVerification;

var connectionString = Environment.GetEnvironmentVariable("PROBE_SQL")
    ?? throw new InvalidOperationException("PROBE_SQL must point to the dedicated SQL Server test instance with Agent enabled and database-creation permission.");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var checks = await SqlServerCdcBackfillCutoverExercise.RunAsync(
    connectionString, SqlServerCdcBackfillCutoverExercise.FindSchemaDirectory(), timeout.Token);
if (checks != 127)
{
    throw new InvalidOperationException($"Expected all 127 provider checks, received {checks}.");
}
Console.WriteLine($"CDC/backfill SQL acceptance passed: {checks} checks. Native execution is established by running the published executable, not by a runtime feature switch.");
var helperChecks = await SqlServerBackfillStoreExercise.RunAsync(connectionString, timeout.Token);
if (helperChecks != SqlServerBackfillStoreExercise.ExpectedChecks)
{
    throw new InvalidOperationException($"Expected all {SqlServerBackfillStoreExercise.ExpectedChecks} SQL helper checks, received {helperChecks}.");
}
Console.WriteLine($"SQL backfill helper acceptance passed: {helperChecks} checks; combined provider checks: {checks + helperChecks}.");
