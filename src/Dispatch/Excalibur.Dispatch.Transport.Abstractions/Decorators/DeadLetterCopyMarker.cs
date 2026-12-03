// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.Decorators;

/// <summary>
/// Records on a received message that a dead-letter decorator has already copied it, so a transport whose
/// Reject would otherwise refuse (it has no dead-letter destination of its own and will not discard) can
/// settle the original.
/// </summary>
internal static class DeadLetterCopyMarker
{
	private const string Key = "dispatch.dead_letter_copied";

	public static void Mark(TransportReceivedMessage message) => message.ProviderData[Key] = true;

	public static bool IsMarked(TransportReceivedMessage message) =>
		message.ProviderData.TryGetValue(Key, out var value) && value is true;
}
