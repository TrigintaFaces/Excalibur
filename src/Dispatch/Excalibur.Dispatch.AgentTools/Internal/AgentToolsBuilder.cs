// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Excalibur.Dispatch.AgentTools.Internal;

internal sealed class AgentToolsBuilder(IServiceCollection services, AgentToolRegistry registry) : IAgentToolsBuilder
{
	public IAgentToolsBuilder AddTool<TMessage>(Action<AgentToolOptions> configure)
		where TMessage : IDispatchAction =>
		Add(typeof(TMessage), responseType: null, configure, static (runtime, registration) => new ActionAgentTool<TMessage>(runtime, registration));

	public IAgentToolsBuilder AddTool<TMessage, TResponse>(Action<AgentToolOptions> configure)
		where TMessage : IDispatchAction<TResponse> =>
		Add(typeof(TMessage), typeof(TResponse), configure, static (runtime, registration) => new ActionAgentTool<TMessage, TResponse>(runtime, registration));

	public IAgentToolsBuilder UseJsonTypeInfoResolver(IJsonTypeInfoResolver resolver)
	{
		ArgumentNullException.ThrowIfNull(resolver);
		registry.Resolver = resolver;
		return this;
	}

	public IAgentToolsBuilder UseCallerResolver<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TResolver>()
		where TResolver : class, IAgentToolCallerResolver
	{
		_ = services.Replace(ServiceDescriptor.Scoped<IAgentToolCallerResolver, TResolver>());
		return this;
	}

	public IAgentToolsBuilder UseCallerResolver(
		Func<IServiceProvider, AgentToolInvocationContext, CancellationToken, ValueTask<AgentToolCaller?>> resolve)
	{
		ArgumentNullException.ThrowIfNull(resolve);
		_ = services.Replace(ServiceDescriptor.Scoped<IAgentToolCallerResolver>(scope => new DelegateCallerResolver(scope, resolve)));
		return this;
	}

	private AgentToolsBuilder Add(
		Type messageType,
		Type? responseType,
		Action<AgentToolOptions> configure,
		Func<AgentToolRuntime, AgentToolRegistration, Microsoft.Extensions.AI.AIFunction> createTool)
	{
		ArgumentNullException.ThrowIfNull(configure);

		var options = new AgentToolOptions();
		configure(options);

		registry.EnumConverters.AddRange(options.EnumConverters);
		registry.Tools.Add(new AgentToolRegistration(
			options.Name,
			options.Description,
			options.RequiresApproval,
			messageType,
			responseType,
			new Dictionary<string, string>(options.MemberDescriptions, StringComparer.Ordinal),
			createTool));
		return this;
	}

	private sealed class DelegateCallerResolver(
		IServiceProvider scope,
		Func<IServiceProvider, AgentToolInvocationContext, CancellationToken, ValueTask<AgentToolCaller?>> resolve)
		: IAgentToolCallerResolver
	{
		public ValueTask<AgentToolCaller?> ResolveAsync(AgentToolInvocationContext invocation, CancellationToken cancellationToken) =>
			resolve(scope, invocation, cancellationToken);
	}
}
