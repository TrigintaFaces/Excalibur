// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Reads <see cref="ITransportDeliveryFeature"/> straight off the received message, so setting it costs
/// one small object and no copy of either map.
/// </summary>
/// <remarks>
/// It holds the message rather than copying fields out of it because the receive path is per-message: a
/// defensive copy of the property and provider-data maps would be an allocation every consumer pays on
/// every delivery, and the exposure it would guard against is already closed by the accessor-only surface
/// of <see cref="ITransportDeliveryFeature"/>.
/// </remarks>
internal sealed class TransportDeliveryFeature(string transportName, TransportReceivedMessage message)
	: ITransportDeliveryFeature
{
	/// <inheritdoc />
	public string TransportName { get; } = transportName;

	/// <inheritdoc />
	public string DeliveryId => message.DeliveryId;

	/// <inheritdoc />
	public string? MessageId => message.MessageId;

	/// <inheritdoc />
	public bool TryGetProperty(string key, out object? value)
	{
		ArgumentNullException.ThrowIfNull(key);
		return message.Properties.TryGetValue(key, out value);
	}

	/// <inheritdoc />
	public bool TryGetProviderValue(string key, out object? value)
	{
		ArgumentNullException.ThrowIfNull(key);
		return message.ProviderData.TryGetValue(key, out value);
	}
}

/// <summary>
/// Reads the transport's view of the delivery a message arrived on.
/// </summary>
public static class TransportDeliveryContextExtensions
{
	/// <summary>
	/// Gets what the transport knows about the delivery this message arrived on.
	/// </summary>
	/// <param name="context"> The message context. </param>
	/// <returns>
	/// The feature, or <see langword="null"/> when no transport reported metadata for this dispatch. See
	/// <see cref="ITransportDeliveryFeature"/> — <see langword="null"/> does not mean the dispatch was
	/// in-process.
	/// </returns>
	/// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
	public static ITransportDeliveryFeature? GetTransportDeliveryFeature(this IMessageContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		return context.GetFeature<ITransportDeliveryFeature>();
	}

	/// <summary>
	/// Records the transport's view of a delivery on the context the message is handled in.
	/// </summary>
	/// <param name="context"> The message context. </param>
	/// <param name="transportName"> The name the host configured the transport under. </param>
	/// <param name="message"> The received message whose metadata the feature reports. </param>
	/// <exception cref="ArgumentNullException">Any argument is <see langword="null"/>.</exception>
	internal static void SetTransportDeliveryFeature(
		this IMessageContext context,
		string transportName,
		TransportReceivedMessage message)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(transportName);
		ArgumentNullException.ThrowIfNull(message);

		context.SetFeature<ITransportDeliveryFeature>(new TransportDeliveryFeature(transportName, message));
	}
}
