// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0



namespace Excalibur.Dispatch.Hosting.GoogleCloudFunctions;

/// <summary>
/// Google Cloud Functions specific implementation of serverless context.
/// </summary>
internal sealed class GoogleCloudFunctionsServerlessContext : ServerlessContextBase
{
	private readonly string _requestId;
	private readonly DateTimeOffset _executionDeadline;

	/// <summary>
	/// Initializes a new instance of the <see cref="GoogleCloudFunctionsServerlessContext" /> class.
	/// </summary>
	/// <param name="httpContext"> The HTTP context from Google Cloud Functions. </param>
	/// <param name="logger"> The logger instance. </param>
	public GoogleCloudFunctionsServerlessContext(object httpContext, ILogger logger)
		: base(httpContext, ServerlessPlatform.GoogleCloudFunctions, logger)
	{
		// The request's own identifier: an environment variable is process-wide, so every invocation an
		// instance serves would share it.
		_requestId = httpContext is Microsoft.AspNetCore.Http.HttpContext { TraceIdentifier: { Length: > 0 } traceIdentifier }
			? traceIdentifier
			: Guid.NewGuid().ToString();

		// Default 60 seconds when the platform does not report the configured timeout.
		var timeout = int.TryParse(Environment.GetEnvironmentVariable("FUNCTION_TIMEOUT_SEC"), out var timeoutSec) && timeoutSec > 0
			? TimeSpan.FromSeconds(timeoutSec)
			: TimeSpan.FromMinutes(1);
		_executionDeadline = DateTimeOffset.UtcNow.Add(timeout);
	}

	/// <inheritdoc />
	/// <remarks>Captured once per invocation: the HTTP request's trace identifier, or a new identifier when there is no request.</remarks>
	public override string RequestId => _requestId;

	/// <inheritdoc />
	public override string FunctionName =>
		Environment.GetEnvironmentVariable("FUNCTION_NAME") ??
		Environment.GetEnvironmentVariable("K_SERVICE") ??
		"unknown";

	/// <inheritdoc />
	public override string FunctionVersion =>
		Environment.GetEnvironmentVariable("K_REVISION") ?? "1";

	/// <inheritdoc />
	public override string InvokedFunctionArn
	{
		get
		{
			var projectId = Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT");
			var region = Environment.GetEnvironmentVariable("GOOGLE_CLOUD_REGION") ?? Region;
			var functionName = FunctionName;

			if (!string.IsNullOrEmpty(projectId))
			{
				return $"projects/{projectId}/locations/{region}/functions/{functionName}";
			}

			return $"projects/unknown/locations/{region}/functions/{functionName}";
		}
	}

	/// <inheritdoc />
	public override int MemoryLimitInMB
	{
		get
		{
			// Google Cloud Functions memory limit from environment variable
			var memoryStr = Environment.GetEnvironmentVariable("FUNCTION_MEMORY_MB");
			if (int.TryParse(memoryStr, out var memory))
			{
				return memory;
			}

			return 256; // Default memory limit
		}
	}

	/// <inheritdoc />
	public override string LogGroupName
	{
		get
		{
			var projectId = Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT");
			return $"projects/{projectId}/logs/cloudfunctions.googleapis.com%2Fcloud-functions";
		}
	}

	/// <inheritdoc />
	public override string LogStreamName =>
		$"{FunctionName}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmm}";

	/// <inheritdoc />
	public override string CloudProvider => "Google Cloud";

	/// <inheritdoc />
	public override string Region =>
		Environment.GetEnvironmentVariable("GOOGLE_CLOUD_REGION") ??
		Environment.GetEnvironmentVariable("FUNCTION_REGION") ??
		"us-central1";

	/// <inheritdoc />
	public override string AccountId =>
		Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT") ?? "unknown";

	/// <inheritdoc />
	/// <remarks>Captured once, when the invocation starts, from <c>FUNCTION_TIMEOUT_SEC</c>; 60 seconds when it is not set.</remarks>
	public override DateTimeOffset ExecutionDeadline => _executionDeadline;

	/// <inheritdoc />
	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			// Google Cloud Functions context doesn't require explicit disposal
		}

		base.Dispose(disposing);
	}
}
