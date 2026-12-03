// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Validation;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// An AI function whose every invocation is one dispatch of <typeparamref name="TMessage"/> through the pipeline.
/// </summary>
/// <remarks>
/// The order of an invocation is fixed: resolve the caller, validate the tenant, read the arguments, dispatch,
/// report. Every step before the dispatch can refuse and nothing has happened. Once the dispatch has returned
/// success the only thing this type may say is <c>completed</c>: it does not throw and does not refuse after
/// that point, because a model told anything else would run a committed operation again.
/// </remarks>
internal abstract class DispatchAgentTool<TMessage> : AIFunction
	where TMessage : IDispatchMessage
{
	private readonly AgentToolRuntime _runtime;
	private readonly AgentToolRegistration _registration;
	private const string GrantRefusal =
		"This tool is authorized by grants, and grant-authorized tools are not supported yet. Tools authorized by roles or policies are. Do not call it again.";

	private readonly Lazy<Contract> _contract;

	protected DispatchAgentTool(AgentToolRuntime runtime, AgentToolRegistration registration)
	{
		_runtime = runtime;
		_registration = registration;
		_contract = new Lazy<Contract>(BuildContract);
	}

	/// <inheritdoc />
	public override string Name => _registration.Name!;

	/// <inheritdoc />
	public override string Description => _registration.Description!;

	/// <inheritdoc />
	public override JsonElement JsonSchema => _contract.Value.Schema;

	/// <inheritdoc />
	public override JsonElement? ReturnJsonSchema => _contract.Value.ReturnSchema;

	/// <summary>
	/// Dispatches the message through <see cref="IDispatcher"/> and returns the result with its value.
	/// </summary>
	protected abstract ValueTask<(IMessageResult Result, object? Value)> DispatchAsync(
		IDispatcher dispatcher, TMessage message, IMessageContext context, CancellationToken cancellationToken);

	/// <inheritdoc />
	protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(arguments);
		cancellationToken.ThrowIfCancellationRequested();

		var toolName = Name;
		var reference = Guid.NewGuid().ToString();
		var limits = _runtime.Options;
		var contract = _contract.Value;
		var callId = arguments.Context is { } hostContext
			&& hostContext.TryGetValue(AgentToolInvocationContext.CallIdContextKey, out var suppliedCallId)
				? suppliedCallId as string
				: null;

		if (arguments.Services is null)
		{
			_runtime.LogNoHostServices(toolName, reference);
		}

		// The scope is always this invocation's own. The provider a host attaches belongs to whichever request
		// built the agent, so handing it to the pipeline would run this caller's message in another caller's scope.
		var scope = _runtime.ScopeFactory.CreateAsyncScope();
		await using (scope.ConfigureAwait(false))
		{
			var caller = await ResolveCallerAsync(scope.ServiceProvider, toolName, arguments.Services, callId, reference, limits, cancellationToken)
				.ConfigureAwait(false);
			if (caller is null)
			{
				return Refuse(
					AgentToolEnvelope.Unauthenticated,
					"This tool can be used only on behalf of a known caller, and none was established for this call.",
					AgentToolEnvelope.RetryNever, reference, callId, caller: null, member: null);
			}

			// Everything that can be decided from the tool and the caller is decided here, before the model's
			// arguments are handed to the reader. These checks only refuse earlier what the pipeline refuses
			// anyway: the pipeline's authorization still runs for every call that gets past them.
			if (contract.DeniesUnauthenticatedCaller && caller.Principal.Identity?.IsAuthenticated != true)
			{
				return Refuse(
					AgentToolEnvelope.Unauthenticated,
					"This tool can be used only on behalf of a known caller, and none was established for this call.",
					AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
			}

			if (caller.TenantId is not null)
			{
				try
				{
					_ = new TenantId(caller.TenantId);
				}
				catch (ArgumentException)
				{
					return Refuse(
						AgentToolEnvelope.InvalidTenant,
						"The tenant established for this call is not a valid tenant identifier.",
						AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
				}
			}

			if (_runtime.RequiresGrant(typeof(TMessage)))
			{
				return Refuse(
					AgentToolEnvelope.GrantAuthorizationUnsupported,
					GrantRefusal, AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
			}

			_runtime.CountArgumentRead();
			if (!AgentToolJson.TryRead(arguments, contract.MessageInfo, contract.Schema, out var read, out var argumentError)
				|| read is not TMessage message)
			{
				_runtime.LogArgumentsRefused(toolName, reference);
				return Refuse(
					AgentToolEnvelope.InvalidArguments,
					argumentError.Message ?? "The arguments do not match this tool's schema. Compare them with the schema and call again.",
					AgentToolEnvelope.RetryAfterFixingArguments, reference, callId, caller, argumentError.Member);
			}

			return await DispatchAndReportAsync(scope.ServiceProvider, message, caller, contract, limits, reference, callId, cancellationToken)
				.ConfigureAwait(false);
		}
	}

	private async ValueTask<JsonElement> DispatchAndReportAsync(
		IServiceProvider scopedServices,
		TMessage message,
		AgentToolCaller caller,
		Contract contract,
		AgentToolsOptions limits,
		string reference,
		string? callId,
		CancellationToken cancellationToken)
	{
		var toolName = Name;
		var invocation = new AgentToolInvocationFeature(toolName);
		var context = new MessageContext
		{
			CorrelationId = reference,
			RequestServices = scopedServices,
		};
		context.SetCaller(caller.Principal, caller.TenantId);
		context.Features[typeof(AgentToolInvocationFeature)] = invocation;

		// Telemetry and tenant-scoped stores read the identity feature. Authorization does not: it reads the caller.
		var identity = context.GetOrCreateIdentityFeature();
		identity.UserId = UserIdOf(caller.Principal);
		identity.TenantId = caller.TenantId;

		IMessageResult result;
		object? value;
		try
		{
			var dispatcher = scopedServices.GetRequiredService<IDispatcher>();
			(result, value) = await DispatchAsync(dispatcher, message, context, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (UnauthorizedAccessException)
		{
			return Refuse(
				AgentToolEnvelope.Forbidden,
				"The caller is not permitted to use this tool. Do not call it again for this request.",
				AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
		}
		catch (TenantRequiredException)
		{
			return Refuse(
				AgentToolEnvelope.InvalidTenant,
				"This tool needs a tenant and none was established for this call.",
				AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
		}
		catch (Exception ex)
		{
			// Unexpected, and before any reported success. The host sees a failure it can count; the model
			// sees none of the original text. The original goes to the log under the same reference.
			_runtime.LogUnexpectedFailure(toolName, reference, ex);
			AgentToolRuntime.Count(toolName, "error");
			throw new InvalidOperationException($"The tool '{toolName}' failed unexpectedly. Reference: {reference}.");
		}

		return Report(result, value, invocation, contract, limits, reference, callId, caller);
	}

	private static string? UserIdOf(ClaimsPrincipal principal) =>
		principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
		?? principal.FindFirst("sub")?.Value
		?? principal.Identity?.Name;

	private static bool IsUnexpected(IMessageProblemDetails? problem) =>
		problem is null
		|| problem.Status >= 500
		|| string.Equals(problem.Type, ProblemDetailsTypes.Internal, StringComparison.Ordinal)
		|| string.Equals(problem.Type, ProblemDetailsTypes.HandlerError, StringComparison.Ordinal);

	private static string RetryFor(IMessageProblemDetails problem) =>
		problem.Type is ProblemDetailsTypes.Timeout or ProblemDetailsTypes.RateLimited or ProblemDetailsTypes.Concurrency
			|| problem.Status is 408 or 409 or 429
				? AgentToolEnvelope.RetryLater
				: AgentToolEnvelope.RetryNever;

	private static List<KeyValuePair<string, string>>? MembersOf(object? validationResult)
	{
		if (validationResult is not IValidationResult { IsValid: false } validation)
		{
			return null;
		}

		var members = new List<KeyValuePair<string, string>>();
		foreach (var error in validation.Errors)
		{
			switch (error)
			{
				case ValidationError { PropertyName: { Length: > 0 } name } typed:
					members.Add(new(JsonNamingPolicy.CamelCase.ConvertName(name), typed.Message));
					break;
				case ValidationError typed:
					members.Add(new(string.Empty, typed.Message));
					break;
				case string text:
					members.Add(new(string.Empty, text));
					break;
			}
		}

		return members;
	}

	private async ValueTask<AgentToolCaller?> ResolveCallerAsync(
		IServiceProvider scopedServices,
		string toolName,
		IServiceProvider? hostServices,
		string? callId,
		string reference,
		AgentToolsOptions limits,
		CancellationToken cancellationToken)
	{
		using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		bounded.CancelAfter(limits.CallerResolutionTimeout);
		try
		{
			var resolver = scopedServices.GetRequiredService<IAgentToolCallerResolver>();
			return await resolver
				.ResolveAsync(new AgentToolInvocationContext(toolName, hostServices, callId), bounded.Token)
				.AsTask()
				.WaitAsync(bounded.Token)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			// A resolver that throws or runs out of time has not established a caller.
			_runtime.LogCallerResolutionFailed(toolName, reference, ex is OperationCanceledException ? null : ex);
			return null;
		}
	}

	private JsonElement Refuse(
		string code, string message, string retry, string reference, string? callId, AgentToolCaller? caller, string? member,
		IReadOnlyList<KeyValuePair<string, string>>? members = null,
		string status = AgentToolEnvelope.Refused)
	{
		_runtime.LogOutcome(
			Name, status, code, callId, reference, caller?.TenantId, caller is null ? null : UserIdOf(caller.Principal), member);
		AgentToolRuntime.Count(Name, status);
		return AgentToolEnvelope.Error(status, code, message, retry, reference, members);
	}

	private JsonElement Report(
		IMessageResult result,
		object? value,
		AgentToolInvocationFeature invocation,
		Contract contract,
		AgentToolsOptions limits,
		string reference,
		string? callId,
		AgentToolCaller caller)
	{
		if (!result.Succeeded)
		{
			return ReportFailure(result, invocation, reference, callId, caller);
		}

		// From here the dispatch has succeeded. Nothing below throws and nothing below refuses.
		switch (result.Disposition)
		{
			case MessageDisposition.AcceptedForBackgroundExecution:
				return ReportStatus(
					AgentToolEnvelope.Accepted,
					"The request was accepted and is running in the background. It has not finished yet. Do not call the tool again for the same request.",
					reference, callId, caller);
			case MessageDisposition.SuppressedAsDuplicate:
				return ReportStatus(
					AgentToolEnvelope.Duplicate,
					"This request was already carried out earlier. It was not carried out again. Do not call the tool again for the same request.",
					reference, callId, caller);
			case MessageDisposition.InFlightElsewhere:
				return ReportStatus(
					AgentToolEnvelope.InFlight,
					"This request is already being carried out. Do not call the tool again for the same request.",
					reference, callId, caller);
		}

		if (!invocation.GuardPassed && result.Disposition == MessageDisposition.Handled)
		{
			_runtime.LogGuardDidNotRun(Name, reference);
		}

		AgentToolRuntime.Count(Name, AgentToolEnvelope.Completed);

		if (contract.ResponseInfo is null)
		{
			return AgentToolEnvelope.CompletedWith(default);
		}

		try
		{
			var bytes = value is null ? [] : JsonSerializer.SerializeToUtf8Bytes(value, contract.ResponseInfo);
			if (bytes.Length > limits.MaxResultBytes)
			{
				_runtime.LogResultOmitted(Name, AgentToolEnvelope.ResultTooLarge, reference, exception: null);
				return AgentToolEnvelope.CompletedWithout(
					AgentToolEnvelope.ResultTooLarge,
					"The request was carried out. Its result is too large to return here. Do not call the tool again for the same request.",
					reference);
			}

			return AgentToolEnvelope.CompletedWith(bytes);
		}
		catch (Exception ex)
		{
			_runtime.LogResultOmitted(Name, AgentToolEnvelope.ResultUnavailable, reference, ex);
			return AgentToolEnvelope.CompletedWithout(
				AgentToolEnvelope.ResultUnavailable,
				"The request was carried out. Its result could not be returned. Do not call the tool again for the same request.",
				reference);
		}
	}

	private JsonElement ReportStatus(string status, string message, string reference, string? callId, AgentToolCaller caller)
	{
		_runtime.LogOutcome(Name, status, status, callId, reference, caller.TenantId, UserIdOf(caller.Principal), member: null);
		AgentToolRuntime.Count(Name, status);
		return AgentToolEnvelope.Status(status, message, reference);
	}

	private JsonElement ReportFailure(
		IMessageResult result, AgentToolInvocationFeature invocation, string reference, string? callId, AgentToolCaller caller)
	{
		var problem = result.ProblemDetails;

		if (invocation.GuardRefusal is { } guardRefusal)
		{
			return Refuse(
				guardRefusal,
				guardRefusal == AgentToolEnvelope.Unauthenticated
					? "This tool can be used only on behalf of a known caller, and none was established for this call."
					: GrantRefusal,
				AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
		}

		if (MembersOf(result.ValidationResult) is { } members)
		{
			return Refuse(
				AgentToolEnvelope.ValidationFailed,
				"The request was not carried out because it did not pass validation. Correct the listed arguments and call again.",
				AgentToolEnvelope.RetryAfterFixingArguments, reference, callId, caller, member: null, members);
		}

		if (problem is { Status: 403 } || string.Equals(problem?.Type, ProblemDetailsTypes.Forbidden, StringComparison.Ordinal))
		{
			return Refuse(
				AgentToolEnvelope.Forbidden,
				"The caller is not permitted to use this tool. Do not call it again for this request.",
				AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
		}

		if (problem is { Status: 401 } || string.Equals(problem?.Type, ProblemDetailsTypes.Unauthorized, StringComparison.Ordinal))
		{
			return Refuse(
				AgentToolEnvelope.Unauthenticated,
				"This tool can be used only on behalf of a known caller, and none was established for this call.",
				AgentToolEnvelope.RetryNever, reference, callId, caller, member: null);
		}

		if (IsUnexpected(problem))
		{
			// A failure nobody declared. Its text may be an exception's, so none of it is shown.
			_runtime.LogUnexpectedFailure(Name, reference, new InvalidOperationException(result.ErrorMessage ?? problem?.Detail ?? "The dispatch failed."));
			AgentToolRuntime.Count(Name, "error");
			throw new InvalidOperationException($"The tool '{Name}' failed unexpectedly. Reference: {reference}.");
		}

		// The handler's own declared failure. Its code and detail are the application's words for its caller.
		var code = string.IsNullOrEmpty(problem!.Type) || string.Equals(problem.Type, "about:blank", StringComparison.Ordinal)
			? AgentToolEnvelope.Failed
			: problem.Type;
		var message = !string.IsNullOrEmpty(problem.Detail) ? problem.Detail
			: !string.IsNullOrEmpty(problem.Title) ? problem.Title
			: "The request was not carried out.";
		return Refuse(code, message, RetryFor(problem), reference, callId, caller, member: null, status: AgentToolEnvelope.Failed);
	}

	private Contract BuildContract()
	{
		var options = _runtime.JsonOptions;
		var messageInfo = AgentToolJson.FindTypeInfo(options, typeof(TMessage))
			?? throw new InvalidOperationException(
				$"Agent tool '{_registration.Name}' cannot be used: the JSON contract does not describe '{typeof(TMessage)}'. "
				+ "Add [JsonSerializable(typeof(...))] for it to a JsonSerializerContext and pass that context to UseJsonTypeInfoResolver.");

		var schema = AgentToolJson.ExportSchema(messageInfo, _registration.MemberDescriptions);
		if (schema is JsonObject root && root["type"] is JsonArray)
		{
			// The arguments are always one object: the reader never sees a null root.
			root["type"] = "object";
		}

		JsonTypeInfo? responseInfo = null;
		JsonNode? responseSchema = null;
		if (_registration.ResponseType is { } responseType)
		{
			responseInfo = AgentToolJson.FindTypeInfo(options, responseType)
				?? throw new InvalidOperationException(
					$"Agent tool '{_registration.Name}' cannot be used: the JSON contract does not describe its result type '{responseType}'. "
					+ "Add [JsonSerializable(typeof(...))] for it to a JsonSerializerContext and pass that context to UseJsonTypeInfoResolver.");
			responseSchema = AgentToolJson.ExportSchema(responseInfo, memberDescriptions: null);
		}

		return new Contract(
			messageInfo,
			responseInfo,
			AgentToolJson.ToElement(schema),
			AgentToolEnvelope.Schema(responseSchema),
			_runtime.DeniesUnauthenticatedCaller(typeof(TMessage)));
	}

	private sealed record Contract(
		JsonTypeInfo MessageInfo,
		JsonTypeInfo? ResponseInfo,
		JsonElement Schema,
		JsonElement ReturnSchema,
		bool DeniesUnauthenticatedCaller);
}

/// <summary>
/// A tool over an action that returns no value.
/// </summary>
internal sealed class ActionAgentTool<TMessage>(AgentToolRuntime runtime, AgentToolRegistration registration)
	: DispatchAgentTool<TMessage>(runtime, registration)
	where TMessage : IDispatchAction
{
	protected override async ValueTask<(IMessageResult Result, object? Value)> DispatchAsync(
		IDispatcher dispatcher, TMessage message, IMessageContext context, CancellationToken cancellationToken) =>
		(await dispatcher.DispatchAsync(message, context, cancellationToken).ConfigureAwait(false), null);
}

/// <summary>
/// A tool over an action that returns a value.
/// </summary>
internal sealed class ActionAgentTool<TMessage, TResponse>(AgentToolRuntime runtime, AgentToolRegistration registration)
	: DispatchAgentTool<TMessage>(runtime, registration)
	where TMessage : IDispatchAction<TResponse>
{
	protected override async ValueTask<(IMessageResult Result, object? Value)> DispatchAsync(
		IDispatcher dispatcher, TMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		var result = await dispatcher.DispatchAsync<TMessage, TResponse>(message, context, cancellationToken).ConfigureAwait(false);
		return (result, result.ReturnValue);
	}
}
