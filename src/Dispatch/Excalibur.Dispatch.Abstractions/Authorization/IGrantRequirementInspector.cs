// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// Answers whether a message type declares a grant requirement, on behalf of the authorization package that
/// defines how one is declared.
/// </summary>
/// <remarks>
/// An authorization package registers an implementation from the same call that adds its authorization
/// middleware. An entry point that cannot yet establish the caller for grant evaluation resolves every
/// registered inspector and refuses a message any of them reports, by name, at start-up. The entry point does
/// not need to reference the authorization package to do so.
/// </remarks>
public interface IGrantRequirementInspector
{
	/// <summary>
	/// Determines whether <paramref name="messageType"/> declares a grant requirement.
	/// </summary>
	/// <param name="messageType">The message type to inspect.</param>
	/// <returns><see langword="true"/> when the message can be dispatched only to a caller holding a grant.</returns>
	bool RequiresGrant(Type messageType);
}
