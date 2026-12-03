// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <summary>
/// The identity and delivery count of a RabbitMQ delivery, shared by the pull receiver and the push
/// subscriber so both report the same values for the same message.
/// </summary>
internal static class RabbitMqDeliveryIdentity
{
	/// <summary>
	/// The publisher's message id, or <see langword="null"/>. RabbitMQ has no broker-assigned identity that
	/// survives redelivery, and a delivery tag is per channel and changes on every redelivery, so without a
	/// publisher id the message has no identity at all.
	/// </summary>
	public static string? MessageId(IReadOnlyBasicProperties properties) =>
		string.IsNullOrEmpty(properties.MessageId) ? null : properties.MessageId;

	/// <summary>
	/// The delivery count, counting this delivery. Quorum queues publish the number of PRIOR deliveries in
	/// <c>x-delivery-count</c>, so the count is that value + 1. Without the header, a first delivery is
	/// known to be the first (1); a redelivery's count is unknown (<see langword="null"/>), because the
	/// <c>redelivered</c> flag only says "at least once before".
	/// </summary>
	public static int? DeliveryCount(IReadOnlyBasicProperties properties, bool redelivered)
	{
		if (properties.Headers is not null
			&& properties.Headers.TryGetValue("x-delivery-count", out var raw)
			&& TryGetInt64(raw, out var priorDeliveries)
			&& priorDeliveries >= 0)
		{
			var attempts = priorDeliveries + 1;
			return attempts > int.MaxValue ? int.MaxValue : (int)attempts;
		}

		return redelivered ? null : 1;
	}

	private static bool TryGetInt64(object? raw, out long value)
	{
		switch (raw)
		{
			case long l: value = l; return true;
			case int i: value = i; return true;
			case short s: value = s; return true;
			case byte b: value = b; return true;
			case sbyte sb: value = sb; return true;
			case uint ui: value = ui; return true;
			case ushort us: value = us; return true;
			case byte[] bytes when long.TryParse(Encoding.UTF8.GetString(bytes), out var parsed):
				value = parsed; return true;
			case string str when long.TryParse(str, out var parsed):
				value = parsed; return true;
			default:
				value = 0; return false;
		}
	}
}
