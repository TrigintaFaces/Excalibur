// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Excalibur.Saga.Telemetry;

/// <summary>
/// Provides OpenTelemetry-compatible metrics for saga operations using System.Diagnostics.Metrics.
/// </summary>
/// <remarks>
/// <para>
/// This follows .NET best practices by using built-in APIs that OpenTelemetry can collect from,
/// without requiring a direct dependency on OpenTelemetry.
/// </para>
/// <para>
/// Metric names follow the OpenTelemetry semantic conventions with the <c>dispatch.saga</c> prefix:
/// <list type="bullet">
///   <item><c>dispatch.saga.started_total</c> - Counter of sagas started</item>
///   <item><c>dispatch.saga.completed_total</c> - Counter of sagas completed successfully</item>
///   <item><c>dispatch.saga.failed_total</c> - Counter of unsuccessful dispatches after retry policy completion</item>
///   <item><c>dispatch.saga.compensated_total</c> - Counter of sagas compensated</item>
///   <item><c>dispatch.saga.unresumable_total</c> - Counter of sagas stopped at a step that could be neither resumed nor undone</item>
///   <item><c>dispatch.saga.duration</c> - Histogram of saga duration in milliseconds</item>
///   <item><c>dispatch.saga.handler_duration</c> - Histogram of handler duration in milliseconds</item>
///   <item><c>dispatch.saga.active</c> - Gauge of executing handlers enrolled while collection is enabled, plus manual contributions</item>
/// </list>
/// </para>
/// <para>
/// All metrics include a <c>saga_type</c> tag with bounded cardinality (max 128 distinct values).
/// Tag lists are cached per saga type to avoid per-call allocation overhead.
/// </para>
/// </remarks>
public static class SagaMetrics
{
    internal static bool HandlerDurationEnabled => SagaHandlerDurationHistogram.Enabled;
    internal static bool ActiveHandlersEnabled => ActiveSagaGauge.Enabled;
    internal static bool StoppedSagasEnabled => StoppedSagaGauge.Enabled;
    private static readonly ObservableGauge<long> ActiveSagaGauge;
    private static readonly ObservableGauge<long> StoppedSagaGauge;

	/// <summary>
	/// The meter name for saga metrics.
	/// </summary>
	public const string MeterName = "Excalibur.Dispatch.Sagas";

	/// <summary>
	/// The meter version.
	/// </summary>
	public const string MeterVersion = "1.0.0";

	/// <summary>
	/// Maximum number of distinct saga type tag values before overflow.
	/// </summary>
	private const int MaxSagaTypeCardinality = 128;

	/// <summary>
	/// Maximum number of entries for bounded caches.
	/// </summary>
	private const int MaxCacheEntries = 1024;

	/// <summary>
	/// Overflow sentinel for saga types that exceed the cardinality limit.
	/// </summary>
	private const string OverflowSagaType = "__other__";

	private static readonly Meter Meter = new(MeterName, MeterVersion);

	/// <summary>
	/// Counter for sagas started.
	/// </summary>
	private static readonly Counter<long> SagaStartedCounter = Meter.CreateCounter<long>(
		"dispatch.saga.started_total",
		unit: "{sagas}",
		description: "Total number of sagas started");

	/// <summary>
	/// Counter for sagas completed successfully.
	/// </summary>
	private static readonly Counter<long> SagaCompletedCounter = Meter.CreateCounter<long>(
		"dispatch.saga.completed_total",
		unit: "{sagas}",
		description: "Total number of sagas completed successfully");

	/// <summary>
	/// Counter for unsuccessful saga dispatches after retry policy completion.
	/// </summary>
	private static readonly Counter<long> SagaFailedCounter = Meter.CreateCounter<long>(
		"dispatch.saga.failed_total",
		unit: "{sagas}",
		description: "Unsuccessful saga dispatches after retry policy completion, excluding caller cancellation");

	/// <summary>
	/// Counter for sagas compensated.
	/// </summary>
	private static readonly Counter<long> SagaCompensatedCounter = Meter.CreateCounter<long>(
		"dispatch.saga.compensated_total",
		unit: "{sagas}",
		description: "Total number of sagas compensated");

	/// <summary>
	/// Counter for sagas stopped at a step that could be neither resumed nor undone.
	/// </summary>
	private static readonly Counter<long> SagaUnresumableCounter = Meter.CreateCounter<long>(
		"dispatch.saga.unresumable_total",
		unit: "{sagas}",
		description: "Sagas stopped at a declared step that could be neither resumed nor undone, which need an operator");

	/// <summary>
	/// Histogram for saga duration.
	/// </summary>
	private static readonly Histogram<double> SagaDurationHistogram = Meter.CreateHistogram<double>(
		"dispatch.saga.duration",
		unit: "ms",
		description: "Duration of saga execution from start to completion");

	/// <summary>
	/// Histogram for handler duration.
	/// </summary>
	private static readonly Histogram<double> SagaHandlerDurationHistogram = Meter.CreateHistogram<double>(
		"dispatch.saga.handler_duration",
		unit: "ms",
		description: "Duration of saga handler execution");

	/// <summary>
	/// Dictionary tracking active saga counts by saga type.
	/// </summary>
	private static readonly ConcurrentDictionary<string, long> ActiveSagaCounts = new();

	/// <summary>
	/// Sagas seen stopped at an unresumable step and not yet seen released, by saga type.
	/// </summary>
	private static readonly ConcurrentDictionary<string, long> StoppedSagaCounts = new();

	/// <summary>
	/// Cached tag lists per saga type to avoid per-call allocation.
	/// Bounded to <see cref="MaxCacheEntries"/> distinct values.
	/// </summary>
	private static readonly ConcurrentDictionary<string, KeyValuePair<string, object?>[]> CachedTagLists = new();

	/// <summary>
	/// Tracks known saga type values for cardinality bounding.
	/// </summary>
	private static readonly ConcurrentDictionary<string, byte> KnownSagaTypes = new(
		concurrencyLevel: Environment.ProcessorCount,
		capacity: MaxSagaTypeCardinality);

	static SagaMetrics()
	{
		// Create observable gauge for active sagas
		// A CONDITION, NOT AN EVENT, and that is the whole reason it exists beside the counter. The
		// unresumable counter increments once, when a saga first stops, so from the next delivery onward a
		// stuck saga is indistinguishable from a healthy one to anything watching. This still reads true
		// tomorrow.
		//
		// It counts sagas THIS PROCESS has seen stop and not yet seen released, so it resets when the
		// process does. A deployment-wide count needs a store query, which is a provider capability and
		// not something a meter can answer; the description says so rather than implying otherwise.
		StoppedSagaGauge = Meter.CreateObservableGauge(
			"dispatch.saga.stopped",
			observeValues: static () =>
			{
				return StoppedSagaCounts.Select(static kvp => new Measurement<long>(
					kvp.Value,
					new KeyValuePair<string, object?>("saga_type", kvp.Key)));
			},
			unit: "{sagas}",
			description: "Sagas this process has seen stop at a step that could be neither resumed nor undone "
				+ "and not yet seen released by an operator. A non-zero value needs a human");

		ActiveSagaGauge = Meter.CreateObservableGauge(
			"dispatch.saga.active",
			observeValues: static () =>
			{
				return ActiveSagaCounts.Select(static kvp => new Measurement<long>(
					kvp.Value,
					new KeyValuePair<string, object?>("saga_type", kvp.Key)));
			},
			unit: "{sagas}",
			description: "Concurrent executing saga handlers observed while collection is enabled, plus manual contributions");
	}

	/// <summary>
	/// Records that a saga was started.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	public static void RecordSagaStarted(string sagaType)
	{
		SagaStartedCounter.Add(1, GetOrCreateTags(sagaType));
	}

	/// <summary>
	/// Records that a saga was completed successfully.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	public static void RecordSagaCompleted(string sagaType)
	{
		SagaCompletedCounter.Add(1, GetOrCreateTags(sagaType));
	}

	/// <summary>
	/// Records an unsuccessful saga dispatch after its retry policy has finished.
	/// </summary>
	/// <remarks>This does not assert a persisted terminal failed state. Caller cancellation is excluded.</remarks>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	public static void RecordSagaFailed(string sagaType)
	{
		SagaFailedCounter.Add(1, GetOrCreateTags(sagaType));
	}

	/// <summary>
	/// Records that a saga was compensated.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	public static void RecordSagaCompensated(string sagaType)
	{
		SagaCompensatedCounter.Add(1, GetOrCreateTags(sagaType));
	}

	/// <summary>
	/// Records that a saga stopped at a declared step it could neither resume nor undo.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	/// <remarks>
	/// Recorded once, when the saga first reaches that state, not on each later delivery that finds it
	/// there. A non-zero value is an operator signal: the saga will not advance on its own.
	/// </remarks>
	public static void RecordSagaUnresumable(string sagaType)
	{
		SagaUnresumableCounter.Add(1, GetOrCreateTags(sagaType));

		var guarded = GuardSagaType(sagaType);
		if (StoppedSagaCounts.Count < MaxCacheEntries || StoppedSagaCounts.ContainsKey(guarded))
		{
			_ = StoppedSagaCounts.AddOrUpdate(guarded, 1, static (_, v) => v + 1);
		}
	}

	/// <summary>
	/// Records that an operator established what a stopped saga's step did, so the saga is no longer
	/// waiting on a human.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	/// <remarks>
	/// Balances <see cref="RecordSagaUnresumable"/> on the <c>dispatch.saga.stopped</c> gauge. The gauge
	/// counts what this process has seen, so a saga released in another process, or after a restart, is
	/// not subtracted here.
	/// </remarks>
	public static void RecordSagaUnresumableReleased(string sagaType)
	{
		var guarded = GuardSagaType(sagaType);
		if (StoppedSagaCounts.TryGetValue(guarded, out _))
		{
			_ = StoppedSagaCounts.AddOrUpdate(guarded, 0, static (_, v) => v > 0 ? v - 1 : 0);
		}
	}

	/// <summary>
	/// Records the duration of a saga from start to completion.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	/// <param name="durationMs">Duration in milliseconds.</param>
	public static void RecordSagaDuration(string sagaType, double durationMs)
	{
		SagaDurationHistogram.Record(durationMs, GetOrCreateTags(sagaType));
	}

	/// <summary>
	/// Records the duration of a saga handler execution.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	/// <param name="durationMs">Duration in milliseconds.</param>
	public static void RecordHandlerDuration(string sagaType, double durationMs)
	{
		SagaHandlerDurationHistogram.Record(durationMs, GetOrCreateTags(sagaType));
	}

	/// <summary>
	/// Increments the active saga count for the specified saga type.
	/// Use for manual contributions only; framework handler execution is already instrumented.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	public static void IncrementActive(string sagaType)
	{
		var guarded = GuardSagaType(sagaType);
		if (ActiveSagaCounts.Count < MaxCacheEntries || ActiveSagaCounts.ContainsKey(guarded))
		{
			ActiveSagaCounts.AddOrUpdate(guarded, 1, static (_, v) => v + 1);
		}
	}

	/// <summary>
	/// Decrements the active saga count for the specified saga type.
	/// Balance a manual contribution; do not decrement framework-instrumented handlers manually.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	public static void DecrementActive(string sagaType)
	{
		var guarded = GuardSagaType(sagaType);
		if (ActiveSagaCounts.TryGetValue(guarded, out _))
		{
			ActiveSagaCounts.AddOrUpdate(guarded, 0, static (_, v) => Math.Max(0, v - 1));
		}
	}

	/// <summary>
	/// Gets the current active saga count for the specified saga type.
	/// Primarily used for testing.
	/// </summary>
	/// <param name="sagaType">The short type name of the saga (not assembly-qualified).</param>
	/// <returns>The current active saga count, or 0 if not tracked.</returns>
	public static long GetActiveCount(string sagaType) =>
		ActiveSagaCounts.GetValueOrDefault(sagaType, 0);

	/// <summary>
	/// Resets all active saga counts to zero.
	/// Primarily used for testing.
	/// </summary>
	public static void ResetActiveCounts() =>
		ActiveSagaCounts.Clear();

	/// <summary>
	/// Guards the saga type string against unbounded cardinality.
	/// Returns the original value if within the limit, otherwise returns overflow sentinel.
	/// </summary>
	private static string GuardSagaType(string? sagaType)
	{
		if (sagaType is null)
		{
			return OverflowSagaType;
		}

		// Fast path: already tracked
		if (KnownSagaTypes.ContainsKey(sagaType))
		{
			return sagaType;
		}

		// Check cardinality limit before adding
		if (KnownSagaTypes.Count >= MaxSagaTypeCardinality)
		{
			return OverflowSagaType;
		}

		KnownSagaTypes.TryAdd(sagaType, 0);
		return sagaType;
	}

	/// <summary>
	/// Gets or creates a cached tag list for the given saga type.
	/// Avoids per-call allocation of tag arrays.
	/// </summary>
	private static KeyValuePair<string, object?>[] GetOrCreateTags(string sagaType)
	{
		var guardedType = GuardSagaType(sagaType);

		if (CachedTagLists.TryGetValue(guardedType, out var cached))
		{
			return cached;
		}

		var tags = new KeyValuePair<string, object?>[]
		{
			new("saga_type", guardedType),
		};

		if (CachedTagLists.Count < MaxCacheEntries)
		{
			return CachedTagLists.GetOrAdd(guardedType, tags);
		}

		return tags;
	}
}
