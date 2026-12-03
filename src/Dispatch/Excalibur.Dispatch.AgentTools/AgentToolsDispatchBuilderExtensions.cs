// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.AgentTools;
using Excalibur.Dispatch.AgentTools.Internal;
using Excalibur.Dispatch.Configuration;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers dispatch actions as AI agent tools.
/// </summary>
public static class AgentToolsDispatchBuilderExtensions
{
	// One set of tools per service collection, so a second AddAgentTools call adds to the first.
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IServiceCollection, AgentToolRegistry> Registries = [];

	/// <summary>
	/// Exposes dispatch actions to an AI agent as tools.
	/// </summary>
	/// <param name="builder">The dispatch builder.</param>
	/// <param name="configure">Adds the tools and states where their caller comes from.</param>
	/// <returns>The same dispatch builder, for chaining.</returns>
	/// <remarks>
	/// Every tool call is dispatched through the pipeline configured on <paramref name="builder"/>, so the
	/// middleware that applies to a direct dispatch of the message applies to the tool call. Resolve
	/// <see cref="AgentToolCatalog"/> to obtain the tools. An application whose tools cannot work (no caller
	/// resolver, no handler, no JSON contract for a message, a duplicate name) fails at start-up with every
	/// problem listed by tool name.
	/// </remarks>
	public static IDispatchBuilder AddAgentTools(this IDispatchBuilder builder, Action<IAgentToolsBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var services = builder.Services;
		if (!Registries.TryGetValue(services, out var registry))
		{
			registry = new AgentToolRegistry();
			Registries.Add(services, registry);
			_ = services.AddSingleton(registry);
			_ = services.AddLogging();
			services.TryAddSingleton(static provider => new AgentToolRuntime(
				provider.GetRequiredService<AgentToolRegistry>(),
				provider,
				provider.GetRequiredService<IServiceScopeFactory>(),
				provider.GetRequiredService<ILoggerFactory>()));
			services.TryAddSingleton(static provider => new AgentToolCatalog(provider.GetRequiredService<AgentToolRuntime>()));
			services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AgentToolsOptions>, AgentToolsValidator>(
				static provider => new AgentToolsValidator(provider.GetRequiredService<AgentToolRuntime>(), provider)));
			_ = services.AddOptions<AgentToolsOptions>().ValidateOnStart();

			// Seated at the end of the pipeline, immediately before the handler.
			_ = builder.UseMiddleware<AgentToolGuardMiddleware>();
		}

		configure(new AgentToolsBuilder(services, registry));
		return builder;
	}
}
