// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Carries, on a received message, a token the transport cancels when this consumer stops owning the
/// delivery -- a Kafka partition revoked or reassigned, a lock or visibility window lost -- so the inbound
/// pump can cancel the handler working on it.
/// </summary>
/// <remarks>
/// Cancellation is cooperative and is not what keeps the message safe: the transport refuses to settle a
/// delivery it no longer owns. The token only stops work whose result can no longer be acknowledged.
/// </remarks>
internal static class TransportDeliveryLease
{
	private const string Key = "dispatch.delivery_lost";

	public static void Attach(TransportReceivedMessage message, CancellationToken lost) => message.ProviderData[Key] = lost;

	public static bool TryGetLostToken(TransportReceivedMessage message, out CancellationToken lost)
	{
		if (message.ProviderData.TryGetValue(Key, out var value) && value is CancellationToken token)
		{
			lost = token;
			return true;
		}

		lost = CancellationToken.None;
		return false;
	}
}
