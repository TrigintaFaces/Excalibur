// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MR = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Cron timer transport adapter that generates synthetic messages on a schedule.
/// </summary>
/// <remarks>
/// <para>
/// This is a <strong> trigger-only </strong> transport that fires messages according to a cron expression. Unlike other transport adapters
/// that receive messages from external systems, this adapter generates synthetic <see cref="CronTimerTriggerMessage" /> instances at
/// scheduled intervals.
/// </para>
/// <para> Key characteristics:
/// <list type="bullet">
/// <item> <see cref="SendAsync" /> is a no-op since this is a receive-only transport </item>
/// <item> Messages are generated internally based on the configured cron expression </item>
/// <item> Supports 5-field and 6-field (with seconds) cron expressions via <see cref="ICronScheduler" /> </item>
/// <item> TimeZone-aware scheduling with configurable overlap prevention </item>
/// </list>
/// </para>
/// <para> Implements <see cref="ITransportHealthChecker" /> for integration with ASP.NET Core health checks and the <see cref="MultiTransportHealthCheck" />. </para>
/// </remarks>
public sealed partial class CronTimerTransportAdapter : ITransportAdapter, ITransportAdapterLifecycle, ITransportHealthChecker, ITransportHealthMetrics, IAsyncDisposable
{
	/// <summary>
	/// The default transport name for cron timer adapters.
	/// </summary>
	public const string DefaultName = "CronTimer";

	/// <summary>
	/// The transport type identifier.
	/// </summary>
	public const string TransportTypeName = "crontimer";

	private readonly ILogger<CronTimerTransportAdapter> _logger;
	private readonly ICronScheduler _cronScheduler;
	private readonly IServiceProvider _serviceProvider;
	private readonly TransportMeter? _meter;
	private readonly CronTimerTransportAdapterOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly SemaphoreSlim _executionLock = new(1, 1);

	private ICronExpression? _cronExpression;
	private CancellationTokenSource? _timerCts;
	private Task? _timerTask;
	private IDispatcher? _dispatcher;
	private volatile bool _disposed;

	// Health check and metrics tracking
	private long _totalTriggers;

	private long _successfulTriggers;
	private long _failedTriggers;
	private long _skippedOverlapTriggers;
	private long _catchUpTriggers;
	private DateTimeOffset _lastTriggerTime;
	private DateTimeOffset? _nextScheduledTrigger;
	// MinValue means "no health check has completed yet" -- it must not read as a recent check.
	private DateTimeOffset _lastHealthCheck = DateTimeOffset.MinValue;
	private TransportHealthStatus _lastStatus = TransportHealthStatus.Unknown;

	/// <summary>
	/// Initializes a new instance of the <see cref="CronTimerTransportAdapter" /> class.
	/// </summary>
	/// <param name="logger"> The logger instance. </param>
	/// <param name="cronScheduler"> The cron scheduler for parsing expressions. </param>
	/// <param name="serviceProvider"> The service provider for resolving dependencies. </param>
	/// <param name="options"> The adapter options. </param>
	public CronTimerTransportAdapter(
		ILogger<CronTimerTransportAdapter> logger,
		ICronScheduler cronScheduler,
		IServiceProvider serviceProvider,
		CronTimerTransportAdapterOptions options)
	{
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_cronScheduler = cronScheduler ?? throw new ArgumentNullException(nameof(cronScheduler));
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
		_meter = serviceProvider.GetService<TransportMeter>();
		_options = options ?? throw new ArgumentNullException(nameof(options));

		// Resolve the clock from DI when available so the timer loop is deterministically
		// testable (a fake TimeProvider drives both "now" and Task.Delay). Falls back to the
		// system clock when no TimeProvider is registered.
		_timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

		if (string.IsNullOrWhiteSpace(options.CronExpression))
		{
			throw new ArgumentException(
				Resources.CronTimerTransportAdapter_CronExpressionIsRequired,
				nameof(options));
		}
	}

	/// <inheritdoc />
	public string Name => _options.Name ?? DefaultName;

	/// <inheritdoc />
	public string TransportType => TransportTypeName;

	/// <inheritdoc />
	public bool IsRunning { get; private set; }

	/// <inheritdoc />
	public Task<IMessageResult> ReceiveAsync(
		object transportMessage,
		IDispatcher dispatcher,
		CancellationToken cancellationToken) =>
		ReceiveAsync(transportMessage, dispatcher, suppliedMessageId: null, cancellationToken);

	/// <summary>
	/// Receives a trigger under an identity YOU supply, so two instances can agree on one occurrence.
	/// </summary>
	/// <param name="transportMessage">The trigger message to receive.</param>
	/// <param name="dispatcher">The dispatcher to hand the trigger to.</param>
	/// <param name="suppliedMessageId">
	/// The identity of this delivery. When <see langword="null"/>, a fresh one is generated.
	/// </param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The result of message processing.</returns>
	/// <remarks>
	/// <para>
	/// The adapter's own timer loop passes an identity derived from the timer name and the occurrence
	/// instant, which is what lets a deduplicating consumer recognise one scheduled firing. Leader
	/// election is optional in this framework, so the ordinary production shape is several instances each
	/// running this adapter; a minted identity gave the same occurrence a different identity per instance,
	/// and a job that sends a mail or charges a card then ran once per instance with nothing able to
	/// collapse the duplicates.
	/// </para>
	/// <para>
	/// A direct caller supplying nothing still gets a fresh identity, which is correct for an ad-hoc
	/// delivery representing no particular occurrence.
	/// </para>
	/// </remarks>
	public Task<IMessageResult> ReceiveAsync(
		object transportMessage,
		IDispatcher dispatcher,
		string? suppliedMessageId,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(transportMessage);
		ArgumentNullException.ThrowIfNull(dispatcher);

		if (!IsRunning)
		{
			return Task.FromResult<IMessageResult>(MR.Failed(new MessageProblemDetails
			{
				Type = "urn:dispatch:transport:not-running",
				Title = "Transport Not Running",
				ErrorCode = 10001,
				Status = 503,
				Detail = "The cron timer transport adapter is not running",
				Instance = $"crontimer-adapter-{Guid.NewGuid()}",
			}));
		}

		if (transportMessage is not CronTimerTriggerMessage message)
		{
			return Task.FromResult<IMessageResult>(MR.Failed(new MessageProblemDetails
			{
				Type = "urn:dispatch:transport:invalid-message-type",
				Title = "Invalid Message Type",
				ErrorCode = 10002,
				Status = 400,
				Detail = $"Expected CronTimerTriggerMessage but received {transportMessage.GetType().Name}",
				Instance = $"crontimer-adapter-{Guid.NewGuid()}",
			}));
		}

		return ProcessTriggerMessageAsync(message, dispatcher, suppliedMessageId, cancellationToken);
	}

	/// <inheritdoc />
	public Task SendAsync(
		IDispatchMessage message,
		string destination,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		// Cron timer is a trigger-only transport - SendAsync is a no-op
		LogSendAsyncNotSupported();
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		if (IsRunning)
		{
			return;
		}

		LogStarting();

		// Resolve dispatcher from DI for routing triggered messages
		_dispatcher ??= _serviceProvider.GetRequiredService<IDispatcher>();

		// Parse the cron expression
		_cronExpression = _cronScheduler.Parse(_options.CronExpression, _options.TimeZone);

		IsRunning = true;

		_timerCts?.Dispose();
		_timerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

		// Record transport start metrics
		_meter?.RecordTransportStarted(Name, TransportType);
		_meter?.UpdateTransportState(Name, TransportType, isConnected: true);

		// Fire immediately on startup if configured. This completes BEFORE the timer loop is launched,
		// so the startup trigger and the loop's first scheduled fire are ordered rather than racing:
		// with overlap prevention disabled the two would otherwise be free to run at once, which is not
		// the behaviour the overlap setting describes.
		if (_options.RunOnStartup && _dispatcher != null)
		{
			await TriggerExecutionAsync(_timerCts.Token).ConfigureAwait(false);
		}

		// Start the timer loop
		_timerTask = RunTimerLoopAsync(_timerCts.Token);
	}

	/// <inheritdoc />
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		if (!IsRunning)
		{
			return;
		}

		LogStopping();
		IsRunning = false;

		// Record transport stop metrics
		_meter?.RecordTransportStopped(Name, TransportType);
		_meter?.UpdateTransportState(Name, TransportType, isConnected: false);

		await (_timerCts?.CancelAsync() ?? Task.CompletedTask).ConfigureAwait(false);

		if (_timerTask is not null)
		{
			try
			{
				await _timerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				// Expected during cancellation
			}
		}

		_timerTask = null;
		_timerCts?.Dispose();
		_timerCts = null;
	}

	#region ITransportHealthChecker Implementation

	/// <inheritdoc />
	string ITransportHealthChecker.Name => Name;

	/// <inheritdoc />
	string ITransportHealthChecker.TransportType => TransportType;

	/// <inheritdoc />
	TransportHealthCheckCategory ITransportHealthChecker.Categories =>
		TransportHealthCheckCategory.Connectivity | TransportHealthCheckCategory.Configuration;

	/// <inheritdoc />
	public Task<TransportHealthCheckResult> CheckHealthAsync(
		TransportHealthCheckContext context,
		CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();

		var data = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["CronExpression"] = _options.CronExpression,
			["TimeZone"] = _options.TimeZone.Id,
			["TotalTriggers"] = _totalTriggers,
			["SuccessfulTriggers"] = _successfulTriggers,
			["FailedTriggers"] = _failedTriggers,
			["SkippedOverlapTriggers"] = _skippedOverlapTriggers,
			["CatchUpTriggers"] = _catchUpTriggers,
			["PreventOverlap"] = _options.PreventOverlap,
			["RunOnStartup"] = _options.RunOnStartup,
			["CatchUpPolicy"] = _options.CatchUpPolicy.ToString(),
		};

		if (_lastTriggerTime != default)
		{
			data["LastTriggerTime"] = _lastTriggerTime.ToString("O");
		}

		if (_nextScheduledTrigger.HasValue)
		{
			data["NextScheduledTrigger"] = _nextScheduledTrigger.Value.ToString("O");
		}

		TransportHealthCheckResult result;

		if (!IsRunning)
		{
			result = TransportHealthCheckResult.Unhealthy(
				"Cron timer transport adapter is not running",
				context.RequestedCategories,
				stopwatch.Elapsed,
				data);
		}
		else if (_failedTriggers > 0 && _failedTriggers > _successfulTriggers / 5)
		{
			// More than 20% failures - degraded
			result = TransportHealthCheckResult.Degraded(
				$"Cron timer has elevated failure rate: {_failedTriggers}/{_totalTriggers}",
				context.RequestedCategories,
				stopwatch.Elapsed,
				data);
		}
		else
		{
			result = TransportHealthCheckResult.Healthy(
				$"Cron timer transport is healthy, next trigger: {_nextScheduledTrigger?.ToString("O") ?? "calculating..."}",
				context.RequestedCategories,
				stopwatch.Elapsed,
				data);
		}

		_lastHealthCheck = _timeProvider.GetUtcNow();
		_lastStatus = result.Status;

		return Task.FromResult(result);
	}

	/// <inheritdoc />
	public Task<TransportHealthCheckResult> CheckQuickHealthAsync(CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();

		var status = IsRunning
			? TransportHealthStatus.Healthy
			: TransportHealthStatus.Unhealthy;

		var description = IsRunning
			? "Cron timer transport adapter is running"
			: "Cron timer transport adapter is not running";

		var result = new TransportHealthCheckResult(
			status,
			description,
			TransportHealthCheckCategory.Connectivity,
			stopwatch.Elapsed);

		_lastHealthCheck = _timeProvider.GetUtcNow();
		_lastStatus = status;

		return Task.FromResult(result);
	}

	/// <inheritdoc />
	public Task<TransportHealthMetrics> GetHealthMetricsAsync(CancellationToken cancellationToken)
	{
		var successRate = _totalTriggers > 0
			? (double)_successfulTriggers / _totalTriggers
			: 1.0;

		var metrics = new TransportHealthMetrics(
			lastCheckTimestamp: _lastHealthCheck,
			lastStatus: _lastStatus,
			consecutiveFailures: IsRunning ? 0 : 1,
			totalChecks: 1,
			successRate: successRate,
			averageCheckDuration: TimeSpan.FromMilliseconds(1),
			customMetrics: new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["TotalTriggers"] = _totalTriggers,
				["SuccessfulTriggers"] = _successfulTriggers,
				["FailedTriggers"] = _failedTriggers,
				["SkippedOverlapTriggers"] = _skippedOverlapTriggers,
				["CatchUpTriggers"] = _catchUpTriggers,
				["CronExpression"] = _options.CronExpression,
			});

		return Task.FromResult(metrics);
	}

	#endregion ITransportHealthChecker Implementation

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		try
		{
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await StopAsync(cts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
		{
			// Expected during cancellation
		}
		catch (ObjectDisposedException)
		{
			// Expected if resources already disposed
		}

		// Clean up metrics tracking
		_meter?.RemoveTransport(Name);

		_executionLock.Dispose();
		GC.SuppressFinalize(this);
	}

	private async Task RunTimerLoopAsync(CancellationToken cancellationToken)
	{
		// The loop task is awaited only by StopAsync, so a host that tears down without a clean stop
		// would never observe a fault escaping the per-iteration handling in the loop. Reporting it here
		// keeps the failure visible and leaves the task completed rather than faulted.
		try
		{
			await RunTimerLoopCoreAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			LogTimerExecutionFailed(Name, ex);
			_meter?.RecordError(Name, TransportType, "timer_loop_error");
		}
	}

	private async Task RunTimerLoopCoreAsync(CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested && IsRunning)
		{
			try
			{
				var now = _timeProvider.GetUtcNow();
				var nextOccurrence = _cronExpression?.GetNextOccurrenceUtc(now);

				if (!nextOccurrence.HasValue)
				{
					// No more occurrences - stop the timer
					_nextScheduledTrigger = null;
					break;
				}

				_nextScheduledTrigger = nextOccurrence.Value;
				LogNextOccurrence(Name, nextOccurrence.Value);

				var delay = nextOccurrence.Value - now;
				if (delay > TimeSpan.Zero)
				{
					await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
				}

				await TriggerExecutionAsync(nextOccurrence.Value, cancellationToken).ConfigureAwait(false);

				// Catch-up: occurrences may have elapsed while the execution above was running,
				// or while the host was paused and Task.Delay over-slept. Depending on the
				// configured policy, fire the missed occurrences (bounded) instead of silently
				// dropping them (the default Skip policy preserves the drop-and-resume behavior).
				if (_options.CatchUpPolicy != CronTimerCatchUpPolicy.Skip)
				{
					await ProcessCatchUpAsync(nextOccurrence.Value, cancellationToken).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				// Expected during shutdown
				break;
			}
			catch (Exception ex)
			{
				LogTimerExecutionFailed(Name, ex);
				_meter?.RecordError(Name, TransportType, "timer_loop_error");

				// Brief delay before retrying to prevent tight loop on persistent errors
				try
				{
					await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					break;
				}
			}
		}
	}

	private Task TriggerExecutionAsync(CancellationToken cancellationToken) =>
		TriggerExecutionAsync(occurrenceTimeUtc: null, cancellationToken);

	private async Task TriggerExecutionAsync(DateTimeOffset? occurrenceTimeUtc, CancellationToken cancellationToken)
	{
		if (_dispatcher == null)
		{
			return;
		}

		// Handle overlap prevention
		if (_options.PreventOverlap)
		{
			if (!await _executionLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
			{
				LogSkippingOverlap(Name);
				_ = Interlocked.Increment(ref _skippedOverlapTriggers);
				return;
			}
		}
		else
		{
			await _executionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		}

		try
		{
			// For catch-up fires the scheduled occurrence time is the meaningful trigger time;
			// for a normal fire use the current clock reading.
			var triggerTime = occurrenceTimeUtc ?? _timeProvider.GetUtcNow();
			_lastTriggerTime = triggerTime;

			_ = Interlocked.Increment(ref _totalTriggers);
			LogTimerFired(Name, triggerTime);

			// Use factory if provided (for typed messages), otherwise create default
			var triggerMessage = _options.MessageFactory?.Invoke(
									 Name,
									 _options.CronExpression,
									 triggerTime,
									 _options.TimeZone.Id)
								 ?? new CronTimerTriggerMessage
								 {
									 TimerName = Name,
									 CronExpression = _options.CronExpression,
									 TriggerTimeUtc = triggerTime,
									 TimeZone = _options.TimeZone.Id,
								 };

			// DERIVED FROM THE OCCURRENCE, NOT MINTED, and this is the multi-instance case. Leader election
			// is optional here, so the ordinary production shape is several instances each running this
			// adapter. Minting an identity per firing gave the SAME scheduled occurrence a different identity
			// on every instance, so nothing downstream could collapse them: a job that sends a mail or
			// charges a card ran once per instance, and an idempotency filter keyed on the message identity
			// was structurally unable to help. The timer name and the occurrence instant are what make two
			// instances agree they are looking at one firing.
			//
			// Round-tripped through "O" so the identity does not vary with the host's culture.
			var occurrenceId = OccurrenceIdentity(Name, triggerTime);

			_ = await ReceiveAsync(triggerMessage, _dispatcher, occurrenceId, cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			_ = _executionLock.Release();
		}
	}

	/// <summary>
	/// Fires (or accounts for) scheduled occurrences that elapsed between the occurrence just
	/// handled and the current time, according to the configured <see cref="CronTimerCatchUpPolicy"/>.
	/// The number of catch-up fires is bounded by <see cref="CronTimerTransportAdapterOptions.MaxCatchUpOccurrences"/>
	/// to avoid a thundering herd after a long pause.
	/// </summary>
	private async Task ProcessCatchUpAsync(DateTimeOffset lastHandledOccurrenceUtc, CancellationToken cancellationToken)
	{
		if (_cronExpression is null)
		{
			return;
		}

		var now = _timeProvider.GetUtcNow();

		// Occurrences strictly after the one just handled, up to and including now.
		var missed = _cronExpression
			.GetOccurrencesBetween(lastHandledOccurrenceUtc, now)
			.Where(occurrence => occurrence > lastHandledOccurrenceUtc && occurrence <= now)
			.ToList();

		if (missed.Count == 0)
		{
			return;
		}

		// FireOnce fires a single make-up for the most recent missed occurrence; FireAll fires
		// every missed occurrence up to the configured bound.
		var fireCount = _options.CatchUpPolicy switch
		{
			CronTimerCatchUpPolicy.FireOnce => 1,
			CronTimerCatchUpPolicy.FireAll => Math.Min(missed.Count, Math.Max(0, _options.MaxCatchUpOccurrences)),
			_ => 0,
		};

		LogCatchUp(Name, missed.Count, fireCount, _options.CatchUpPolicy.ToString());

		if (fireCount == 0)
		{
			return;
		}

		// FireAll replays the oldest missed occurrences first; FireOnce replays only the latest.
		var startIndex = _options.CatchUpPolicy == CronTimerCatchUpPolicy.FireOnce
			? missed.Count - 1
			: 0;

		for (var i = startIndex; i < missed.Count && (i - startIndex) < fireCount; i++)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				break;
			}

			_ = Interlocked.Increment(ref _catchUpTriggers);
			await TriggerExecutionAsync(missed[i], cancellationToken).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Derives the identity of one scheduled occurrence, so separate instances agree on it.
	/// </summary>
	/// <param name="timerName">The timer's name.</param>
	/// <param name="occurrence">The instant the schedule fired for.</param>
	/// <returns>An identity that is equal for the same timer and occurrence, on any host.</returns>
	/// <remarks>
	/// <para>
	/// Internal so it can be asserted directly: the whole value of this identity is that two processes
	/// computing it independently get the same answer, and that is a property of the FORMULA rather than of
	/// any one delivery.
	/// </para>
	/// <para>
	/// Normalised to UTC and formatted round-trip, because a host in another time zone or culture must
	/// produce the identical string -- an identity that varies with the host defeats the only reason it
	/// exists.
	/// </para>
	/// </remarks>
	internal static string OccurrenceIdentity(string timerName, DateTimeOffset occurrence) =>
		FormattableString.Invariant($"{timerName}:{occurrence.ToUniversalTime():O}");

	private async Task<IMessageResult> ProcessTriggerMessageAsync(
		CronTimerTriggerMessage message,
		IDispatcher dispatcher,
		string? suppliedMessageId,
		CancellationToken cancellationToken)
	{
		// A SUPPLIED IDENTITY WINS. The adapter's own firing loop derives one from the occurrence so that
		// two instances firing the same schedule agree; a direct caller that supplies nothing still gets a
		// fresh one, which is right for an ad-hoc delivery that represents no particular occurrence.
		var messageId = suppliedMessageId ?? Guid.NewGuid().ToString();
		var stopwatch = ValueStopwatch.StartNew();

		try
		{
			// DELIBERATELY NOT the inbound-receive context the broker adapters build, and the two terms
			// missing from it are missing on purpose. Recorded here because the next sweep will otherwise
			// read this adapter and the in-memory one as one cluster and get this one wrong.
			//
			// No ambient tenant fallback. A trigger is SELF-GENERATED: there is no sender and no wire, so
			// the ambient tenant here is whatever async flow the firing loop happens to sit in -- the
			// hosted service's own, an accident of where it was started. Stamping that would attribute a
			// tenant to a message that has none, which is the fabrication the fallback exists to avoid.
			// A schedule that is per-tenant carries its tenant in its own registration, not in the
			// timer's call stack.
			//
			// No inbound MessageDirection. The trigger did not arrive from outside the process, so
			// middleware that verifies or refuses inbound traffic must not apply to it. Marking it inbound
			// is the statement that would be false.
			var context = new MessageContext(message, _serviceProvider)
			{
				MessageId = messageId,
			};
			context.SetMessageType(MessageNameHelper.GetName(typeof(CronTimerTriggerMessage)));
			context.SetReceivedTimestampUtc(_timeProvider.GetUtcNow());

			var result = await dispatcher.DispatchAsync(message, context, cancellationToken).ConfigureAwait(false);

			_meter?.RecordOperationDuration(TransportType, TransportMeter.Receive, stopwatch.Elapsed);
			_ = Interlocked.Increment(ref _successfulTriggers);

			return result;
		}
		catch (Exception ex)
		{
			LogTimerExecutionFailed(Name, ex);
			_meter?.RecordError(Name, TransportType, "processing_failed");
			_meter?.RecordOperationDuration(TransportType, TransportMeter.Receive, stopwatch.Elapsed, "processing_failed");
			_ = Interlocked.Increment(ref _failedTriggers);

			return MR.Failed(new MessageProblemDetails
			{
				Type = "urn:dispatch:transport:processing-failed",
				Title = "Message Processing Failed",
				ErrorCode = 10003,
				Status = 500,
				Detail = ex.Message,
				Instance = $"message-{messageId}",
			});
		}
	}

	// Source-generated logging methods
	[LoggerMessage(DeliveryEventId.CronTimerTransportStarted, LogLevel.Information,
		"Starting cron timer transport adapter")]
	private partial void LogStarting();

	[LoggerMessage(DeliveryEventId.CronTimerTransportStopped, LogLevel.Information,
		"Stopping cron timer transport adapter")]
	private partial void LogStopping();

	[LoggerMessage(DeliveryEventId.CronTimerFired, LogLevel.Debug,
		"Cron timer '{Name}' fired at {TriggerTime}")]
	private partial void LogTimerFired(string name, DateTimeOffset triggerTime);

	[LoggerMessage(DeliveryEventId.CronTimerNextOccurrence, LogLevel.Debug,
		"Next occurrence for '{Name}' scheduled at {NextTime}")]
	private partial void LogNextOccurrence(string name, DateTimeOffset nextTime);

	[LoggerMessage(DeliveryEventId.CronTimerExecutionFailed, LogLevel.Error,
		"Cron timer execution failed for '{Name}'")]
	private partial void LogTimerExecutionFailed(string name, Exception ex);

	[LoggerMessage(DeliveryEventId.CronTimerSkippingOverlap, LogLevel.Warning,
		"Skipping overlapping execution for cron timer '{Name}'")]
	private partial void LogSkippingOverlap(string name);

	[LoggerMessage(DeliveryEventId.CronTimerCatchUp, LogLevel.Information,
		"Cron timer '{Name}' detected {MissedCount} missed occurrence(s); firing {FiredCount} using catch-up policy {CatchUpPolicy}")]
	private partial void LogCatchUp(string name, int missedCount, int firedCount, string catchUpPolicy);

	[LoggerMessage(DeliveryEventId.CronTimerSendNotSupported, LogLevel.Debug,
		"SendAsync called on cron timer adapter - this is a no-op for trigger-only transports")]
	private partial void LogSendAsyncNotSupported();
}

/// <summary>
/// Configuration options for the cron timer transport adapter.
/// </summary>
public sealed class CronTimerTransportAdapterOptions
{
	/// <summary>
	/// Gets or sets the name of this transport adapter instance.
	/// </summary>
	/// <value> The transport name. Default is "CronTimer". </value>
	public string? Name { get; set; }

	/// <summary>
	/// Gets or sets the cron expression for scheduling.
	/// </summary>
	/// <value> The cron expression string. </value>
	/// <remarks>
	/// Supports both 5-field (minute-level) and 6-field (second-level) cron expressions. Examples:
	/// <list type="bullet">
	/// <item> "0 * * * *" - Every hour at minute 0 </item>
	/// <item> "*/5 * * * *" - Every 5 minutes </item>
	/// <item> "0 0 * * *" - Daily at midnight </item>
	/// <item> "0 0 0 * * *" - Daily at midnight (6-field with seconds) </item>
	/// </list>
	/// </remarks>
	public string CronExpression { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the time zone for the cron expression.
	/// </summary>
	/// <value> The time zone used when evaluating the cron schedule. Default is UTC. </value>
	public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

	/// <summary>
	/// Gets or sets a value indicating whether to run the timer immediately on startup.
	/// </summary>
	/// <value> <see langword="true" /> to trigger on startup; otherwise, <see langword="false" />. </value>
	public bool RunOnStartup { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to prevent overlapping executions.
	/// </summary>
	/// <value> <see langword="true" /> to skip runs when a previous execution is still active. Default is <see langword="true" />. </value>
	public bool PreventOverlap { get; set; } = true;

	/// <summary>
	/// Gets or sets the policy controlling how occurrences that elapse while an execution is
	/// running (or while the host is paused) are handled.
	/// </summary>
	/// <value>
	/// The catch-up policy. Default is <see cref="CronTimerCatchUpPolicy.Skip" />, which drops
	/// missed occurrences and resumes at the next future occurrence.
	/// </value>
	public CronTimerCatchUpPolicy CatchUpPolicy { get; set; } = CronTimerCatchUpPolicy.Skip;

	/// <summary>
	/// Gets or sets the maximum number of missed occurrences fired in a single catch-up pass
	/// when <see cref="CatchUpPolicy" /> is <see cref="CronTimerCatchUpPolicy.FireAll" />.
	/// </summary>
	/// <value>
	/// The upper bound on catch-up fires per pass. Default is 100. Bounding prevents a thundering
	/// herd of triggers after a long pause.
	/// </value>
	public int MaxCatchUpOccurrences { get; set; } = 100;

	/// <summary>
	/// Gets or sets the factory function for creating trigger messages.
	/// </summary>
	/// <value>
	/// A factory function that creates <see cref="CronTimerTriggerMessage"/> instances.
	/// If null, the default untyped <see cref="CronTimerTriggerMessage"/> is created.
	/// </value>
	/// <remarks>
	/// <para>
	/// This factory is used internally to support typed timer messages.
	/// When using <c>AddCronTimerTransport&lt;TTimer&gt;</c>, this factory is set
	/// to create <see cref="CronTimerTriggerMessage{TTimer}"/> instances.
	/// </para>
	/// <para>
	/// The factory receives the timer name, cron expression, trigger time, and time zone ID.
	/// </para>
	/// </remarks>
	internal Func<string, string, DateTimeOffset, string, CronTimerTriggerMessage>? MessageFactory { get; set; }
}

/// <summary>
/// Controls how a <see cref="CronTimerTransportAdapter" /> handles scheduled occurrences that
/// elapse while a previous execution is still running, or while the host process is paused.
/// </summary>
public enum CronTimerCatchUpPolicy
{
	/// <summary>
	/// Drop missed occurrences and resume at the next future occurrence. This is the default and
	/// preserves the historical behavior.
	/// </summary>
	Skip = 0,

	/// <summary>
	/// Fire a single make-up trigger for the most recent missed occurrence, then resume normal
	/// scheduling.
	/// </summary>
	FireOnce = 1,

	/// <summary>
	/// Fire every missed occurrence, oldest first, bounded by
	/// <see cref="CronTimerTransportAdapterOptions.MaxCatchUpOccurrences" />.
	/// </summary>
	FireAll = 2,
}

/// <summary>
/// Synthetic message generated by the cron timer transport when a scheduled trigger fires.
/// </summary>
/// <remarks>
/// <para>
/// This message is dispatched through the pipeline when the cron timer fires,
/// allowing handlers to react to scheduled triggers.
/// </para>
/// <para>
/// For type-safe handler routing with multiple timers, use
/// <see cref="CronTimerTriggerMessage{TTimer}"/> with a marker type.
/// </para>
/// </remarks>
[MessageName("Excalibur.Dispatch.CronTimerTriggerMessage")]
public record CronTimerTriggerMessage : IDispatchEvent
{
	/// <summary>
	/// Gets or sets the name of the timer that fired.
	/// </summary>
	/// <value> The timer name. </value>
	public string TimerName { get; init; } = string.Empty;

	/// <summary>
	/// Gets or sets the cron expression that triggered this message.
	/// </summary>
	/// <value> The cron expression string. </value>
	public string CronExpression { get; init; } = string.Empty;

	/// <summary>
	/// Gets or sets the UTC time when the timer fired.
	/// </summary>
	/// <value> The trigger timestamp in UTC. </value>
	public DateTimeOffset TriggerTimeUtc { get; init; }

	/// <summary>
	/// Gets or sets the time zone ID used for the cron schedule.
	/// </summary>
	/// <value> The time zone identifier. </value>
	public string TimeZone { get; init; } = "UTC";
}
