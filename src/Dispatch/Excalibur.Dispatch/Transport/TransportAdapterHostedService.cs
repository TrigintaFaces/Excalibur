// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Hosted service that manages the lifecycle of transport adapters.
/// </summary>
/// <remarks>
/// <para>
/// This service ensures transport adapters are properly started when the application starts
/// and gracefully stopped when the application shuts down. Adapters are started in registration
/// order and stopped in reverse order to ensure proper dependency handling.
/// </para>
/// <para>
/// During shutdown, the service allows a configurable drain period for pending messages
/// before forcefully stopping adapters.
/// </para>
/// <para>
/// Factory-registered transports are initialized using the service provider during startup,
/// before starting any adapters.
/// </para>
/// <para>
/// In addition to automatic lifecycle management via <see cref="IHostedService"/>, this class
/// implements <see cref="ITransportLifecycleManager"/> to provide runtime control over
/// individual transports for scenarios like graceful degradation, dynamic scaling, and testing.
/// </para>
/// </remarks>
public sealed partial class TransportAdapterHostedService : ITransportLifecycleManager, IHostedService
{
	private readonly ITransportRegistry _transportRegistry;
	private readonly TransportAdapterHostedServiceOptions _options;
	private readonly IServiceProvider _serviceProvider;
	private readonly ILogger<TransportAdapterHostedService> _logger;
	private readonly List<string> _startedAdapters = [];

	[LoggerMessage(LogLevel.Debug, "Initializing {FactoryCount} factory-registered transport(s)")]
	private partial void LogInitializingFactories(int factoryCount);

	[LoggerMessage(LogLevel.Information, "Initialized {InitializedCount} factory-registered transport(s)")]
	private partial void LogInitializedFactories(int initializedCount);

	[LoggerMessage(LogLevel.Debug, "No transport adapters registered, skipping startup")]
	private partial void LogNoTransportAdaptersRegistered();

	[LoggerMessage(LogLevel.Information, "Starting {TransportCount} transport adapter(s)")]
	private partial void LogStartingTransportAdapters(int transportCount);

	[LoggerMessage(LogLevel.Debug, "Starting transport adapter '{TransportName}' ({TransportType})")]
	private partial void LogStartingTransportAdapter(string transportName, string transportType);

	[LoggerMessage(LogLevel.Information, "Transport adapter '{TransportName}' started successfully")]
	private partial void LogTransportAdapterStarted(string transportName);

	[LoggerMessage(LogLevel.Warning, "Startup cancelled while starting transport adapter '{TransportName}'")]
	private partial void LogStartupCancelled(string transportName);

	[LoggerMessage(LogLevel.Error, "Failed to start transport adapter '{TransportName}': {ErrorMessage}")]
	private partial void LogTransportAdapterStartFailed(
		string transportName,
		string errorMessage,
		Exception exception);

	[LoggerMessage(LogLevel.Information, "Successfully started {StartedCount}/{TotalCount} transport adapter(s)")]
	private partial void LogTransportAdapterStartupSummary(int startedCount, int totalCount);

	[LoggerMessage(LogLevel.Debug, "No transport adapters to stop")]
	private partial void LogNoTransportAdaptersToStop();

	[LoggerMessage(LogLevel.Information,
		"Stopping {TransportCount} transport adapter(s) with {DrainTimeout}s drain timeout")]
	private partial void LogStoppingTransportAdapters(int transportCount, int drainTimeout);

	[LoggerMessage(LogLevel.Information, "All transport adapters stopped")]
	private partial void LogAllTransportAdaptersStopped();

	[LoggerMessage(LogLevel.Warning, "Transport adapter '{TransportName}' not found in registry during shutdown")]
	private partial void LogTransportAdapterNotFound(string transportName);

	[LoggerMessage(LogLevel.Debug, "Stopping transport adapter '{TransportName}'")]
	private partial void LogStoppingTransportAdapter(string transportName);

	[LoggerMessage(LogLevel.Information, "Transport adapter '{TransportName}' stopped successfully")]
	private partial void LogTransportAdapterStopped(string transportName);

	[LoggerMessage(LogLevel.Warning,
		"Drain timeout exceeded while stopping transport adapter '{TransportName}', forcing shutdown")]
	private partial void LogTransportAdapterDrainTimeoutExceeded(string transportName);

	[LoggerMessage(LogLevel.Error, "Error stopping transport adapter '{TransportName}': {ErrorMessage}")]
	private partial void LogTransportAdapterStopFailed(
		string transportName,
		string errorMessage,
		Exception exception);

	[LoggerMessage(LogLevel.Debug, "Transport adapter '{TransportName}' is already running")]
	private partial void LogTransportAdapterAlreadyRunning(string transportName);

	[LoggerMessage(LogLevel.Information, "Starting transport adapter '{TransportName}' ({TransportType})")]
	private partial void LogStartingTransportAdapterViaLifecycleManager(string transportName, string transportType);

	[LoggerMessage(LogLevel.Information,
		"Transport adapter '{TransportName}' started successfully via lifecycle manager")]
	private partial void LogTransportAdapterStartedViaLifecycleManager(string transportName);

	[LoggerMessage(LogLevel.Debug, "Transport adapter '{TransportName}' is already stopped")]
	private partial void LogTransportAdapterAlreadyStopped(string transportName);

	[LoggerMessage(LogLevel.Information, "Stopping transport adapter '{TransportName}' via lifecycle manager")]
	private partial void LogStoppingTransportAdapterViaLifecycleManager(string transportName);

	[LoggerMessage(LogLevel.Information,
		"Transport adapter '{TransportName}' stopped successfully via lifecycle manager")]
	private partial void LogTransportAdapterStoppedViaLifecycleManager(string transportName);
	private readonly Lock _lock = new();

	/// <summary>
	/// Initializes a new instance of the <see cref="TransportAdapterHostedService"/> class.
	/// </summary>
	/// <param name="transportRegistry"> The transport registry containing registered adapters. </param>
	/// <param name="options"> The hosted service options. </param>
	/// <param name="serviceProvider"> The service provider for factory-based transport creation. </param>
	/// <param name="logger"> The logger. </param>
	public TransportAdapterHostedService(
		ITransportRegistry transportRegistry,
		IOptions<TransportAdapterHostedServiceOptions> options,
		IServiceProvider serviceProvider,
		ILogger<TransportAdapterHostedService> logger)
	{
		_transportRegistry = transportRegistry ?? throw new ArgumentNullException(nameof(transportRegistry));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}


	/// <inheritdoc/>
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		// Initialize any factory-registered transports first (only applicable for our concrete registry).
		if (_transportRegistry is TransportRegistry concreteRegistry && concreteRegistry.HasPendingFactories)
		{
			LogInitializingFactories(concreteRegistry.PendingFactoryCount);

			var initialized = concreteRegistry.InitializeFactories(_serviceProvider);

			LogInitializedFactories(initialized);
		}

		var transportNames = _transportRegistry.GetTransportNames().ToList();

		if (transportNames.Count == 0)
		{
			LogNoTransportAdaptersRegistered();
			return;
		}

		LogStartingTransportAdapters(transportNames.Count);

		foreach (var name in transportNames)
		{
			var adapter = _transportRegistry.GetTransportAdapter(name);
			if (adapter is null)
			{
				continue;
			}

			try
			{
				LogStartingTransportAdapter(name, adapter.TransportType);

				if (adapter is ITransportAdapterLifecycle lifecycle)
				{
					await lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
				}

				// Track the started adapter under the lock; the await above ran outside it,
				// symmetric with the ITransportLifecycleManager path.
				lock (_lock)
				{
					if (!_startedAdapters.Contains(name))
					{
						_startedAdapters.Add(name);
					}
				}

				LogTransportAdapterStarted(name);
			}
			// Tests OUR token, not the thrown exception's. An adapter's StartAsync reaches a
			// third-party or consumer-supplied client, and a client entered with an already-cancelled
			// token can throw a cancellation exception with no token attached -- measured on
			// Microsoft.Data.SqlClient, where IsCancellationRequested then reads false for a genuine
			// cancellation. Asking our own token is the question this code actually means, and it
			// cannot be defeated by how someone else constructed their exception.
			//
			// Getting it wrong here mutated state rather than merely logging: the cancellation fell
			// through to the general catch, which logs a start FAILURE at error level, and then either
			// tore down the adapters already started or -- with ThrowOnStartupFailure false -- swallowed
			// the cancellation and let the host come up with a partially-started transport set.
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				LogStartupCancelled(name);
				throw;
			}
			catch (Exception ex)
			{
				LogTransportAdapterStartFailed(name, ex.Message, ex);

				if (_options.ThrowOnStartupFailure)
				{
					// Stop any adapters that were already started
					await StopStartedAdaptersAsync(CancellationToken.None).ConfigureAwait(false);
					throw;
				}
			}
		}

		int startedCount;
		lock (_lock)
		{
			startedCount = _startedAdapters.Count;
		}

		LogTransportAdapterStartupSummary(startedCount, transportNames.Count);
	}

	/// <inheritdoc/>
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		int startedCount;
		lock (_lock)
		{
			startedCount = _startedAdapters.Count;
		}

		if (startedCount == 0)
		{
			LogNoTransportAdaptersToStop();
			return;
		}

		LogStoppingTransportAdapters(startedCount, _options.DrainTimeoutSeconds);

		// Create a combined token that includes the drain timeout
		using var drainCts = new CancellationTokenSource(_options.DrainTimeout);
		using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(
			cancellationToken,
			drainCts.Token);

		await StopStartedAdaptersAsync(combinedCts.Token).ConfigureAwait(false);

		LogAllTransportAdaptersStopped();
	}

	private async Task StopStartedAdaptersAsync(CancellationToken cancellationToken)
	{
		// Snapshot the started adapters under the lock and clear the shared collection up front;
		// the stop I/O below runs outside the lock. A concurrent StartTransportAsync that
		// adds after this snapshot stays tracked in _startedAdapters and is not stopped here.
		List<string> adaptersToStop;
		lock (_lock)
		{
			adaptersToStop = [.. _startedAdapters];
			_startedAdapters.Clear();
		}

		// Stop adapters in reverse order of startup
		for (var i = adaptersToStop.Count - 1; i >= 0; i--)
		{
			var name = adaptersToStop[i];
			var adapter = _transportRegistry.GetTransportAdapter(name);

			if (adapter is null)
			{
				LogTransportAdapterNotFound(name);
				continue;
			}

			try
			{
				LogStoppingTransportAdapter(name);

				if (adapter is ITransportAdapterLifecycle lifecycle)
				{
					await lifecycle.StopAsync(cancellationToken).ConfigureAwait(false);
				}

				LogTransportAdapterStopped(name);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				LogTransportAdapterDrainTimeoutExceeded(name);
			}
			catch (Exception ex)
			{
				LogTransportAdapterStopFailed(name, ex.Message, ex);
			}
		}
	}

	#region ITransportLifecycleManager Implementation

	/// <inheritdoc/>
	public IReadOnlyCollection<ITransportAdapter> RegisteredTransports
	{
		get
		{
			lock (_lock)
			{
				var names = _transportRegistry.GetTransportNames();
				var adapters = new List<ITransportAdapter>();
				foreach (var name in names)
				{
					var adapter = _transportRegistry.GetTransportAdapter(name);
					if (adapter is not null)
					{
						adapters.Add(adapter);
					}
				}

				return adapters.AsReadOnly();
			}
		}
	}

	/// <inheritdoc/>
	public IReadOnlyCollection<string> TransportNames
	{
		get
		{
			lock (_lock)
			{
				return MaterializeTransportNames(_transportRegistry.GetTransportNames());
			}
		}
	}

	/// <inheritdoc/>
	public async Task StartTransportAsync(string name, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		var adapter = _transportRegistry.GetTransportAdapter(name)
					  ?? throw new InvalidOperationException(
						  $"No transport with name '{name}' is registered. " +
						  $"Available transports: {string.Join(", ", _transportRegistry.GetTransportNames())}");

		// Check if already running
		if (adapter.IsRunning)
		{
			LogTransportAdapterAlreadyRunning(name);
			return;
		}

		LogStartingTransportAdapterViaLifecycleManager(name, adapter.TransportType);

		if (adapter is ITransportAdapterLifecycle lifecycle)
		{
			await lifecycle.StartAsync(cancellationToken).ConfigureAwait(false);
		}

		lock (_lock)
		{
			if (!_startedAdapters.Contains(name))
			{
				_startedAdapters.Add(name);
			}
		}

		LogTransportAdapterStartedViaLifecycleManager(name);
	}

	/// <inheritdoc/>
	public async Task StopTransportAsync(string name, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		var adapter = _transportRegistry.GetTransportAdapter(name)
					  ?? throw new InvalidOperationException(
						  $"No transport with name '{name}' is registered. " +
						  $"Available transports: {string.Join(", ", _transportRegistry.GetTransportNames())}");

		// Check if already stopped
		if (!adapter.IsRunning)
		{
			LogTransportAdapterAlreadyStopped(name);
			return;
		}

		LogStoppingTransportAdapterViaLifecycleManager(name);

		// Apply drain timeout
		using var drainCts = new CancellationTokenSource(_options.DrainTimeout);
		using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(
			cancellationToken,
			drainCts.Token);

		try
		{
			if (adapter is ITransportAdapterLifecycle lifecycle)
			{
				await lifecycle.StopAsync(combinedCts.Token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (drainCts.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			LogTransportAdapterDrainTimeoutExceeded(name);
		}

		lock (_lock)
		{
			_ = _startedAdapters.Remove(name);
		}

		LogTransportAdapterStoppedViaLifecycleManager(name);
	}

	/// <inheritdoc/>
	public ITransportAdapter? GetTransport(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		return _transportRegistry.GetTransportAdapter(name);
	}

	/// <inheritdoc/>
	public bool IsRegistered(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		return _transportRegistry.GetTransportAdapter(name) is not null;
	}

	private static IReadOnlyCollection<string> MaterializeTransportNames(IEnumerable<string> transportNames)
	{
		if (transportNames is IReadOnlyCollection<string> readOnlyCollection)
		{
			return readOnlyCollection;
		}

		if (transportNames is ICollection<string> collection)
		{
			if (collection.Count == 0)
			{
				return Array.Empty<string>();
			}

			var names = new string[collection.Count];
			collection.CopyTo(names, 0);
			return names;
		}

		var buffered = new List<string>();
		foreach (var transportName in transportNames)
		{
			buffered.Add(transportName);
		}

		return buffered;
	}

	/// <inheritdoc/>
	public bool IsRunning(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		var adapter = _transportRegistry.GetTransportAdapter(name);
		return adapter?.IsRunning ?? false;
	}

	#endregion
}

/// <summary>
/// Configuration options for the transport adapter hosted service.
/// </summary>
public sealed class TransportAdapterHostedServiceOptions
{
	/// <summary>
	/// The default drain timeout in seconds: 80% of the host's default shutdown budget, leaving the
	/// remaining 20% as margin.
	/// </summary>
	/// <remarks>
	/// The host cancels the shutdown token at <c>HostOptions.ShutdownTimeout</c>,
	/// whose default is 30 seconds. A drain budget equal to it is not inside it: the host can abandon the
	/// drain at the same instant the drain is still entitled to run, truncating it. This default is
	/// therefore 24 seconds rather than 30, so the drain always completes or times out on its own terms.
	/// </remarks>
	public const int DefaultDrainTimeoutSeconds = 24;

	/// <summary>
	/// Gets or sets the timeout in seconds to wait for pending messages to drain during shutdown.
	/// </summary>
	/// <value> The drain timeout in seconds. Default is 24 seconds. </value>
	/// <remarks>
	/// <para>
	/// During graceful shutdown, the service will wait up to this duration for transport adapters
	/// to complete processing any in-flight messages before forcing a stop.
	/// </para>
	/// <para>
	/// This budget must stay strictly inside the host's shutdown budget. The host cancels the shutdown
	/// token at <c>HostOptions.ShutdownTimeout</c> (30 seconds by
	/// default), so a drain of 30 seconds would be abandoned mid-drain rather than running to completion.
	/// The default of 24 seconds is 80% of the host default, leaving 20% as margin.
	/// </para>
	/// <para>
	/// The two settings are related but not linked: changing
	/// <c>HostOptions.ShutdownTimeout</c> does NOT move this value.
	/// If you raise or lower the host shutdown budget, set this to at most 80% of the new value; a drain
	/// budget at or above the host's cannot be honoured, because the host stops waiting first.
	/// </para>
	/// </remarks>
	public int DrainTimeoutSeconds { get; set; } = DefaultDrainTimeoutSeconds;

	/// <summary>
	/// Gets the drain timeout as a <see cref="TimeSpan"/>.
	/// </summary>
	/// <value> The drain timeout duration. </value>
	public TimeSpan DrainTimeout => TimeSpan.FromSeconds(DrainTimeoutSeconds);

	/// <summary>
	/// Gets or sets a value indicating whether to throw an exception if a transport adapter
	/// fails to start.
	/// </summary>
	/// <value>
	/// <see langword="true"/> to throw on startup failure and prevent the application from starting;
	/// <see langword="false"/> to log the error and continue with remaining adapters.
	/// Default is <see langword="true"/>.
	/// </value>
	/// <remarks>
	/// <para>
	/// In production environments, it is recommended to keep this as <see langword="true"/>
	/// to ensure all required transports are operational before accepting traffic.
	/// </para>
	/// </remarks>
	public bool ThrowOnStartupFailure { get; set; } = true;
}
