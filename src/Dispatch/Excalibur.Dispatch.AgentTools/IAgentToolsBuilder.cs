// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// Configures which dispatch actions are exposed as agent tools and where their caller comes from.
/// </summary>
public interface IAgentToolsBuilder
{
	/// <summary>
	/// Exposes an action that returns no value as a tool.
	/// </summary>
	/// <typeparam name="TMessage">The action type.</typeparam>
	/// <param name="configure">States the tool's name and description.</param>
	/// <returns>The same builder, for chaining.</returns>
	IAgentToolsBuilder AddTool<TMessage>(Action<AgentToolOptions> configure)
		where TMessage : IDispatchAction;

	/// <summary>
	/// Exposes an action that returns a value as a tool.
	/// </summary>
	/// <typeparam name="TMessage">The action type.</typeparam>
	/// <typeparam name="TResponse">The value the action returns.</typeparam>
	/// <param name="configure">States the tool's name and description.</param>
	/// <returns>The same builder, for chaining.</returns>
	IAgentToolsBuilder AddTool<TMessage, TResponse>(Action<AgentToolOptions> configure)
		where TMessage : IDispatchAction<TResponse>;

	/// <summary>
	/// Sets the source-generated JSON contract that describes the tool messages and their results.
	/// </summary>
	/// <param name="resolver">A source-generated <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>, or a combination of several.</param>
	/// <returns>The same builder, for chaining.</returns>
	/// <remarks>
	/// Only the resolver's knowledge of the types is used. Naming, strictness and enum handling for tools are set
	/// by this package, so the options declared on the context do not apply to tool calls and are not changed for
	/// anything else that uses the context. When this is not called, the resolver registered for event
	/// serialization is used.
	/// </remarks>
	IAgentToolsBuilder UseJsonTypeInfoResolver(IJsonTypeInfoResolver resolver);

	/// <summary>
	/// Sets the type that states the caller of each tool invocation.
	/// </summary>
	/// <typeparam name="TResolver">The resolver type. It is resolved from a service scope created for each invocation.</typeparam>
	/// <returns>The same builder, for chaining.</returns>
	IAgentToolsBuilder UseCallerResolver<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TResolver>()
		where TResolver : class, IAgentToolCallerResolver;

	/// <summary>
	/// Sets a function that states the caller of each tool invocation.
	/// </summary>
	/// <param name="resolve">
	/// Returns the caller, or <see langword="null"/> when there is none. The service provider it receives is the
	/// scope created for the invocation.
	/// </param>
	/// <returns>The same builder, for chaining.</returns>
	IAgentToolsBuilder UseCallerResolver(
		Func<IServiceProvider, AgentToolInvocationContext, CancellationToken, ValueTask<AgentToolCaller?>> resolve);
}
