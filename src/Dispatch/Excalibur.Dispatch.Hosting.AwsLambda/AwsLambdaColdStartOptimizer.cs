// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Hosting.AwsLambda;

/// <summary>
/// AWS Lambda-specific cold start optimization implementation.
/// </summary>
/// <remarks>
/// Extends <see cref="ColdStartOptimizerBase"/>, which composes the dispatch pipeline, by reading the
/// Lambda environment and logging whether X-Ray tracing is active. It creates no AWS SDK clients.
/// </remarks>
/// <param name="serviceProvider">The service provider for DI container access.</param>
/// <param name="options">The AWS Lambda options carrying the cold-start-optimization flag.</param>
/// <param name="logger">The logger instance.</param>
internal partial class AwsLambdaColdStartOptimizer(
	IServiceProvider serviceProvider,
	IOptions<AwsLambdaOptions> options,
	ILogger<AwsLambdaColdStartOptimizer> logger) : ColdStartOptimizerBase(serviceProvider, logger)
{
	private readonly AwsLambdaOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
	private readonly ILogger<AwsLambdaColdStartOptimizer> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

	/// <inheritdoc />
	// the "running on AWS Lambda?" decision is read from configuration (an Options flag defaulted at
	// the composition root from AWS_LAMBDA_FUNCTION_NAME), not a direct environment read on each evaluation.
	public override bool IsEnabled => _options.ColdStartOptimizationEnabled;

	/// <inheritdoc />
	protected override string PlatformName => "AWS Lambda";

	/// <inheritdoc />
	protected override Task WarmupPlatformSdkAsync()
	{
		LogAwsSdkWarmupStarting();

		try
		{
			var xrayTraceId = Environment.GetEnvironmentVariable("_X_AMZN_TRACE_ID");
			if (!string.IsNullOrEmpty(xrayTraceId))
			{
				LogXRayTracingEnabled();
			}

			_ = Environment.GetEnvironmentVariable("AWS_REGION");
			_ = Environment.GetEnvironmentVariable("AWS_EXECUTION_ENV");
			_ = Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_MEMORY_SIZE");

			LogAwsSdkWarmupCompleted();
		}
		catch (Exception ex)
		{
			LogAwsSdkWarmupFailed(ex);
		}

		return Task.CompletedTask;
	}

	[LoggerMessage(AwsLambdaEventId.AwsSdkWarmupStarting, Microsoft.Extensions.Logging.LogLevel.Debug,
		"Reading the AWS Lambda environment")]
	private partial void LogAwsSdkWarmupStarting();

	[LoggerMessage(AwsLambdaEventId.AwsSdkWarmupCompleted, Microsoft.Extensions.Logging.LogLevel.Debug,
		"AWS Lambda environment read")]
	private partial void LogAwsSdkWarmupCompleted();

	[LoggerMessage(AwsLambdaEventId.AwsSdkWarmupFailed, Microsoft.Extensions.Logging.LogLevel.Warning,
		"Reading the AWS Lambda environment failed")]
	private partial void LogAwsSdkWarmupFailed(Exception ex);

	[LoggerMessage(AwsLambdaEventId.XRayTracingEnabled, Microsoft.Extensions.Logging.LogLevel.Debug,
		"X-Ray tracing is enabled")]
	private partial void LogXRayTracingEnabled();
}
