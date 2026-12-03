// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Hosting.Serverless;

/// <summary>
/// Shared base class for cold start optimizers across serverless platforms.
/// </summary>
/// <remarks>
/// <para>
/// Warm-up resolves <see cref="IDispatcher"/> and <see cref="IDispatchPipeline"/> from the container, which
/// composes every configured pipeline and constructs its middleware: the work the first invocation would
/// otherwise pay for. It dispatches no message, so no handler or middleware runs and nothing is audited,
/// counted or authorized on a synthetic message.
/// </para>
/// <para>Subclasses override <see cref="IsEnabled"/> and <see cref="WarmupPlatformSdkAsync"/>
/// to provide platform-specific behavior.</para>
/// </remarks>
public abstract partial class ColdStartOptimizerBase : IColdStartOptimizer
{
	private readonly IServiceProvider _serviceProvider;
	private readonly ILogger _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="ColdStartOptimizerBase"/> class.
	/// </summary>
	/// <param name="serviceProvider">The service provider for DI container access.</param>
	/// <param name="logger">The logger instance.</param>
	protected ColdStartOptimizerBase(IServiceProvider serviceProvider, ILogger logger)
	{
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	public abstract bool IsEnabled { get; }

	/// <inheritdoc />
	public async Task OptimizeAsync()
	{
		if (!IsEnabled)
		{
			LogOptimizationDisabled(PlatformName);
			return;
		}

		LogOptimizationStarting(PlatformName);
		await WarmupAsync().ConfigureAwait(false);
		LogOptimizationCompleted(PlatformName);
	}

	/// <inheritdoc />
	public async Task WarmupAsync()
	{
		if (!IsEnabled)
		{
			return;
		}

		LogWarmingUpServices(PlatformName);

		// 1. Compose the dispatcher and its pipelines.
		WarmupDispatchPipeline();

		// 2. Platform-specific warmup.
		await WarmupPlatformSdkAsync().ConfigureAwait(false);

		LogServicesWarmedUp(PlatformName);
	}

	/// <summary>
	/// Gets the platform display name for logging (e.g. "AWS Lambda", "Azure Functions").
	/// </summary>
	protected abstract string PlatformName { get; }

	/// <summary>
	/// Warms up platform-specific SDK clients and environment.
	/// Override in subclasses to pre-warm AWS, Azure, or GCP SDK clients.
	/// </summary>
	/// <returns>A task representing the async warmup operation.</returns>
	protected abstract Task WarmupPlatformSdkAsync();

	/// <summary>
	/// Resolves the dispatcher and the default pipeline, which composes every configured pipeline and constructs
	/// its middleware. A composition failure is logged and left for the first invocation to report.
	/// </summary>
	private void WarmupDispatchPipeline()
	{
		LogSingletonWarmupStarting();

		try
		{
			_ = _serviceProvider.GetService<IDispatcher>();
			_ = _serviceProvider.GetService<IDispatchPipeline>();

			LogSingletonWarmupCompleted();
		}
		catch (Exception ex)
		{
			LogSingletonWarmupFailed(ex);
		}
	}

	// Source-generated logging methods for shared cold start optimizer
	[LoggerMessage(ServerlessEventId.ColdStartOptimizationEnabled, LogLevel.Debug,
		"{PlatformName} cold start optimization is disabled")]
	private partial void LogOptimizationDisabled(string platformName);

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 10, LogLevel.Debug,
		"Starting {PlatformName} cold start optimization")]
	private partial void LogOptimizationStarting(string platformName);

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 11, LogLevel.Debug,
		"{PlatformName} cold start optimization completed")]
	private partial void LogOptimizationCompleted(string platformName);

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 12, LogLevel.Debug,
		"Warming up {PlatformName} services")]
	private partial void LogWarmingUpServices(string platformName);

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 13, LogLevel.Debug,
		"{PlatformName} services warmed up")]
	private partial void LogServicesWarmedUp(string platformName);

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 14, LogLevel.Debug,
		"Starting dispatch pipeline warmup")]
	private partial void LogSingletonWarmupStarting();

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 15, LogLevel.Debug,
		"Dispatch pipeline warmup completed")]
	private partial void LogSingletonWarmupCompleted();

	[LoggerMessage(ServerlessEventId.ColdStartOptimizationCompleted + 16, LogLevel.Warning,
		"Dispatch pipeline warmup failed; the first invocation will report the composition error")]
	private partial void LogSingletonWarmupFailed(Exception ex);
}
