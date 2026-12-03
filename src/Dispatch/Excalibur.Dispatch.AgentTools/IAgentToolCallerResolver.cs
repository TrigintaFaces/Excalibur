// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// States on whose behalf a tool invocation runs.
/// </summary>
/// <remarks>
/// It is called once for every invocation, from a service scope created for that invocation. Derive the caller
/// from state that belongs to the invocation in progress (the current HTTP request, the current job), never from
/// state captured when the agent was built. There is no default implementation and no anonymous switch: an
/// application that wants anonymous tool calls returns an unauthenticated principal, which makes that decision
/// visible in its own code.
/// </remarks>
public interface IAgentToolCallerResolver
{
	/// <summary>
	/// Resolves the caller of one tool invocation.
	/// </summary>
	/// <param name="invocation">The invocation being resolved.</param>
	/// <param name="cancellationToken">A token that is cancelled when the host cancels the invocation or the resolution takes too long.</param>
	/// <returns>
	/// The caller, or <see langword="null"/> when there is none. A <see langword="null"/> result, an exception and
	/// a timeout all end the invocation as <c>unauthenticated</c> with nothing dispatched.
	/// </returns>
	ValueTask<AgentToolCaller?> ResolveAsync(AgentToolInvocationContext invocation, CancellationToken cancellationToken);
}
