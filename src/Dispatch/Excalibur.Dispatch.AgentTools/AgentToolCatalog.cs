// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.AgentTools.Internal;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// The tools an application exposes to an agent.
/// </summary>
/// <remarks>
/// Resolve it from the service provider and hand <see cref="Tools"/> to whichever host runs the agent. The same
/// tool instances serve every caller and every request: identity is resolved for each invocation, never captured
/// in a tool. Choosing which tools an agent receives is a query over <see cref="Tools"/>.
/// </remarks>
public sealed class AgentToolCatalog
{
	private readonly Dictionary<string, AIFunction> _byName = new(StringComparer.Ordinal);

	internal AgentToolCatalog(AgentToolRuntime runtime)
	{
		// Reading the limits runs start-up validation in a host that has not run it, so a catalog is never
		// handed out for tools that cannot work.
		_ = runtime.Options;

		var tools = new List<AIFunction>(runtime.Registry.Tools.Count);
		foreach (var registration in runtime.Registry.Tools)
		{
			var tool = registration.CreateTool(runtime, registration);

			// A marker for hosts that implement the first-party approval flow. The tool cannot tell whether
			// approval happened, so this is not enforcement.
			var exposed = registration.RequiresApproval ? new ApprovalRequiredAIFunction(tool) : tool;
			tools.Add(exposed);
			_byName[exposed.Name] = exposed;
		}

		Tools = tools.AsReadOnly();
	}

	/// <summary>
	/// Gets every registered tool.
	/// </summary>
	/// <value>The tools, in registration order.</value>
	public IReadOnlyList<AIFunction> Tools { get; }

	/// <summary>
	/// Finds a tool by the name a model calls it by.
	/// </summary>
	/// <param name="name">The tool name.</param>
	/// <param name="tool">The tool, when found.</param>
	/// <returns><see langword="true"/> when a tool with that name is registered.</returns>
	public bool TryGetTool(string name, [NotNullWhen(true)] out AIFunction? tool)
	{
		ArgumentNullException.ThrowIfNull(name);
		return _byName.TryGetValue(name, out tool);
	}
}
