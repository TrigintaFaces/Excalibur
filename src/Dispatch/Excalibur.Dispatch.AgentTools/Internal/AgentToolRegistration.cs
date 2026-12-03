// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// One registered tool. The factory is created inside the closed generic registration call, which is what lets
/// the tool dispatch its message type without reflection.
/// </summary>
internal sealed record AgentToolRegistration(
	string? Name,
	string? Description,
	bool RequiresApproval,
	Type MessageType,
	Type? ResponseType,
	IReadOnlyDictionary<string, string> MemberDescriptions,
	Func<AgentToolRuntime, AgentToolRegistration, AIFunction> CreateTool);

/// <summary>
/// Everything the tools builder collected. Registered as one singleton instance so a second registration call
/// adds to the same set.
/// </summary>
internal sealed class AgentToolRegistry
{
	internal List<AgentToolRegistration> Tools { get; } = [];

	internal List<JsonConverter> EnumConverters { get; } = [];

	internal IJsonTypeInfoResolver? Resolver { get; set; }
}

/// <summary>
/// The per-invocation marker the entry point puts on the context of a tool message. The guard seated before the
/// handler acts only on a context that carries it.
/// </summary>
internal sealed class AgentToolInvocationFeature(string toolName)
{
	internal string ToolName { get; } = toolName;

	/// <summary>Gets or sets a value indicating whether the guard ran for this invocation and let it through.</summary>
	internal bool GuardPassed { get; set; }

	/// <summary>Gets or sets the envelope code of the refusal the guard made, if it made one.</summary>
	internal string? GuardRefusal { get; set; }
}
