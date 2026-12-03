// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.Security;

/// <summary>
/// The one statement of which messages must be encrypted, shared by the pipeline middleware and the direct-send
/// protector so the two cannot drift apart.
/// </summary>
internal static class MessageEncryptionPolicy
{
	/// <summary>
	/// Decides whether a message must be encrypted.
	/// </summary>
	/// <param name="type">The message type, when it is known.</param>
	/// <param name="name">The message type name the caller holds when the type could not be resolved.</param>
	/// <param name="options">The encryption options.</param>
	/// <param name="optedOutForThisMessage">Whether this one message was opted out of default encryption.</param>
	/// <returns><see langword="true"/> when the message must be encrypted.</returns>
	internal static bool MustEncrypt(Type? type, string? name, EncryptionOptions options, bool optedOutForThisMessage)
	{
		// THE MARKER IS SUFFICIENT ON ITS OWN, and it is tested first. Everything below is an opt-out of the
		// DEFAULT; none of it can send a message its author marked sensitive in plaintext.
		if (type is not null && typeof(ISensitiveMessage).IsAssignableFrom(type))
		{
			return true;
		}

		if (!options.EncryptByDefault || optedOutForThisMessage)
		{
			return false;
		}

		return !IsExcluded(type, name, options.ExcludedMessageTypes);
	}

	// An entry may be a type's full name or its simple name. A simple name matches every type with that name,
	// whatever its namespace; a full name matches one type.
	private static bool IsExcluded(Type? type, string? name, ISet<string>? excluded)
	{
		if (excluded is null || excluded.Count == 0)
		{
			return false;
		}

		if (type is not null)
		{
			return excluded.Contains(type.Name) || (type.FullName is { } fullName && excluded.Contains(fullName));
		}

		return name is not null && excluded.Contains(name);
	}
}
