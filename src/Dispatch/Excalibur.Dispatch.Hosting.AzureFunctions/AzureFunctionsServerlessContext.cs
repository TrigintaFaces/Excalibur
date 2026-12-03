// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;

using Microsoft.Azure.Functions.Worker;

namespace Excalibur.Dispatch.Hosting.AzureFunctions;

/// <summary>
/// Azure Functions specific implementation of serverless context.
/// </summary>
internal sealed class AzureFunctionsServerlessContext : ServerlessContextBase
{
	private const string FunctionTimeoutSetting = "AzureFunctionsJobHost__functionTimeout";
	private static readonly TimeSpan ConsumptionDefaultTimeout = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

	// host.json does not change while the process runs, so it is read once per process, not per invocation.
	private static readonly Lazy<TimeSpan?> s_hostJsonFunctionTimeout = new(ReadHostJsonFunctionTimeout);

	private readonly FunctionContext _functionContext;
	private readonly string _requestId;
	private readonly DateTimeOffset _executionDeadline;

	/// <summary>
	/// Initializes a new instance of the <see cref="AzureFunctionsServerlessContext" /> class.
	/// </summary>
	/// <param name="functionContext"> The Azure Functions context. </param>
	/// <param name="logger"> The logger instance. </param>
	public AzureFunctionsServerlessContext(object functionContext, ILogger logger)
		: base(functionContext, ServerlessPlatform.AzureFunctions, logger)
	{
		if (functionContext is FunctionContext context)
		{
			_functionContext = context;
			_requestId = context.InvocationId;
			var timeout = ResolveFunctionTimeout();
			_executionDeadline = timeout == Timeout.InfiniteTimeSpan
				? DateTimeOffset.MaxValue
				: DateTimeOffset.UtcNow.Add(timeout);
		}
		else
		{
			throw new ArgumentException(ErrorConstants.FunctionContextMustBeFunctionContext, nameof(functionContext));
		}
	}

	/// <inheritdoc />
	/// <remarks>The invocation id, which identifies this execution; the function id names the function and is shared by every invocation of it.</remarks>
	public override string RequestId => _requestId;

	/// <inheritdoc />
	public override string FunctionName =>
		_functionContext.FunctionDefinition?.Name ?? Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME") ?? "unknown";

	/// <inheritdoc />
	public override string FunctionVersion =>
		Environment.GetEnvironmentVariable("WEBSITE_SLOT_NAME") ?? "Production";

	/// <inheritdoc />
	public override string InvokedFunctionArn
	{
		get
		{
			var siteName = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME");
			var resourceGroup = Environment.GetEnvironmentVariable("WEBSITE_RESOURCE_GROUP");
			var subscriptionId = Environment.GetEnvironmentVariable("WEBSITE_OWNER_NAME")?.Split('+').FirstOrDefault();

			if (!string.IsNullOrEmpty(siteName) && !string.IsNullOrEmpty(resourceGroup) && !string.IsNullOrEmpty(subscriptionId))
			{
				return
					$"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.Web/sites/{siteName}/functions/{FunctionName}";
			}

			return
				$"/subscriptions/unknown/resourceGroups/unknown/providers/Microsoft.Web/sites/{siteName ?? "unknown"}/functions/{FunctionName}";
		}
	}

	/// <inheritdoc />
	public override int MemoryLimitInMB
	{
		get
		{
			// Azure Functions memory limit varies by plan
			var planType = Environment.GetEnvironmentVariable("WEBSITE_SKU");
			return planType switch
			{
				"Dynamic" => 1536, // Consumption plan
				"ElasticPremium" => 3584, // Premium plan
				_ => 1536, // Default to consumption
			};
		}
	}

	/// <inheritdoc />
	public override string LogGroupName
	{
		get
		{
			var siteName = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME");
			return $"/subscriptions/{AccountId}/resourceGroups/{Region}/providers/Microsoft.Web/sites/{siteName}/functions/{FunctionName}";
		}
	}

	/// <inheritdoc />
	public override string LogStreamName =>
		$"{FunctionName}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmm}";

	/// <inheritdoc />
	public override string CloudProvider => "Azure";

	/// <inheritdoc />
	public override string Region =>
		Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME")?.Split('-').LastOrDefault() ??
		Environment.GetEnvironmentVariable("REGION_NAME") ??
		"eastus";

	/// <inheritdoc />
	public override string AccountId
	{
		get
		{
			var ownerName = Environment.GetEnvironmentVariable("WEBSITE_OWNER_NAME");
			if (!string.IsNullOrEmpty(ownerName))
			{
				var parts = ownerName.Split('+');
				if (parts.Length > 0)
				{
					return parts[0];
				}
			}

			return "unknown";
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// Captured once, when the invocation starts, from the function app's <c>functionTimeout</c>: the
	/// <c>AzureFunctionsJobHost__functionTimeout</c> app setting when set, otherwise <c>host.json</c>, otherwise
	/// the plan default (5 minutes on the Consumption plan, 30 minutes on every other plan). A timeout of
	/// <c>-1</c> is unbounded.
	/// </remarks>
	public override DateTimeOffset ExecutionDeadline => _executionDeadline;

	/// <summary>
	/// Reads <c>functionTimeout</c> from the text of a <c>host.json</c> file.
	/// </summary>
	/// <returns>The timeout, <see cref="Timeout.InfiniteTimeSpan"/> for <c>-1</c>, or <see langword="null"/> when absent or unreadable.</returns>
	internal static TimeSpan? ParseHostJsonFunctionTimeout(string hostJson)
	{
		try
		{
			using var document = JsonDocument.Parse(hostJson);
			return document.RootElement.ValueKind == JsonValueKind.Object
				&& document.RootElement.TryGetProperty("functionTimeout", out var value)
				&& value.ValueKind == JsonValueKind.String
					? ParseFunctionTimeout(value.GetString())
					: null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static TimeSpan ResolveFunctionTimeout() =>
		ParseFunctionTimeout(Environment.GetEnvironmentVariable(FunctionTimeoutSetting))
		?? s_hostJsonFunctionTimeout.Value
		?? (string.Equals(Environment.GetEnvironmentVariable("WEBSITE_SKU"), "Dynamic", StringComparison.Ordinal)
			? ConsumptionDefaultTimeout
			: DefaultTimeout);

	private static TimeSpan? ParseFunctionTimeout(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}

		if (string.Equals(value.Trim(), "-1", StringComparison.Ordinal))
		{
			return Timeout.InfiniteTimeSpan;
		}

		return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var timeout) && timeout > TimeSpan.Zero ? timeout : null;
	}

	private static TimeSpan? ReadHostJsonFunctionTimeout()
	{
		try
		{
			var path = Path.Combine(AppContext.BaseDirectory, "host.json");
			return File.Exists(path) ? ParseHostJsonFunctionTimeout(File.ReadAllText(path)) : null;
		}
		catch (IOException)
		{
			return null;
		}
		catch (UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>
	/// Gets the Azure-specific Function context.
	/// </summary>
	public FunctionContext FunctionContext => _functionContext;

	/// <summary>
	/// Gets the trace context for distributed tracing.
	/// </summary>
	public override Serverless.TraceContext? TraceContext
	{
		get
		{
			var traceParent = _functionContext.TraceContext?.TraceParent;
			if (string.IsNullOrEmpty(traceParent))
			{
				return null;
			}

			// Parse W3C trace context format: version-traceid-spanid-flags
			var parts = traceParent.Split('-');
			if (parts.Length >= 4)
			{
				return new Serverless.TraceContext
				{
					TraceId = parts[1],
					SpanId = parts[2],
					TraceFlags = parts[3],
					TraceState = _functionContext.TraceContext?.TraceState
				};
			}

			return null;
		}
	}

	/// <inheritdoc />
	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			// Azure Functions context doesn't require explicit disposal but we can perform any cleanup here if needed
		}

		base.Dispose(disposing);
	}
}
