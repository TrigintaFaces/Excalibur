// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.AgentTools;

using Microsoft.AspNetCore.Http;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Resolves the caller of an agent tool from the current HTTP request.
/// </summary>
public static class AgentToolsHttpContextBuilderExtensions
{
	/// <summary>
	/// Runs every tool invocation on behalf of the user of the HTTP request that is invoking it.
	/// </summary>
	/// <param name="builder">The tools builder.</param>
	/// <returns>The same builder, for chaining.</returns>
	/// <remarks>
	/// <para>
	/// The user is read from the HTTP context accessor each time a tool is invoked, so an agent that was built
	/// during one request and is used again during another runs each call as the user of the request in
	/// progress. Nothing is read from the service provider the host attached when the agent was built.
	/// </para>
	/// <para>
	/// A tool invoked with no HTTP request in progress, or by a request whose user is not authenticated, ends
	/// as <c>unauthenticated</c> and nothing is dispatched. The tenant is not set here: the tenant middleware
	/// takes it from the user's tenant claim.
	/// </para>
	/// <para>
	/// The application must register the HTTP context accessor with <c>services.AddHttpContextAccessor()</c>.
	/// Without it no request can be seen and every tool call ends as <c>unauthenticated</c>.
	/// </para>
	/// </remarks>
	public static IAgentToolsBuilder UseHttpContextCaller(this IAgentToolsBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		return builder.UseCallerResolver(static (services, _, _) =>
		{
			var user = services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
			return ValueTask.FromResult(user?.Identity?.IsAuthenticated == true ? new AgentToolCaller(user) : null);
		});
	}
}
