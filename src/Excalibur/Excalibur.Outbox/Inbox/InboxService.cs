// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Messaging;

using Excalibur.Outbox.Diagnostics;
using Excalibur.Outbox.Health;
using Excalibur.Outbox.Processing;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Background service that continuously processes messages from the inbox. Provides reliable message processing by running inbox dispatch
/// operations as a long-running background service with proper lifecycle management.
/// </summary>
/// <remarks>
/// <para>
/// When an <see cref="IProcessingGate"/> is registered (e.g., via
/// <c>WithLeaderElection()</c> on the outbox builder), the service checks the
/// gate before dispatching and skips if <see cref="IProcessingGate.ShouldProcess"/>
/// returns <see langword="false"/>.
/// </para>
/// </remarks>
internal sealed partial class InboxService : BackgroundService
{
	private readonly IInbox _inbox;
	private readonly IProcessingGate? _gate;
	private readonly BackgroundServiceHealthState? _healthState;
	private readonly ILogger<InboxService> _logger;
	private readonly TimeSpan _drainTimeout;
	private readonly TimeProvider _timeProvider;

	/// <summary>
	/// How long the service waits after a drain that failed before it tries again. It is the period this service
	/// already uses to look again while it waits for its processing gate.
	/// </summary>
	private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
	private readonly string _dispatcherId = Uuid7Extensions.GenerateString();

	/// <summary>
	/// Initializes a new instance of the <see cref="InboxService"/> class.
	/// </summary>
	/// <param name="inbox">The inbox instance to process messages from.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="healthState">Optional health state tracker for health check integration.</param>
	/// <param name="drainTimeoutSeconds">The drain timeout in seconds for graceful shutdown. Default is 30.</param>
	/// <param name="gate">Optional processing gate (e.g., leader election) that controls whether this instance should process.</param>
	/// <param name="timeProvider">The clock the wait after a failed drain is measured on. Defaults to <see cref="TimeProvider.System"/>.</param>
	public InboxService(
		IInbox inbox,
		ILogger<InboxService> logger,
		BackgroundServiceHealthState? healthState = null,
		int drainTimeoutSeconds = 30,
		IProcessingGate? gate = null,
		TimeProvider? timeProvider = null)
	{
		_inbox = inbox ?? throw new ArgumentNullException(nameof(inbox));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_healthState = healthState;
		_gate = gate;
		_drainTimeout = TimeSpan.FromSeconds(drainTimeoutSeconds);
		_timeProvider = timeProvider ?? TimeProvider.System;
	}

	/// <summary>
	/// Stops the inbox service and ensures proper cleanup of inbox resources. Gracefully shuts down the background processing and disposes
	/// the inbox.
	/// </summary>
	/// <param name="cancellationToken"> Token to signal cancellation of the stop operation. </param>
	/// <returns> A task that represents the asynchronous stop operation. </returns>
	public override async Task StopAsync(CancellationToken cancellationToken)
	{
		_healthState?.MarkStopped();

		using var drainCts = new CancellationTokenSource(_drainTimeout);
		using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(
			cancellationToken, drainCts.Token);

		try
		{
			await base.StopAsync(combinedCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (drainCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			LogDrainTimeoutExceeded(_drainTimeout);
		}

		await _inbox.DisposeAsync().ConfigureAwait(false);
	}

	/// <summary>
	/// Executes the inbox processing loop continuously until cancellation is requested. Runs the inbox dispatch operations with the unique
	/// dispatcher identifier.
	/// </summary>
	/// <param name="stoppingToken"> Token to signal when the service should stop processing. </param>
	/// <returns> A task that represents the long-running inbox processing operation. </returns>
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		// Check processing gate (e.g., leader election). When the gate is an ILeaderProcessingGate
		// backed by ILeaderElection, a null CurrentLeadership snapshot fail-closes this protected
		// cycle (never gated on the advisory IsLeader bool).
		if (_gate is not null && !_gate.ShouldProcess)
		{
			// Wait for leadership before starting inbox dispatch.
			// Re-check periodically since InboxService runs as a long-lived background task.
			while (!stoppingToken.IsCancellationRequested && !_gate.ShouldProcess)
			{
				try
				{
					await Task.Delay(RetryInterval, stoppingToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					return;
				}
			}
		}

		_healthState?.MarkStarted();

		BackgroundServiceMetrics.RecordProcessingCycle(
			BackgroundServiceTypes.Inbox,
			BackgroundServiceResults.Success);

		try
		{
			// A drain that fails is tried again after a wait; it does not end the service. An exception that
			// escapes a background service stops the host by default, so a store that is briefly unreachable
			// would otherwise stop the application. The failure is logged and counted every time, and a failed
			// drain is not recorded as activity, so the inbox health check degrades while every drain fails.
			while (!stoppingToken.IsCancellationRequested)
			{
				try
				{
					_ = await _inbox.RunInboxDispatchAsync(_dispatcherId, stoppingToken).ConfigureAwait(false);
					return;
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					// Normal shutdown
					return;
				}
				catch (Exception ex)
				{
					LogDrainFailed(ex, RetryInterval);
					BackgroundServiceMetrics.RecordProcessingError(
						BackgroundServiceTypes.Inbox,
						ex.GetType().Name);
				}

				try
				{
					await Task.Delay(RetryInterval, _timeProvider, stoppingToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					return;
				}
			}
		}
		finally
		{
			_healthState?.MarkStopped();
		}
	}

	[LoggerMessage(OutboxEventId.InboxBackgroundServiceDrainFailed, LogLevel.Error,
		"Inbox background service drain failed; it is tried again in {RetryInterval}.")]
	private partial void LogDrainFailed(Exception exception, TimeSpan retryInterval);

	[LoggerMessage(OutboxEventId.InboxBackgroundServiceDrainTimeout, LogLevel.Warning,
		"Inbox background service drain timeout exceeded ({DrainTimeout}).")]
	private partial void LogDrainTimeoutExceeded(TimeSpan drainTimeout);
}
