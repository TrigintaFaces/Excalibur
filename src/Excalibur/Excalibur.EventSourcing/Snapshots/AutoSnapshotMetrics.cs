// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

namespace Excalibur.EventSourcing.Snapshots;

/// <summary>
/// Provides metrics counters for auto-snapshot operations.
/// </summary>
/// <remarks>
/// <para>
/// Metrics:
/// <list type="bullet">
/// <item><c>excalibur.eventsourcing.auto_snapshot.created</c> -- Counter of successfully created auto-snapshots</item>
/// <item><c>excalibur.eventsourcing.auto_snapshot.failed</c> -- Counter of failed auto-snapshot attempts</item>
/// <item><c>excalibur.eventsourcing.auto_snapshot.evaluated</c> -- Counter of attempted policy evaluations</item>
/// </list>
/// </para>
/// </remarks>
internal static class AutoSnapshotMetrics
{
	private static readonly Meter Meter = new("Excalibur.EventSourcing.AutoSnapshot", "1.0.0");

	internal static readonly Counter<long> Created = Meter.CreateCounter<long>(
		"excalibur.eventsourcing.auto_snapshot.created",
		description: "Number of auto-snapshots successfully created");

	internal static readonly Counter<long> Failed = Meter.CreateCounter<long>(
		"excalibur.eventsourcing.auto_snapshot.failed",
		description: "Number of auto-snapshot creation failures");

	internal static readonly Counter<long> Evaluated = Meter.CreateCounter<long>(
		"excalibur.eventsourcing.auto_snapshot.evaluated",
		description: "Number of auto-snapshot policy evaluations");

    internal static void RecordCreated() => Record(Created);

    internal static void RecordFailed() => Record(Failed);

    internal static void RecordEvaluated() => Record(Evaluated);

    private static void Record(Counter<long> counter)
    {
        try
        {
            counter.Add(1);
        }
        catch (Exception)
        {
            // Listener callbacks are consumer code. Diagnostics must neither change snapshot work
            // nor turn a successful snapshot into a failure. Do not recurse into another sink here.
        }
    }
}
