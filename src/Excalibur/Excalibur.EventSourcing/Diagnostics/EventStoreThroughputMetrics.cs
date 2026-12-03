// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.EventSourcing.Decorators;
using Excalibur.EventSourcing.Observability;

namespace Excalibur.EventSourcing.Diagnostics;

/// <summary>
/// Decorates an <see cref="IEventStore"/> with dedicated throughput metrics:
/// <c>events_appended</c> (observed newly committed events counter), <c>events_loaded</c> (counter),
/// <c>append_duration</c> (histogram), and <c>load_duration</c> (histogram).
/// </summary>
/// <remarks>
/// <para>
/// This decorator complements <see cref="TelemetryEventStore"/> by providing fine-grained
/// throughput counters that track returned stored rows and observed newly committed events.
/// Recognized retries and uncertain outcomes do not increment appended events; this is not a durable census.
/// For example, a single <c>AppendAsync</c> call that appends 5 events will increment
/// <c>events_appended</c> by 5.
/// </para>
/// <para>
/// Can be composed with <see cref="TelemetryEventStore"/> via decorator chaining.
/// </para>
/// </remarks>
public sealed class EventStoreThroughputMetrics : DelegatingEventStore
{
	private readonly Counter<long> _eventsAppendedCounter;
	private readonly Counter<long> _eventsLoadedCounter;
	private readonly Histogram<double> _appendDurationHistogram;
	private readonly Histogram<double> _loadDurationHistogram;
	private readonly string _providerName;
	private readonly TagCardinalityGuard _aggregateTypeGuard;

	/// <summary>
	/// Initializes a new instance of the <see cref="EventStoreThroughputMetrics"/> class.
	/// </summary>
	/// <param name="inner">The inner event store implementation to decorate.</param>
	/// <param name="meter">The meter for recording metrics.</param>
	/// <param name="providerName">The provider name for tagging (e.g., "sqlserver", "inmemory").</param>
	public EventStoreThroughputMetrics(
		IEventStore inner,
		Meter meter,
		string providerName)
		: base(inner)
	{
		ArgumentNullException.ThrowIfNull(meter);
		_providerName = providerName ?? throw new ArgumentNullException(nameof(providerName));
		_aggregateTypeGuard = new TagCardinalityGuard(maxCardinality: 128);

		_eventsAppendedCounter = meter.CreateCounter<long>(
			EventSourcingMetricNames.EventsAppended,
			"{event}",
			"Total number of events appended to event stores");

		_eventsLoadedCounter = meter.CreateCounter<long>(
			EventSourcingMetricNames.EventsLoaded,
			"{event}",
			"Total number of events loaded from event stores");

		_appendDurationHistogram = meter.CreateHistogram<double>(
			EventSourcingMetricNames.AppendDuration,
			"s",
			"Duration of event store append operations in seconds");

		_loadDurationHistogram = meter.CreateHistogram<double>(
			EventSourcingMetricNames.LoadDuration,
			"s",
			"Duration of event store load operations in seconds");
	}

	/// <inheritdoc />
	public override async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		var guardedType = GuardAggregateType(aggregateType);
		var sw = ValueStopwatch.StartNew();

		var result = await base.LoadAsync(aggregateId, aggregateType, cancellationToken)
			.ConfigureAwait(false);
		RecordLoad(guardedType, result, sw.Elapsed.TotalSeconds);
		return result;
	}

	/// <inheritdoc />
	public override async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		var guardedType = GuardAggregateType(aggregateType);
		var sw = ValueStopwatch.StartNew();

		var result = await base.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken)
			.ConfigureAwait(false);
		RecordLoad(guardedType, result, sw.Elapsed.TotalSeconds);
		return result;
	}

	/// <inheritdoc />
	public override async ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		var guardedType = GuardAggregateType(aggregateType);

		// Materialize to count events without consuming the enumerable
		var eventList = events as IReadOnlyCollection<EventData> ?? events.ToList();
		var sw = ValueStopwatch.StartNew();

		var result = await base.AppendAsync(aggregateId, aggregateType, eventList, expectedVersion, cancellationToken)
			.ConfigureAwait(false);
		RecordAppend(guardedType, result.Outcome == AppendOutcome.Committed ? eventList : null, sw.Elapsed.TotalSeconds);
		return result;
	}

	/// <inheritdoc />
	public override object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IEventStoreStreamReader))
		{
			return Inner.GetService(serviceType) is IEventStoreStreamReader reader
				? new ThroughputStreamReader(this, reader) : null;
		}
		return base.GetService(serviceType);
	}

	private sealed class ThroughputStreamReader(EventStoreThroughputMetrics owner, IEventStoreStreamReader inner) : IEventStoreStreamReader
	{
		// Head observations load no event payloads. Operation telemetry owns their count/duration.
		public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, CancellationToken cancellationToken) =>
			inner.GetHeadAsync(tenant, aggregateId, aggregateType, cancellationToken);

		public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
		{
			var guardedType = owner.GuardAggregateType(aggregateType);
			var sw = ValueStopwatch.StartNew();
			var result = await inner.LoadPageAsync(tenant, aggregateId, aggregateType, afterVersion, maxCount, cancellationToken).ConfigureAwait(false);
			owner.RecordLoad(guardedType, result, sw.Elapsed.TotalSeconds);
			return result;
		}
	}

	private string GuardAggregateType(string aggregateType)
	{
		try { return _aggregateTypeGuard.Guard(aggregateType); } catch (Exception) { return string.Empty; }
	}

	private void RecordLoad(string guardedType, IReadOnlyList<StoredEvent> events, double durationSeconds)
	{
		var tags = new TagList
		{
			{ EventSourcingTags.Provider, _providerName },
			{ EventSourcingTags.AggregateType, guardedType },
		};

		try { _eventsLoadedCounter.Add(events.Count, tags); } catch (Exception) { }
		try { _loadDurationHistogram.Record(durationSeconds, tags); } catch (Exception) { }
	}

	private void RecordAppend(string guardedType, IReadOnlyCollection<EventData>? events, double durationSeconds)
	{
		var tags = new TagList
		{
			{ EventSourcingTags.Provider, _providerName },
			{ EventSourcingTags.AggregateType, guardedType },
		};

		try { _eventsAppendedCounter.Add(events?.Count ?? 0, tags); } catch (Exception) { }
		try { _appendDurationHistogram.Record(durationSeconds, tags); } catch (Exception) { }
	}
}
