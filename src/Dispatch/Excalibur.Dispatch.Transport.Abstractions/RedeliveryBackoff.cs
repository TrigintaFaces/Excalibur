// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// The delay before a requeued message is delivered again: exponential in the delivery count, from one
/// second, capped at one minute. A message whose count is unknown waits the base delay.
/// </summary>
/// <remarks>
/// A requeue with no delay redelivers at once, so a handler failing on an unavailable dependency spins at
/// full speed against it. Brokers with a native delay (SQS visibility) apply this directly; the others wait
/// in process before handing the message back.
/// </remarks>
internal static class RedeliveryBackoff
{
	public static readonly TimeSpan Base = TimeSpan.FromSeconds(1);

	public static readonly TimeSpan Cap = TimeSpan.FromMinutes(1);

	public static TimeSpan For(int? deliveryCount)
	{
		if (deliveryCount is not { } count || count <= 1)
		{
			return Base;
		}

		// 2^(count-1) seconds, without overflowing for large counts.
		var exponent = Math.Min(count - 1, 30);
		var delay = TimeSpan.FromTicks(Base.Ticks * (1L << exponent));
		return delay > Cap ? Cap : delay;
	}
}
