// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// What every tool shares: the one JSON contract, the scope factory, the limits and the diagnostics.
/// </summary>
internal sealed partial class AgentToolRuntime
{
	// The existing Dispatch meter. A refusal before dispatch is otherwise invisible to dispatch telemetry.
	private static readonly Meter DispatchMeter = new("Excalibur.Dispatch.Core");

	private static readonly Counter<long> Invocations = DispatchMeter.CreateCounter<long>(
		"dispatch.agent_tools.invocations",
		description: "Agent tool invocations by tool and outcome.");

	private readonly Lazy<JsonSerializerOptions> _jsonOptions;
	private readonly Lazy<AgentToolsOptions> _options;
	private readonly Lazy<IGrantRequirementInspector[]> _inspectors;
	private readonly IServiceProvider _services;
	private long _argumentReads;
	private readonly ILogger _logger;

	public AgentToolRuntime(
		AgentToolRegistry registry,
		IServiceProvider services,
		IServiceScopeFactory scopeFactory,
		ILoggerFactory loggerFactory)
	{
		Registry = registry;
		ScopeFactory = scopeFactory;
		_services = services;
		_inspectors = new Lazy<IGrantRequirementInspector[]>(() => [.. services.GetServices<IGrantRequirementInspector>()]);

		// Resolved on first read, not injected: the options' validator depends on this type.
		_options = new Lazy<AgentToolsOptions>(() => services.GetRequiredService<IOptions<AgentToolsOptions>>().Value);
		_logger = loggerFactory.CreateLogger("Excalibur.Dispatch.AgentTools");
		_jsonOptions = new Lazy<JsonSerializerOptions>(() => AgentToolJson.CreateOptions(
			registry.Resolver
				?? services.GetKeyedService<IJsonTypeInfoResolver>(EventSerializationDefaults.TypeInfoResolverServiceKey),
			registry.EnumConverters));
	}

	internal AgentToolRegistry Registry { get; }

	internal IServiceScopeFactory ScopeFactory { get; }

	internal JsonSerializerOptions JsonOptions => _jsonOptions.Value;

	/// <summary>Gets the limits. The first read runs start-up validation when the host has not already run it.</summary>
	internal AgentToolsOptions Options => _options.Value;

	/// <summary>Gets how many times a call's arguments were handed to the reader.</summary>
	internal long ArgumentReads => Interlocked.Read(ref _argumentReads);

	internal void CountArgumentRead() => Interlocked.Increment(ref _argumentReads);

	/// <summary>
	/// Whether an authorization package reports the message type as authorized by grants.
	/// </summary>
	internal bool RequiresGrant(Type messageType)
	{
		foreach (var inspector in _inspectors.Value)
		{
			if (inspector.RequiresGrant(messageType))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Whether the core authorization middleware is registered and, by its own type-level rule, refuses a
	/// caller that is not authenticated for this message type.
	/// </summary>
	internal bool DeniesUnauthenticatedCaller(Type messageType) =>
		_services.GetService<IServiceProviderIsService>() is { } isService
		&& isService.IsService(typeof(AuthorizationMiddleware))
		&& AuthorizationMiddleware.DeniesUnauthenticatedCaller(
			messageType, _services.GetRequiredService<IOptions<AuthorizationOptions>>().Value);

	internal static void Count(string toolName, string status) =>
		Invocations.Add(1, new KeyValuePair<string, object?>("tool", toolName), new KeyValuePair<string, object?>("status", status));

	[LoggerMessage(2800, LogLevel.Warning,
		"Agent tool {ToolName} ended as {Status} ({Code}). CallId:{CallId} CorrelationId:{CorrelationId} TenantId:{TenantId} UserId:{UserId} Member:{Member}")]
	internal partial void LogOutcome(
		string toolName, string status, string code, string? callId, string correlationId, string? tenantId, string? userId, string? member);

	[LoggerMessage(2801, LogLevel.Error, "Agent tool {ToolName} failed unexpectedly. CorrelationId:{CorrelationId}")]
	internal partial void LogUnexpectedFailure(string toolName, string correlationId, Exception exception);

	[LoggerMessage(2802, LogLevel.Warning, "The caller resolver for agent tool {ToolName} failed or timed out. CorrelationId:{CorrelationId}")]
	internal partial void LogCallerResolutionFailed(string toolName, string correlationId, Exception? exception);

	[LoggerMessage(2803, LogLevel.Debug, "Agent tool {ToolName}: the host supplied no service provider. CorrelationId:{CorrelationId}")]
	internal partial void LogNoHostServices(string toolName, string correlationId);

	[LoggerMessage(2804, LogLevel.Warning,
		"Agent tool {ToolName} completed, but its result could not be returned ({Code}). CorrelationId:{CorrelationId}")]
	internal partial void LogResultOmitted(string toolName, string code, string correlationId, Exception? exception);

	[LoggerMessage(2805, LogLevel.Warning,
		"Agent tool {ToolName} was handled without passing the agent tool guard. The pipeline that handled it does not seat the guard before the handler. CorrelationId:{CorrelationId}")]
	internal partial void LogGuardDidNotRun(string toolName, string correlationId);

	[LoggerMessage(2806, LogLevel.Debug, "Agent tool {ToolName}: the message type refused the arguments. CorrelationId:{CorrelationId}")]
	internal partial void LogArgumentsRefused(string toolName, string correlationId);
}
