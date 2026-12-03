// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Transport.Decorators;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Reads the outcome of inbound CloudEvents decoding from a received transport message.
/// </summary>
/// <remarks>
/// A received message is in exactly one of three states: <b>decoded</b>
/// (<see cref="TryGetCloudEvent"/> succeeds), <b>malformed</b>
/// (<see cref="TryGetCloudEventDecodeError"/> succeeds) or <b>not a CloudEvent</b> (neither succeeds).
/// The message body and properties are the same in all three; decoding attaches to the message and never
/// replaces it.
/// </remarks>
public static class CloudEventTransportReceivedMessageExtensions
{
	/// <summary>
	/// Gets the <see cref="CloudEvent"/> decoded from a received message, when it arrived as one.
	/// </summary>
	/// <param name="message">The received message.</param>
	/// <param name="cloudEvent">
	/// When this method returns <see langword="true"/>, the decoded event; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the message arrived as a well-formed CloudEvent on a receiver or
	/// subscriber that decodes; <see langword="false"/> for an ordinary message and for a malformed
	/// CloudEvent. Use <see cref="TryGetCloudEventDecodeError"/> to tell those two apart.
	/// </returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="message"/> is <see langword="null"/>.</exception>
	public static bool TryGetCloudEvent(
		this TransportReceivedMessage message,
		[NotNullWhen(true)] out CloudEvent? cloudEvent)
	{
		ArgumentNullException.ThrowIfNull(message);

		cloudEvent = message.ProviderData.TryGetValue(
			CloudEventDecodingTransportReceiver.CloudEventProviderDataKey, out var value)
			? value as CloudEvent
			: null;

		return cloudEvent is not null;
	}

	/// <summary>
	/// Gets the reason a received message that claims to be a CloudEvent could not be decoded.
	/// </summary>
	/// <param name="message">The received message.</param>
	/// <param name="error">
	/// When this method returns <see langword="true"/>, the decoding failure; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the message carried CloudEvents markers and was malformed. Such a message
	/// is still delivered, so a handler decides whether to reject or dead-letter it.
	/// </returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="message"/> is <see langword="null"/>.</exception>
	public static bool TryGetCloudEventDecodeError(
		this TransportReceivedMessage message,
		[NotNullWhen(true)] out Exception? error)
	{
		ArgumentNullException.ThrowIfNull(message);

		error = message.ProviderData.TryGetValue(
			CloudEventDecodingTransportReceiver.CloudEventErrorProviderDataKey, out var value)
			? value as Exception
			: null;

		return error is not null;
	}
}
