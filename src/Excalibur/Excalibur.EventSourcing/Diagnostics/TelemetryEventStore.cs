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
/// Decorates an <see cref="IEventStore"/> with OpenTelemetry metrics and distributed tracing.
/// Records operation counts and durations for all event store operations.
/// </summary>
/// <remarks>
/// <para>
/// Follows the <c>TelemetryLeaderElection</c> pattern:
/// a wrapping decorator that instruments an existing <see cref="IEventStore"/> implementation
/// without requiring modification of the underlying provider.
/// </para>
/// <para>
/// Two metrics are recorded:
/// <list type="bullet">
/// <item><description><c>excalibur.eventsourcing.eventstore.operations</c> -- Counter of store operations</description></item>
/// <item><description><c>excalibur.eventsourcing.eventstore.duration</c> -- Histogram of operation durations in seconds</description></item>
/// </list>
/// </para>
/// </remarks>
public sealed class TelemetryEventStore : DelegatingEventStore
{
	private readonly Counter<long> _operationsCounter;
	private readonly Histogram<double> _durationHistogram;
	private readonly ActivitySource _activitySource;
	private readonly string _providerName;
	private readonly TagCardinalityGuard _aggregateTypeGuard;
	private readonly TagCardinalityGuard _aggregateIdGuard;
	private readonly TagCardinalityGuard _exceptionTypeGuard;

	/// <summary>
	/// Initializes a new instance of the <see cref="TelemetryEventStore"/> class.
	/// </summary>
	/// <param name="inner">The inner event store implementation to decorate.</param>
	/// <param name="meter">The meter for recording metrics.</param>
	/// <param name="activitySource">The activity source for distributed tracing.</param>
	/// <param name="providerName">The provider name for tagging (e.g., "sqlserver", "inmemory").</param>
	public TelemetryEventStore(
		IEventStore inner,
		Meter meter,
		ActivitySource activitySource,
		string providerName)
		: base(inner)
	{
		ArgumentNullException.ThrowIfNull(meter);
		_activitySource = activitySource ?? throw new ArgumentNullException(nameof(activitySource));
		_providerName = providerName ?? throw new ArgumentNullException(nameof(providerName));
		_aggregateTypeGuard = new TagCardinalityGuard(maxCardinality: 128);
		_aggregateIdGuard = new TagCardinalityGuard(maxCardinality: 128);
		_exceptionTypeGuard = new TagCardinalityGuard(maxCardinality: 50);

		_operationsCounter = meter.CreateCounter<long>(
			EventSourcingMetricNames.EventStoreOperations,
			"{operation}",
			"Number of event store operations");

		_durationHistogram = meter.CreateHistogram<double>(
			EventSourcingMetricNames.EventStoreDuration,
			"s",
			"Duration of event store operations in seconds");
	}

	/// <inheritdoc />
	public override async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		var guardedType = Guard(_aggregateTypeGuard, aggregateType);
		var previousActivity = Activity.Current;
		var activity = StartActivity(EventSourcingActivities.Load, aggregateId, guardedType, previousActivity);

		var sw = ValueStopwatch.StartNew();
		try
		{
			var result = await base.LoadAsync(aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
			RecordSuccess("load", guardedType, sw);
			try { activity?.SetTag(EventSourcingTags.EventCount, result.Count); } catch (Exception) { }
			return result;
		}
		catch (Exception ex)
		{
			RecordFailure("load", guardedType, sw, activity, ex);
			throw;
		}
		finally
		{
			StopActivity(activity, previousActivity);
		}
	}

	/// <inheritdoc />
	public override async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		var guardedType = Guard(_aggregateTypeGuard, aggregateType);
		var previousActivity = Activity.Current;
		var activity = StartActivity(EventSourcingActivities.Load, aggregateId, guardedType, previousActivity);
		activity?.SetTag(EventSourcingTags.FromVersion, fromVersion);

		var sw = ValueStopwatch.StartNew();
		try
		{
			var result = await base.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken).ConfigureAwait(false);
			RecordSuccess("load", guardedType, sw);
			try { activity?.SetTag(EventSourcingTags.EventCount, result.Count); } catch (Exception) { }
			return result;
		}
		catch (Exception ex)
		{
			RecordFailure("load", guardedType, sw, activity, ex);
			throw;
		}
		finally
		{
			StopActivity(activity, previousActivity);
		}
	}

	/// <inheritdoc />
	public override async ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		var guardedType = Guard(_aggregateTypeGuard, aggregateType);
		var previousActivity = Activity.Current;
		var activity = StartActivity(EventSourcingActivities.Append, aggregateId, guardedType, previousActivity);
		activity?.SetTag(EventSourcingTags.ExpectedVersion, expectedVersion);

		var sw = ValueStopwatch.StartNew();
		try
		{
			var result = await base.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken).ConfigureAwait(false);
			var outcome = result.Outcome switch
			{
				AppendOutcome.Committed or AppendOutcome.AlreadyCommitted => EventSourcingTagValues.Success,
				AppendOutcome.ConcurrencyConflict => EventSourcingTagValues.ConcurrencyConflict,
				AppendOutcome.Unknown => "unknown",
				_ => EventSourcingTagValues.Failure,
			};
			RecordResult("append", guardedType, sw, outcome);
			activity?.SetTag(EventSourcingTags.OperationResult, outcome);
			if (!result.Success)
			{
				activity?.SetStatus(ActivityStatusCode.Error);
			}
			return result;
		}
		catch (Exception ex)
		{
			RecordFailure("append", guardedType, sw, activity, ex);
			throw;
		}
		finally
		{
			StopActivity(activity, previousActivity);
		}
	}

	/// <inheritdoc />
	public override object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IEventStoreStreamReader))
		{
			return Inner.GetService(serviceType) is IEventStoreStreamReader reader
				? new TelemetryStreamReader(this, reader) : null;
		}
		return base.GetService(serviceType);
	}

	private sealed class TelemetryStreamReader(TelemetryEventStore owner, IEventStoreStreamReader inner) : IEventStoreStreamReader
	{
		public async ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, CancellationToken cancellationToken)
		{
			var guardedType = Guard(owner._aggregateTypeGuard, aggregateType);
			var previousActivity = Activity.Current;
			var activity = owner.StartActivity("EventStore.GetHead", aggregateId, guardedType, previousActivity);
			var sw = ValueStopwatch.StartNew();
			try
			{
				var result = await inner.GetHeadAsync(tenant, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
				owner.RecordSuccess("get_head", guardedType, sw);
				return result;
			}
			catch (Exception ex)
			{
				owner.RecordFailure("get_head", guardedType, sw, activity, ex);
				throw;
			}
			finally { StopActivity(activity, previousActivity); }
		}

		public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
		{
			var guardedType = Guard(owner._aggregateTypeGuard, aggregateType);
			var previousActivity = Activity.Current;
			var activity = owner.StartActivity("EventStore.LoadPage", aggregateId, guardedType, previousActivity);
			activity?.SetTag(EventSourcingTags.FromVersion, afterVersion);
			var sw = ValueStopwatch.StartNew();
			try
			{
				var result = await inner.LoadPageAsync(tenant, aggregateId, aggregateType, afterVersion, maxCount, cancellationToken).ConfigureAwait(false);
				owner.RecordSuccess("load_page", guardedType, sw);
				try { activity?.SetTag(EventSourcingTags.EventCount, result.Count); } catch (Exception) { }
				return result;
			}
			catch (Exception ex)
			{
				owner.RecordFailure("load_page", guardedType, sw, activity, ex);
				throw;
			}
			finally { StopActivity(activity, previousActivity); }
		}
	}

	private void RecordSuccess(string operation, string? aggregateType, ValueStopwatch sw) =>
		RecordResult(operation, aggregateType, sw, EventSourcingTagValues.Success);

	private void RecordResult(string operation, string? aggregateType, ValueStopwatch sw, string outcome)
	{
		var tags = new TagList
		{
			{ EventSourcingTags.Operation, operation },
			{ EventSourcingTags.Provider, _providerName },
			{ EventSourcingTags.OperationResult, outcome },
		};

		if (aggregateType is not null)
		{
			tags.Add(EventSourcingTags.AggregateType, aggregateType);
		}

		// Instrument callbacks are consumer code; one failing instrument must not suppress the other.
		try { _operationsCounter.Add(1, tags); } catch (Exception) { }
		try { _durationHistogram.Record(sw.Elapsed.TotalSeconds, tags); } catch (Exception) { }
	}

	private void RecordFailure(string operation, string? aggregateType, ValueStopwatch sw, Activity? activity, Exception ex)
	{
		try
		{
			var guardedExceptionType = Guard(_exceptionTypeGuard, ex.GetType().FullName);
			activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
			activity?.SetTag(EventSourcingTags.ExceptionType, guardedExceptionType);
		}
		catch (Exception) { }
		RecordResult(operation, aggregateType, sw, EventSourcingTagValues.Failure);
	}

	// Diagnostics are observational. Never log these failures recursively through another listener.
	private static string Guard(TagCardinalityGuard guard, string? value)
	{
		try { return guard.Guard(value); } catch (Exception) { return string.Empty; }
	}

	private Activity? StartActivity(string name, string aggregateId, string guardedType, Activity? previous)
	{
		Activity? activity = null;
		try
		{
			// Retain ownership before Start invokes callbacks or changes the ambient activity.
			activity = _activitySource.CreateActivity(name, ActivityKind.Internal);
			activity?.Start();
			SetActivityTags(activity, Guard(_aggregateIdGuard, aggregateId), guardedType);
			return activity;
		}
		catch (Exception)
		{
			StopActivity(activity, previous);
			return null;
		}
	}

	private static void StopActivity(Activity? activity, Activity? previous)
	{
		try { activity?.Dispose(); } catch (Exception) { }
		// Stop marks the activity stopped before notifying listeners. A second Dispose cannot
		// repair the ambient state if the first notification threw, so restore it independently.
		try { Activity.Current = previous; } catch (Exception) { }
	}

	private void SetActivityTags(Activity? activity, string aggregateId, string guardedType)
	{
		if (activity is not null)
		{
			_ = activity.SetTag(EventSourcingTags.AggregateId, aggregateId);
			_ = activity.SetTag(EventSourcingTags.AggregateType, guardedType);
			_ = activity.SetTag(EventSourcingTags.Provider, _providerName);
		}
	}
}
