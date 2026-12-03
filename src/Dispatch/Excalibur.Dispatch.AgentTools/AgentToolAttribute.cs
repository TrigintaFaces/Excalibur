// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// Exposes a dispatch action to an AI agent as a tool.
/// </summary>
/// <remarks>
/// A message is never a tool unless it carries this attribute or is registered explicitly: exposing a message
/// to a model is a security decision. The tool name is stated here and is not derived from the type name,
/// because the name is what a model and a stored conversation refer to and must survive a rename of the type.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class AgentToolAttribute : Attribute
{
	/// <summary>
	/// Initializes a new instance of the <see cref="AgentToolAttribute"/> class.
	/// </summary>
	/// <param name="name">The tool name a model calls: 1 to 64 characters from letters, digits, underscore and hyphen.</param>
	public AgentToolAttribute(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		Name = name;
	}

	/// <summary>
	/// Gets the tool name a model calls.
	/// </summary>
	/// <value>The tool name.</value>
	public string Name { get; }

	/// <summary>
	/// Gets or sets what the tool does, in words a model reads to decide whether to call it.
	/// </summary>
	/// <value>The description, or <see langword="null"/> to take it from a description attribute or the type's documentation summary.</value>
	public string? Description { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the tool is marked as requiring human approval.
	/// </summary>
	/// <value>
	/// <see langword="true"/> to hand the tool out wrapped as an approval-required function. This is a marker
	/// that a cooperating host honours; the tool itself receives no evidence that approval happened and cannot
	/// enforce it.
	/// </value>
	public bool RequiresApproval { get; set; }
}
