// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// Describes one tool for an explicit registration.
/// </summary>
/// <remarks>
/// The generated registration for an attributed message fills the same options, so there is one registration
/// mechanism whether a tool is discovered or added by hand.
/// </remarks>
public sealed class AgentToolOptions
{
	/// <summary>
	/// Gets or sets the tool name a model calls: 1 to 64 characters from letters, digits, underscore and hyphen.
	/// </summary>
	/// <value>The tool name. Required.</value>
	public string? Name { get; set; }

	/// <summary>
	/// Gets or sets what the tool does, in words a model reads to decide whether to call it.
	/// </summary>
	/// <value>The description. Required.</value>
	public string? Description { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the tool is marked as requiring human approval.
	/// </summary>
	/// <value>
	/// <see langword="true"/> to hand the tool out wrapped as an approval-required function. This is a marker
	/// that a cooperating host honours, not enforcement.
	/// </value>
	public bool RequiresApproval { get; set; }

	/// <summary>
	/// Gets descriptions for the message's members, keyed by the member's name in code.
	/// </summary>
	/// <value>
	/// Descriptions used for members that carry no <see cref="System.ComponentModel.DescriptionAttribute"/>.
	/// </value>
	public IDictionary<string, string> MemberDescriptions { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

	internal List<JsonConverter> EnumConverters { get; } = [];

	/// <summary>
	/// Declares an enum type that appears in the tool's arguments or result.
	/// </summary>
	/// <typeparam name="TEnum">The enum type.</typeparam>
	/// <returns>The same options, for chaining.</returns>
	/// <remarks>
	/// A declared enum is exchanged with the model by member name, exactly as written in code, and the schema
	/// lists those names. The generated registration declares every enum an attributed message uses. An enum
	/// that is used and not declared is reported at start-up by tool name.
	/// </remarks>
	public AgentToolOptions UseEnum<TEnum>()
		where TEnum : struct, Enum
	{
		EnumConverters.Add(new AgentToolEnumConverter<TEnum>());
		return this;
	}
}
