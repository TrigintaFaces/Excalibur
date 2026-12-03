// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Options.Resilience;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Polly;
using Polly.CircuitBreaker;

using ICoreCircuitBreakerPolicy = Excalibur.Dispatch.Resilience.ICircuitBreakerPolicy;

namespace Excalibur.Dispatch.Resilience.Polly;

/// <summary>
/// Polly-based circuit breaker policy adapter that wraps Polly's resilience pipeline
/// and implements the core <see cref="ICoreCircuitBreakerPolicy"/> interface.
/// </summary>
/// <remarks>
/// <para>
/// This adapter bridges Polly's circuit breaker capabilities with Dispatch's zero-dependency
/// circuit breaker abstraction. Use this when you want Polly's advanced features like
/// health metrics, telemetry integration, or advanced circuit breaker strategies.
/// </para>
/// <para>
/// For consumers who don't need Polly's advanced features, the core package provides
/// <c>DefaultCircuitBreakerPolicy</c> which has no external dependencies.
/// </para>
/// </remarks>
public sealed partial class PollyCircuitBreakerPolicyAdapter : ICoreCircuitBreakerPolicy, ICircuitBreakerEvents, ICircuitBreakerDiagnostics, IDisposable
{
	private readonly ResiliencePipeline _pipeline;
	private readonly CircuitBreakerManualControl _manualControl;
	private readonly ILogger _logger;
	private readonly string _circuitName;
	private readonly TimeProvider _timeProvider;
	private readonly Lock _lock = new();

	private CircuitState _currentState = CircuitState.Closed;
	private int _consecutiveFailures;
	private DateTimeOffset? _lastOpenedAt;

	/// <summary>
	/// Initializes a new instance of the <see cref="PollyCircuitBreakerPolicyAdapter"/> class.
	/// </summary>
	/// <param name="options">Circuit breaker configuration options.</param>
	/// <param name="circuitName">Optional name for the circuit breaker (used in logging and events).</param>
	/// <param name="logger">Optional logger instance.</param>
	/// <remarks>
	/// An adapter constructed this way builds its pipeline with Polly's defaults: the system clock and no
	/// telemetry. The registration extensions build it from Polly's registry instead, so it runs on the
	/// container's <see cref="TimeProvider"/> and emits Polly's telemetry.
	/// </remarks>
	public PollyCircuitBreakerPolicyAdapter(
		CircuitBreakerOptions options,
		string? circuitName = null,
		ILogger? logger = null)
		: this(options, circuitName, logger, ResiliencePipelineBuilders.Standalone)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PollyCircuitBreakerPolicyAdapter"/> class from a pipeline
	/// builder source.
	/// </summary>
	/// <param name="options">Circuit breaker configuration options.</param>
	/// <param name="circuitName">Optional name for the circuit breaker (used in logging, events and telemetry).</param>
	/// <param name="logger">Optional logger instance.</param>
	/// <param name="createBuilder">The source of the pipeline builder; its clock also stamps state changes.</param>
	internal PollyCircuitBreakerPolicyAdapter(
		CircuitBreakerOptions options,
		string? circuitName,
		ILogger? logger,
		Func<ResiliencePipelineBuilder> createBuilder)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(createBuilder);

		_circuitName = circuitName ?? "default";
		_logger = logger ?? NullLogger.Instance;
		_manualControl = new CircuitBreakerManualControl();

		var builder = ResiliencePipelineBuilders.Create(createBuilder, ResiliencePipelineBuilders.CircuitBreaker, _circuitName);
		_timeProvider = builder.TimeProvider ?? TimeProvider.System;

		// No range check here on purpose. MinimumThroughput carries its own floor of 2, enforced by the
		// options validator at startup. Re-checking it at construction would reject a value the options
		// type admits, which is a precondition this provider alone imposes and the caller cannot see --
		// and it would surface on the first message through a transport rather than at configuration.

		// Create Polly resilience pipeline with circuit breaker strategy
		_pipeline = builder
			.AddCircuitBreaker(new CircuitBreakerStrategyOptions
			{
				FailureRatio = options.FailureRatio,
				SamplingDuration = options.SamplingDuration,
				MinimumThroughput = options.MinimumThroughput,
				BreakDuration = options.BreakDuration,
				ManualControl = _manualControl,
				ShouldHandle = new PredicateBuilder()
					.Handle<Exception>(ex => ex is not (OperationCanceledException or TaskCanceledException)),
				OnOpened = args =>
				{
					lock (_lock)
					{
						var previousState = _currentState;
						_currentState = CircuitState.Open;
						_lastOpenedAt = _timeProvider.GetUtcNow();
						LogCircuitOpened(_circuitName, args.Outcome.Exception);
						RaiseStateChanged(previousState, CircuitState.Open, args.Outcome.Exception);
					}

					return ValueTask.CompletedTask;
				},
				OnClosed = args =>
				{
					lock (_lock)
					{
						var previousState = _currentState;
						_currentState = CircuitState.Closed;
						_consecutiveFailures = 0;
						LogCircuitClosed(_circuitName);
						RaiseStateChanged(previousState, CircuitState.Closed, null);
					}

					return ValueTask.CompletedTask;
				},
				OnHalfOpened = args =>
				{
					lock (_lock)
					{
						var previousState = _currentState;
						_currentState = CircuitState.HalfOpen;
						LogCircuitHalfOpen(_circuitName);
						RaiseStateChanged(previousState, CircuitState.HalfOpen, null);
					}

					return ValueTask.CompletedTask;
				},
			})
			// Inside the breaker on purpose: the first strategy added is the outermost, so an
			// operation that overruns its budget surfaces as a failure the circuit counts rather
			// than a hang the circuit never sees. CircuitBreakerOptions.OperationTimeout is
			// documented and validated, and until now only an adapter nothing resolved applied it.
			.AddTimeout(options.OperationTimeout)
			.Build();
	}

	/// <inheritdoc />
	public CircuitState State
	{
		get
		{
			lock (_lock)
			{
				return _currentState;
			}
		}
	}

	/// <inheritdoc />
	public int ConsecutiveFailures
	{
		get
		{
			lock (_lock)
			{
				return _consecutiveFailures;
			}
		}
	}

	/// <inheritdoc />
	public DateTimeOffset? LastOpenedAt
	{
		get
		{
			lock (_lock)
			{
				return _lastOpenedAt;
			}
		}
	}

	/// <inheritdoc />
	public event EventHandler<CircuitStateChangedEventArgs>? StateChanged;

	/// <inheritdoc />
	/// <remarks>
	/// Executes the action through Polly's resilience pipeline with circuit breaker protection.
	/// If the circuit is open, throws <see cref="CircuitBreakerOpenException"/>.
	/// </remarks>
	public async Task<TResult> ExecuteAsync<TResult>(
		Func<CancellationToken, Task<TResult>> action,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);

		try
		{
			var result = await _pipeline.ExecuteAsync(
				async ct => await action(ct).ConfigureAwait(false),
				cancellationToken).ConfigureAwait(false);

			RecordSuccess();
			return result;
		}
		catch (BrokenCircuitException ex)
		{
			// Convert Polly's BrokenCircuitException to our CircuitBreakerOpenException
			throw new CircuitBreakerOpenException(
				$"Circuit breaker '{_circuitName}' is open and rejecting calls.",
				ex);
		}
		catch (Exception)
		{
			lock (_lock)
			{
				_consecutiveFailures++;
			}

			throw;
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// Executes the action through Polly's resilience pipeline with circuit breaker protection.
	/// If the circuit is open, throws <see cref="CircuitBreakerOpenException"/>.
	/// </remarks>
	public async Task ExecuteAsync(
		Func<CancellationToken, Task> action,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);

		try
		{
			await _pipeline.ExecuteAsync(
				async ct => await action(ct).ConfigureAwait(false),
				cancellationToken).ConfigureAwait(false);

			RecordSuccess();
		}
		catch (BrokenCircuitException ex)
		{
			// Convert Polly's BrokenCircuitException to our CircuitBreakerOpenException
			throw new CircuitBreakerOpenException(
				$"Circuit breaker '{_circuitName}' is open and rejecting calls.",
				ex);
		}
		catch (Exception)
		{
			lock (_lock)
			{
				_consecutiveFailures++;
			}

			throw;
		}
	}

	private void RecordSuccess()
	{
		lock (_lock)
		{
			_consecutiveFailures = 0;
		}
	}

	/// <inheritdoc />
	public async Task<TResult> ExecuteAsync<TResult>(
		Func<CancellationToken, Task<TResult>> action,
		Func<TResult, bool> isFailure,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(isFailure);

		try
		{
			// Polly's strategy counts exceptions, so a failed RESULT is signalled as one and unwrapped
			// on the way out. The alternative -- inspecting the result after the pipeline returned --
			// would leave the circuit blind to every failure that does not throw.
			return await ExecuteAsync(
				async token =>
				{
					var result = await action(token).ConfigureAwait(false);
					return isFailure(result) ? throw new OutcomeFailureSignal<TResult>(result) : result;
				},
				cancellationToken).ConfigureAwait(false);
		}
		catch (OutcomeFailureSignal<TResult> signal)
		{
			return signal.Result;
		}
	}

	/// <summary>
	/// Carries a failed result through Polly, which counts exceptions rather than outcomes.
	/// </summary>
	/// <typeparam name="T">The result type being carried.</typeparam>
	/// <param name="result">The failed result.</param>
	/// <remarks>
	/// Deliberately private and never observable: it exists only to cross the pipeline boundary and is
	/// unwrapped immediately on the other side, so no caller can catch or depend on it.
	/// </remarks>
#pragma warning disable CA1064 // Not a public exception; it never leaves this type.
	private sealed class OutcomeFailureSignal<T>(T result)
		: Exception("The operation returned a failed result.")
#pragma warning restore CA1064
	{
		/// <summary>Gets the failed result being carried.</summary>
		/// <value>The result the predicate judged to be a failure.</value>
		public T Result { get; } = result;
	}

	/// <inheritdoc />
	public async Task ResetAsync(CancellationToken cancellationToken)
	{
		lock (_lock)
		{
			_consecutiveFailures = 0;
		}

		// The close is AWAITED, not started-and-abandoned. The previous synchronous signature could not
		// do this -- it had to kick off CloseAsync and return, so a caller had no way to learn when the
		// circuit was actually back in service, and an operator was left polling State.
		await _manualControl.CloseAsync(cancellationToken).ConfigureAwait(false);

		// Publishing Closed HERE is what makes the interface postcondition true, and it is only sound
		// because the close above has already succeeded: recording it is now a FACT, not the optimistic
		// prediction the old comment on this member rightly refused to make. Polly's OnClosed callback
		// remains the writer for transitions this method does not initiate; both paths take _lock and
		// assign the same value, so the redundancy is idempotent rather than racy. A failed close no
		// longer becomes a log line -- it faults the returned task and reaches the caller.
		CircuitState previous;
		lock (_lock)
		{
			previous = _currentState;
			_currentState = CircuitState.Closed;
		}

		if (previous != CircuitState.Closed)
		{
			LogCircuitClosed(_circuitName);
			RaiseStateChanged(previous, CircuitState.Closed, null);
		}
	}

	/// <summary>
	/// Disposes the circuit breaker policy adapter.
	/// </summary>
	public void Dispose() =>
		// ResiliencePipeline in Polly 8.x doesn't implement IDisposable, so suppression is sufficient.
		GC.SuppressFinalize(this);

	private void RaiseStateChanged(CircuitState previousState, CircuitState newState, Exception? triggeringException)
	{
		StateChanged?.Invoke(this, new CircuitStateChangedEventArgs
		{
			PreviousState = previousState,
			NewState = newState,
			Timestamp = _timeProvider.GetUtcNow(),
			CircuitName = _circuitName,
			TriggeringException = triggeringException,
		});
	}

	// Source-generated logging methods
	[LoggerMessage(ResilienceEventId.CircuitBreakerOpened, LogLevel.Warning,
		"Circuit breaker opened: {CircuitName}")]
	private partial void LogCircuitOpened(string circuitName, Exception? ex);

	[LoggerMessage(ResilienceEventId.CircuitBreakerClosed, LogLevel.Information,
		"Circuit breaker closed: {CircuitName}")]
	private partial void LogCircuitClosed(string circuitName);

	[LoggerMessage(ResilienceEventId.CircuitBreakerHalfOpen, LogLevel.Information,
		"Circuit breaker half-open: {CircuitName}")]
	private partial void LogCircuitHalfOpen(string circuitName);
}
