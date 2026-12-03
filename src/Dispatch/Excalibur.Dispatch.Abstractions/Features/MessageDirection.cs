// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Features;

/// <summary>
/// Where a dispatch came from, as established by the pipeline that started it.
/// </summary>
public enum MessageDirection
{
	/// <summary>
	/// The dispatch was started in this process: a local send or publish, or a child dispatch. This is the
	/// value of every context that no receive path has marked.
	/// </summary>
	Unspecified = 0,

	/// <summary>
	/// The message was received from outside the process: a transport receive, an inbox drain, or a
	/// consumer's own receive loop that marked it.
	/// </summary>
	Inbound = 1,
}
