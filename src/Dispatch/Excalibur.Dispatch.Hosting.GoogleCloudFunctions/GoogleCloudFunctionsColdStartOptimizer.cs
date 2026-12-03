// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0



namespace Excalibur.Dispatch.Hosting.GoogleCloudFunctions;

/// <summary>
/// Google Cloud Functions-specific cold start optimization implementation.
/// </summary>
/// <remarks>
/// Extends <see cref="ColdStartOptimizerBase"/>, which composes the dispatch pipeline, by reading the Google Cloud Functions environment. It creates no SDK clients.
/// </remarks>
/// <param name="serviceProvider">The service provider for DI container access.</param>
/// <param name="logger">The logger instance.</param>
internal partial class GoogleCloudFunctionsColdStartOptimizer(
	IServiceProvider serviceProvider,
	ILogger<GoogleCloudFunctionsColdStartOptimizer> logger) : ColdStartOptimizerBase(serviceProvider, logger)
{
	private readonly ILogger<GoogleCloudFunctionsColdStartOptimizer> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

	/// <inheritdoc />
	public override bool IsEnabled =>
		!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FUNCTION_NAME")) &&
		!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FUNCTION_TARGET"));

	/// <inheritdoc />
	protected override string PlatformName => "Google Cloud Functions";

	/// <inheritdoc />
	protected override Task WarmupPlatformSdkAsync()
	{
		LogGcpSdkWarmupStarting();

		try
		{
			var projectId = Environment.GetEnvironmentVariable("GCP_PROJECT") ??
							Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT");
			if (!string.IsNullOrEmpty(projectId))
			{
				LogCloudTraceEnabled();
			}

			_ = Environment.GetEnvironmentVariable("FUNCTION_TARGET");
			_ = Environment.GetEnvironmentVariable("FUNCTION_REGION");
			_ = Environment.GetEnvironmentVariable("K_SERVICE");
			_ = Environment.GetEnvironmentVariable("K_REVISION");

			LogGcpSdkWarmupCompleted();
		}
		catch (Exception ex)
		{
			LogGcpSdkWarmupFailed(ex);
		}

		return Task.CompletedTask;
	}

	[LoggerMessage(GoogleCloudFunctionsEventId.GcpSdkWarmupStarting, LogLevel.Debug, "Reading the Google Cloud Functions environment")]
	private partial void LogGcpSdkWarmupStarting();

	[LoggerMessage(GoogleCloudFunctionsEventId.GcpSdkWarmupCompleted, LogLevel.Debug, "Google Cloud Functions environment read")]
	private partial void LogGcpSdkWarmupCompleted();

	[LoggerMessage(GoogleCloudFunctionsEventId.GcpSdkWarmupFailed, LogLevel.Warning, "Reading the Google Cloud Functions environment failed")]
	private partial void LogGcpSdkWarmupFailed(Exception ex);

	[LoggerMessage(GoogleCloudFunctionsEventId.CloudTraceEnabled, LogLevel.Debug, "Cloud Trace is enabled")]
	private partial void LogCloudTraceEnabled();
}
