// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// What an <see cref="IAgentToolCallerResolver"/> is told about the invocation it resolves a caller for.
/// </summary>
public sealed class AgentToolInvocationContext
{
	/// <summary>
	/// The key under which a host or a test supplies the call identifier in the function arguments' context.
	/// </summary>
	public const string CallIdContextKey = "Excalibur.Dispatch.AgentTools.CallId";

	internal AgentToolInvocationContext(string toolName, IServiceProvider? hostServices, string? callId)
	{
		ToolName = toolName;
		HostServices = hostServices;
		CallId = callId;
	}

	/// <summary>
	/// Gets the name of the tool being invoked.
	/// </summary>
	/// <value>The tool name.</value>
	public string ToolName { get; }

	/// <summary>
	/// Gets the service provider the host attached to the function arguments, if any.
	/// </summary>
	/// <value>
	/// The host-supplied provider, or <see langword="null"/>. A host attaches it when the agent is built, so it
	/// can belong to an earlier request than the one invoking the tool: do not read the caller's identity from it.
	/// </value>
	public IServiceProvider? HostServices { get; }

	/// <summary>
	/// Gets the identifier of the model's call, when the host supplied one under <see cref="CallIdContextKey"/>.
	/// </summary>
	/// <value>The call identifier, or <see langword="null"/>. It is recorded in diagnostics; nothing is deduplicated by it.</value>
	public string? CallId { get; }
}
