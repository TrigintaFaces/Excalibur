// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// Limits that apply to every agent tool.
/// </summary>
public sealed class AgentToolsOptions
{
	/// <summary>
	/// Gets or sets the largest serialized result, in bytes, that is returned to the model.
	/// </summary>
	/// <value>
	/// The limit in bytes. The default is 1 MiB. It is a safety bound against a pathological result, not a
	/// tuning value. A larger result is never truncated: the call is reported as completed with the result
	/// omitted, because the handler has already run.
	/// </value>
	public int MaxResultBytes { get; set; } = 1024 * 1024;

	/// <summary>
	/// Gets or sets how long resolving the caller of an invocation may take.
	/// </summary>
	/// <value>
	/// The limit. The default is 30 seconds. A resolution that takes longer ends the invocation as
	/// <c>unauthenticated</c> with nothing dispatched.
	/// </value>
	public TimeSpan CallerResolutionTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
