// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Claims;

using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Validation;


namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>Allows a principal that holds the role named by <see cref="RequiredRole"/>.</summary>
public sealed class RoleAuthorizationService : IAuthorizationService
{
	public string RequiredRole { get; set; } = "teller";

	public ConcurrentQueue<string?> Evaluated { get; } = new();

	public Task<Excalibur.Dispatch.Middleware.Auth.AuthorizationResult> AuthorizeAsync(
		IDispatchMessage message, IMessageContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
	{
		Evaluated.Enqueue(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value);
		return Task.FromResult(principal.IsInRole(RequiredRole)
			? Excalibur.Dispatch.Middleware.Auth.AuthorizationResult.Success()
			: Excalibur.Dispatch.Middleware.Auth.AuthorizationResult.Failure("role required"));
	}
}

/// <summary>What the scripted stages should do to the next message they see.</summary>
public sealed class Script
{
	/// <summary>Gets or sets a result returned instead of calling the handler.</summary>
	public Func<IMessageResult>? ShortCircuit { get; set; }

	/// <summary>Gets or sets a value indicating whether to record an authorization decision the way a grant authorizer does.</summary>
	public bool RecordForeignAuthorization { get; set; }

	public ConcurrentQueue<string> Stages { get; } = new();
}

/// <summary>A stage that records that it ran, and can short-circuit with a scripted result.</summary>
public abstract class ScriptedMiddleware(Script script, string name) : IDispatchMiddleware
{
	public abstract DispatchMiddlewareStage? Stage { get; }

	public ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
	{
		script.Stages.Enqueue(name + ":" + message.GetType().Name);
		if (Stage == DispatchMiddlewareStage.Authorization && script.RecordForeignAuthorization)
		{
			context.AuthorizationResult(Excalibur.Dispatch.AuthorizationResult.Success());
		}

		return Stage == DispatchMiddlewareStage.Processing && script.ShortCircuit is { } shortCircuit
			? new ValueTask<IMessageResult>(shortCircuit())
			: nextDelegate(message, context, cancellationToken);
	}
}

public sealed class PreProcessingStage(Script script) : ScriptedMiddleware(script, "pre")
{
	public override DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;
}

public sealed class AuthorizationStage(Script script) : ScriptedMiddleware(script, "authz")
{
	public override DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Authorization;
}

public sealed class ProcessingStage(Script script) : ScriptedMiddleware(script, "processing")
{
	public override DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;
}

/// <summary>A result with a chosen disposition, as an inbox or a background stage reports one.</summary>
public sealed class DispositionResult(MessageDisposition disposition) : IMessageResult
{
	public bool Succeeded => true;

	public string? ErrorMessage => null;

	public MessageDisposition Disposition => disposition;

	public object? ValidationResult => null;

	public object? AuthorizationResult => null;

	public IMessageProblemDetails? ProblemDetails => null;
}

internal static class Problems
{
	internal static IMessageResult NotFound() => MessageResult.Failed(new MessageProblemDetails
	{
		Type = ProblemDetailsTypes.NotFound,
		Title = "Not found",
		Status = 404,
		ErrorCode = 404,
		Detail = "There is no account with that number.",
		Instance = string.Empty,
	});

	internal static IMessageResult Invalid() => MessageResult.Failed(
		new MessageProblemDetails
		{
			Type = ProblemDetailsTypes.Validation,
			Title = "Validation failed",
			Status = 400,
			ErrorCode = 400,
			Detail = "Validation failed",
			Instance = string.Empty,
		},
		SerializableValidationResult.Failed(new ValidationError("Behaviour", "Behaviour is not one this tool knows.")),
		authorizationResult: null);
}
