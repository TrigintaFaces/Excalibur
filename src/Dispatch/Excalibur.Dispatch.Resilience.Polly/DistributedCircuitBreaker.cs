// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Text.Json;

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Polly;

namespace Excalibur.Dispatch.Resilience.Polly;

/// <summary>
/// A circuit breaker whose OPEN/HALF-OPEN/CLOSED state is shared, through an
/// <see cref="IDistributedCache"/>, with every instance configured against the same store and name.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is shared.</b> The circuit state, and only the circuit state. When any instance trips it
/// writes <c>Open</c> to the store; every other instance short-circuits on its next call, so a failing
/// dependency is shed fleet-wide rather than by each replica in turn. Recovery is shared the same way:
/// the first instance past the break deadline moves the shared state to half-open, and the successes
/// that close it are visible to all.
/// </para>
/// <para>
/// <b>What is local.</b> The failure and success counting that decides WHEN to trip. Each instance
/// evaluates <c>FailureRatio</c>, <c>MinimumThroughput</c>, <c>SamplingDuration</c> and
/// <c>ConsecutiveFailureThreshold</c> over its own traffic, so those thresholds are per-instance and
/// not fleet-wide totals. This is a stated design constraint rather than an omission:
/// <see cref="IDistributedCache"/> offers no atomic increment and no compare-and-swap, so a shared
/// counter can only be maintained by a read-modify-write that loses updates between instances — under
/// which the breaker under-counts and opens late or never. A per-instance count is exact and its
/// meaning is stated; a shared count over this abstraction is neither.
/// </para>
/// <para>
/// Requires an <see cref="IDistributedCache"/> that is genuinely shared across instances. Backed by an
/// in-process cache each replica trips independently and nothing is coordinated.
/// </para>
/// </remarks>
public partial class DistributedCircuitBreaker : IDistributedCircuitBreaker, IAsyncDisposable
{
	private readonly DistributedCircuitBreakerOptions _options;
	private readonly IDistributedCache _cache;
	private readonly ILogger _logger;
	private readonly ResiliencePipeline _localPipeline;
	private readonly Timer _syncTimer;
	private readonly CancellationTokenSource _shutdownCts = new();
	private ConcurrentBag<Task> _backgroundTasks = new();

	// Serialises this instance's read-modify-write of _metrics. The counters it guards are
	// process-local (see LocalCircuitMetrics), so a per-instance gate is the whole requirement.
	private readonly SemaphoreSlim _metricsGate = new(1, 1);
	private readonly LocalCircuitMetrics _metrics = new();
	private volatile bool _disposed;
	private volatile CircuitState _lastKnownState;
	private readonly TimeProvider _timeProvider;

	// Number of buckets the rolling sampling window (SamplingDuration) is divided into for the
	// windowed open decision. Mirrors Polly v8's rolling-health bucketing shape.
	private const int WindowBucketCount = 10;

	/// <summary>
	/// Initializes a new instance of the <see cref="DistributedCircuitBreaker" /> class.
	/// </summary>
	/// <param name="name">The name of the circuit breaker.</param>
	/// <param name="cache">
	/// The store through which circuit state is shared. Must be genuinely shared across instances for
	/// the breaker to coordinate anything.
	/// </param>
	/// <param name="options">The configuration options for the circuit breaker.</param>
	/// <param name="logger">The logger used for diagnostic output.</param>
	/// <param name="timeProvider">
	/// Optional time provider used for all trip-boundary, window, and state-transition timestamps.
	/// Defaults to <see cref="TimeProvider.System"/>. Inject a controllable provider to make the
	/// open-decision boundary deterministically testable.
	/// </param>
	public DistributedCircuitBreaker(
		string name,
		IDistributedCache cache,
		IOptions<DistributedCircuitBreakerOptions> options,
		ILogger<DistributedCircuitBreaker> logger,
		TimeProvider? timeProvider = null)
	{
		Name = name ?? throw new ArgumentNullException(nameof(name));
		_cache = cache ?? throw new ArgumentNullException(nameof(cache));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_timeProvider = timeProvider ?? TimeProvider.System;

		_lastKnownState = CircuitState.Closed;

		// Create local circuit breaker as fallback
		_localPipeline = new ResiliencePipelineBuilder()
			.AddCircuitBreaker(new global::Polly.CircuitBreaker.CircuitBreakerStrategyOptions
			{
				FailureRatio = _options.FailureRatio,
				SamplingDuration = _options.SamplingDuration,
				MinimumThroughput = _options.MinimumThroughput,
				BreakDuration = _options.BreakDuration,
				// OperationCanceledException is never a failure — non-tripping.
			ShouldHandle = new PredicateBuilder().Handle<Exception>(ex => ex is not OperationCanceledException),
			})
			.Build();

		// Start synchronization timer
		_syncTimer = new Timer(
			SynchronizeStateCallback,
			state: null,
			TimeSpan.Zero,
			_options.SyncInterval);
	}

	/// <summary>
	/// Gets the circuit breaker name, used for cache key generation and logging.
	/// </summary>
	public string Name { get; }

	/// <inheritdoc />
	public async Task<CircuitState> GetStateAsync(CancellationToken cancellationToken)
	{
		try
		{
			var stateKey = GetStateKey();
			var stateData = await _cache.GetStringAsync(stateKey, cancellationToken).ConfigureAwait(false);

			if (string.IsNullOrEmpty(stateData))
			{
				return CircuitState.Closed;
			}

			var state = ParseState(stateData);
			return state.State;
		}
		catch (Exception ex)
		{
			LogCoordinationError(Name, ex);
			return _lastKnownState;
		}
	}

	/// <inheritdoc />
	public async Task<T> ExecuteAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(operation);

		// Single distributed state fetch to avoid double round-trip
		var stateData = await GetDistributedStateAsync(cancellationToken).ConfigureAwait(false);
		var state = stateData?.State ?? CircuitState.Closed;
		_lastKnownState = state;

		if (state == CircuitState.Open)
		{
			if (stateData != null && _timeProvider.GetUtcNow() < stateData.OpenUntil)
			{
				// Translate Polly's BrokenCircuitException to the canonical exception;
				// never leak Polly internals to callers. Carry the RetryAfter hint.
				var retryAfter = stateData.OpenUntil - _timeProvider.GetUtcNow();
				if (retryAfter < TimeSpan.Zero)
				{
					retryAfter = TimeSpan.Zero;
				}
				throw new CircuitBreakerOpenException(Name, retryAfter);
			}

			// Try to transition to half-open
			await TransitionToHalfOpenAsync(cancellationToken).ConfigureAwait(false);
		}

		try
		{
			// Execute with local circuit breaker as well
			var result = await _localPipeline.ExecuteAsync(
				async _ => await operation().ConfigureAwait(false),
				cancellationToken).ConfigureAwait(false);

			// Fast path: ExecuteAsync already fetched the authoritative state above (and refreshed
			// _lastKnownState at :108, including any HalfOpen transition), so call the core directly
			// to avoid a redundant distributed-state read on the hot path. The manual
			// RecordSuccessAsync entry point does its own authoritative read.
			await RecordSuccessCoreAsync(_lastKnownState, cancellationToken).ConfigureAwait(false);
			return result;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// Cancellation is not a failure — non-tripping.
			await RecordFailureAsync(cancellationToken, ex).ConfigureAwait(false);
			throw;
		}
	}

	/// <inheritdoc />
	public async Task RecordSuccessAsync(CancellationToken cancellationToken)
	{
		// Manual record path: refresh the authoritative circuit state from the distributed store
		// before delegating to the close-gate. Unlike ExecuteAsync (which refreshes _lastKnownState
		// from its single state fetch at the top), a direct caller never observes a cross-instance
		// HalfOpen transition, so without this read the close-gate would test a stale local field
		// and the circuit would never close on the manual path. ExecuteAsync preserves
		// its fast path by calling RecordSuccessCoreAsync directly with the state it already read.
		var authoritativeState = await GetStateAsync(cancellationToken).ConfigureAwait(false);
		await RecordSuccessCoreAsync(authoritativeState, cancellationToken).ConfigureAwait(false);
	}

	private async Task RecordSuccessCoreAsync(CircuitState authoritativeState, CancellationToken cancellationToken)
	{
		await _metricsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Keep the local cache consistent with the authoritative state used for the gate.
			_lastKnownState = authoritativeState;

			_metrics.SuccessCount++;
			_metrics.ConsecutiveSuccesses++;
			_metrics.ConsecutiveFailures = 0;
			_metrics.LastSuccess = _timeProvider.GetUtcNow();

			// Count the success as an in-window attempt so the rolling failure ratio has a denominator.
			_metrics.RecordWindow(failure: false, _timeProvider.GetUtcNow().UtcTicks, WindowBucketTicks, WindowBucketCount);

			// Check if we should close the circuit.
			// ConsecutiveSuccesses is incremented above and reset to 0 on any failure (RecordFailureAsync),
			// so this gate fires only after SuccessThresholdToClose *consecutive* successes while half-open.
			// The gate tests the authoritative store state (not a possibly-stale local field) so a
			// cross-instance HalfOpen transition is honored on every entry path.
			if (authoritativeState == CircuitState.HalfOpen && _metrics.ConsecutiveSuccesses >= _options.SuccessThresholdToClose)
			{
				await TransitionToClosedAsync(cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw; // Never swallow cancellation
		}
#pragma warning disable CA1031 // Coordination errors should not crash the caller
		catch (Exception ex)
		{
			LogCoordinationError(Name, ex);
		}
#pragma warning restore CA1031
		finally
		{
			_metricsGate.Release();
		}
	}

	/// <inheritdoc />
	public async Task RecordFailureAsync(CancellationToken cancellationToken, Exception? exception = null)
	{
		await _metricsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_metrics.FailureCount++;
			_metrics.ConsecutiveFailures++;
			_metrics.ConsecutiveSuccesses = 0;
			_metrics.LastFailure = _timeProvider.GetUtcNow();

			if (exception != null)
			{
				// Record the exception TYPE name, not the raw message: the message can carry PII (user
				// input, connection strings, record identifiers). The type is diagnostic and PII-safe.
				_metrics.LastFailureReason = exception.GetType().Name;
			}

			// Count the failure as an in-window attempt AND an in-window failure.
			var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
			_metrics.RecordWindow(failure: true, nowTicks, WindowBucketTicks, WindowBucketCount);

			// Windowed open decision (Polly v8 semantics): trip on the failure RATIO only once at
			// least MinimumThroughput attempts have accumulated within the SamplingDuration window, and
			// compare the ROLLING-WINDOW ratio (not a lifetime-cumulative one) to FailureRatio. The
			// ConsecutiveFailures fallback is retained so a hard burst still trips promptly. The window is
			// this instance's own traffic (see the type remarks); the resulting trip is then shared with
			// every instance through the state key.
			var (windowAttempts, windowFailureRatio) = _metrics.GetWindow(nowTicks, WindowBucketTicks, WindowBucketCount);
			// Trip on ratio >= threshold, matching Polly v8 AdvancedCircuitBreaker boundary semantics
			// (it opens when the failure ratio reaches FailureRatio, not only when it strictly exceeds it).
			var windowedRatioTrips = windowAttempts >= _options.MinimumThroughput
				&& windowFailureRatio >= _options.FailureRatio;
			if (windowedRatioTrips ||
				_metrics.ConsecutiveFailures >= _options.ConsecutiveFailureThreshold)
			{
				LogThresholdExceeded(Name, (int)windowAttempts, _options.MinimumThroughput);
				await TransitionToOpenAsync(cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw; // Never swallow cancellation
		}
#pragma warning disable CA1031 // Coordination errors should not crash the caller
		catch (Exception ex)
		{
			LogCoordinationError(Name, ex);
		}
#pragma warning restore CA1031
		finally
		{
			_metricsGate.Release();
		}
	}

	/// <inheritdoc />
	public async Task ResetAsync(CancellationToken cancellationToken)
	{
		try
		{
			// Removing the shared state key closes the circuit for every instance; each instance drops its
			// own counters when it observes the close (here, or through the sync timer).
			await _cache.RemoveAsync(GetStateKey(), cancellationToken).ConfigureAwait(false);
			await ResetLocalMetricsAsync(cancellationToken).ConfigureAwait(false);

			_lastKnownState = CircuitState.Closed;
			LogCircuitClosed(Name);
		}
		catch (Exception ex)
		{
			LogCoordinationError(Name, ex);
		}
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		// Signal shutdown to background tasks
		await _shutdownCts.CancelAsync().ConfigureAwait(false);

		// Wait for tracked background tasks to complete (atomic drain)
		try
		{
			var finalTasks = Interlocked.Exchange(ref _backgroundTasks, new ConcurrentBag<Task>());
			await Task.WhenAll(finalTasks.ToArray()).ConfigureAwait(false);
		}
		// Tests OUR token, not the thrown exception's. Task.WhenAll PROPAGATES whatever the inner task
		// threw: measured, an inner Task.Delay(ct) yields a token-bearing exception and the old filter
		// would have matched, but an inner task that throws a cancellation exception nobody attached a
		// token to surfaces here with no token, and the filter then reads false. These are arbitrary
		// tracked background tasks, so neither case can be ruled out from this method. Asking our own
		// shutdown token is correct for both, and this catch has no sibling -- a miss escapes
		// DisposeAsync, which is the worst place to throw from.
		catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
		{
			// Expected during shutdown
		}

		await _syncTimer.DisposeAsync().ConfigureAwait(false);
		_shutdownCts.Dispose();
		_metricsGate.Dispose();
		GC.SuppressFinalize(this);
	}

	private static DistributedCircuitState ParseState(string json) =>
		JsonSerializer.Deserialize(json, DistributedCircuitJsonContext.Default.DistributedCircuitState)
		?? new DistributedCircuitState { State = CircuitState.Closed };

	private void SynchronizeStateCallback(object? state)
	{
		if (_disposed)
		{
			return;
		}

		var task = SynchronizeStateCoreAsync();
		_backgroundTasks.Add(task);

		// Atomic drain: swap the bag to avoid ToArray()+Clear() race
		var drained = Interlocked.Exchange(ref _backgroundTasks, new ConcurrentBag<Task>());
		foreach (var t in drained)
		{
			if (!t.IsCompleted)
			{
				_backgroundTasks.Add(t);
			}
		}
	}

	private async Task SynchronizeStateCoreAsync()
	{
		try
		{
			var currentState = await GetStateAsync(_shutdownCts.Token).ConfigureAwait(false);
			if (currentState != _lastKnownState)
			{
				// A close driven by another instance (or by ResetAsync) has to land here too, or this
				// instance resumes the failure run it accumulated before the trip and re-opens at once.
				if (currentState == CircuitState.Closed)
				{
					await ResetLocalMetricsAsync(_shutdownCts.Token).ConfigureAwait(false);
				}

				_lastKnownState = currentState;
				LogStateChanged(Name, currentState);
			}
		}
		// Tests OUR token, not the thrown exception's: this path reaches a consumer-supplied
		// IDistributedCache, whose cancellation exception may carry no token at all. Missing it logged a
		// coordination ERROR once per sync-timer tick for the whole shutdown window.
		catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
		{
			// Expected during shutdown -- swallow
		}
		catch (Exception ex)
		{
			LogCoordinationError(Name, ex);
		}
	}

	private async Task<DistributedCircuitState?> GetDistributedStateAsync(CancellationToken cancellationToken)
	{
		var stateData = await _cache.GetStringAsync(GetStateKey(), cancellationToken).ConfigureAwait(false);
		return string.IsNullOrEmpty(stateData) ? null : ParseState(stateData);
	}

	/// <summary>
	/// Drops this instance's counters under the metrics gate. Safe to call from the sync-timer callback.
	/// </summary>
	private async Task ResetLocalMetricsAsync(CancellationToken cancellationToken)
	{
		await _metricsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_metrics.Reset();
		}
		finally
		{
			_metricsGate.Release();
		}
	}

	private async Task TransitionToOpenAsync(CancellationToken cancellationToken)
	{
		var state = new DistributedCircuitState
		{
			State = CircuitState.Open,
			OpenedAt = _timeProvider.GetUtcNow(),
			OpenUntil = _timeProvider.GetUtcNow().Add(_options.BreakDuration),
			InstanceId = Environment.MachineName,
		};

		var json = JsonSerializer.Serialize(state, DistributedCircuitJsonContext.Default.DistributedCircuitState);
		await _cache.SetStringAsync(
			GetStateKey(),
			json,
			new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = _options.BreakDuration.Add(TimeSpan.FromMinutes(1)) },
			cancellationToken).ConfigureAwait(false);

		_lastKnownState = CircuitState.Open;
		LogCircuitOpened(Name);
	}

	private async Task TransitionToHalfOpenAsync(CancellationToken cancellationToken)
	{
		var state = new DistributedCircuitState
		{
			State = CircuitState.HalfOpen,
			TransitionedAt = _timeProvider.GetUtcNow(),
			InstanceId = Environment.MachineName,
		};

		var json = JsonSerializer.Serialize(state, DistributedCircuitJsonContext.Default.DistributedCircuitState);
		await _cache.SetStringAsync(
			GetStateKey(),
			json,
			new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5) },
			cancellationToken).ConfigureAwait(false);

		_lastKnownState = CircuitState.HalfOpen;
	}

	private async Task TransitionToClosedAsync(CancellationToken cancellationToken)
	{
		await _cache.RemoveAsync(GetStateKey(), cancellationToken).ConfigureAwait(false);

		// Reached from RecordSuccessCoreAsync, which already holds _metricsGate — reset in place rather
		// than re-entering the (non-reentrant) gate.
		_metrics.Reset();
		_lastKnownState = CircuitState.Closed;
		LogCircuitClosed(Name);
	}

	// Width of a single rolling-window bucket in ticks. Guards against a sub-tick width when
	// SamplingDuration.Ticks < WindowBucketCount.
	private long WindowBucketTicks => Math.Max(1L, _options.SamplingDuration.Ticks / WindowBucketCount);

	private string GetStateKey() => $"circuit-breaker:{Name}:state";

	// Source-generated logging methods
	[LoggerMessage(ResilienceEventId.CircuitBreakerStateChanged, LogLevel.Warning,
		"Distributed circuit breaker '{Name}' state changed to {State}")]
	private partial void LogStateChanged(string name, CircuitState state);

	[LoggerMessage(ResilienceEventId.CircuitBreakerThresholdExceeded, LogLevel.Error,
		"Circuit breaker '{Name}' opened: window attempts {WindowAttempts} reached minimum throughput {MinimumThroughput} with the failure ratio at or above the configured threshold")]
	private partial void LogThresholdExceeded(string name, int windowAttempts, int minimumThroughput);

	[LoggerMessage(ResilienceEventId.CircuitBreakerOpened, LogLevel.Warning,
		"Distributed circuit breaker '{Name}' opened across all instances")]
	private partial void LogCircuitOpened(string name);

	[LoggerMessage(ResilienceEventId.CircuitBreakerClosed, LogLevel.Information,
		"Distributed circuit breaker '{Name}' closed")]
	private partial void LogCircuitClosed(string name);

	[LoggerMessage(ResilienceEventId.CircuitBreakerCoordinationError, LogLevel.Error,
		"Error coordinating state for distributed circuit breaker '{Name}'")]
	private partial void LogCoordinationError(string name, Exception ex);
}
