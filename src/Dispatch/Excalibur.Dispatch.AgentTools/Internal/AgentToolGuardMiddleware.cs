// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// The last check before a tool message reaches its handler.
/// </summary>
/// <remarks>
/// <para>
/// It runs on the path of the message, after every authorization stage, so it sees what the pipeline actually
/// did for this invocation and not what was registered. It acts only on a context the tool entry point marked.
/// </para>
/// <para>
/// It refuses a tool message that is authorized by grants. Grant evaluation takes the user from an ambient
/// authentication token, not from the caller the entry point stated, so a grant decision for a tool call would
/// be made about a different party than the one the call is for. Two signals identify it: an inspector an
/// authorization package registered reports the message type, or an authorization decision was recorded on the
/// context by something other than the core authorization stage, which records none.
/// </para>
/// </remarks>
internal sealed class AgentToolGuardMiddleware(IEnumerable<IGrantRequirementInspector> inspectors) : IDispatchMiddleware
{
	private readonly IGrantRequirementInspector[] _inspectors = [.. inspectors];

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.End;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.Action;

	/// <inheritdoc />
	public ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		if (!context.Features.TryGetValue(typeof(AgentToolInvocationFeature), out var marker)
			|| marker is not AgentToolInvocationFeature invocation)
		{
			return nextDelegate(message, context, cancellationToken);
		}

		// A marked context with no caller of its own did not come from the entry point: the marker was copied.
		if (context.GetCallerFeature() is null || RequiresGrant(message.GetType()) || context.AuthorizationResult() is not null)
		{
			invocation.GuardRefusal = context.GetCallerFeature() is null
				? AgentToolEnvelope.Unauthenticated
				: AgentToolEnvelope.GrantAuthorizationUnsupported;
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
			{
				Type = ProblemDetailsTypes.Forbidden,
				Title = "Agent tool refused",
				Status = 403,
				ErrorCode = 403,
				Detail = "The agent tool guard refused this invocation.",
				Instance = string.Empty,
			}));
		}

		invocation.GuardPassed = true;
		return nextDelegate(message, context, cancellationToken);
	}

	private bool RequiresGrant(Type messageType)
	{
		foreach (var inspector in _inspectors)
		{
			if (inspector.RequiresGrant(messageType))
			{
				return true;
			}
		}

		return false;
	}
}
