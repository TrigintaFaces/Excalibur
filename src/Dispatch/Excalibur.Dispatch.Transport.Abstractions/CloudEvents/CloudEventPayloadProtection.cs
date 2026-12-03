// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Applies the registered <see cref="ITransportPayloadProtector" /> to a CloudEvent's data on its way to the
/// transport: the data is replaced by the protected bytes and the marker travels as the extension attribute
/// <see cref="MarkerAttribute" />, so every other attribute stays readable by a CloudEvents consumer.
/// </summary>
internal static class CloudEventPayloadProtection
{
	/// <summary>The extension attribute the protection marker travels as (CloudEvents requires lower-case alphanumeric).</summary>
	internal const string MarkerAttribute = "dispatchencryption";

	/// <summary>The content type of protected data, which is no longer the serialized message.</summary>
	internal const string ProtectedContentType = "application/octet-stream";

	/// <summary>
	/// Converts <paramref name="envelope" /> to a transport message as <paramref name="bridge" /> would, protecting
	/// the event's data first when a protector applies to the message.
	/// </summary>
	internal static async Task<TTransportMessage> ToTransportAsync<TTransportMessage>(
		IEnvelopeCloudEventBridge bridge,
		ICloudEventEncoder<TTransportMessage> encoder,
		MessageEnvelope envelope,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		var mode = encoder.Options.DefaultMode;
		if (context.RequestServices?.GetService<ITransportPayloadProtector>() is not { } protector)
		{
			return await bridge.ToTransportAsync<TTransportMessage>(envelope, mode, cancellationToken).ConfigureAwait(false);
		}

		var cloudEvent = await bridge.ToTransportAsync<CloudEvent>(envelope, mode, cancellationToken).ConfigureAwait(false);
		if (DataBytes(cloudEvent.Data) is { } data)
		{
			var result = await protector.ProtectAsync(data, context, cancellationToken).ConfigureAwait(false);
			if (result.Marker is { } marker)
			{
				cloudEvent.Data = result.Payload.ToArray();
				cloudEvent.DataContentType = ProtectedContentType;
				cloudEvent.SetAttributeFromString(MarkerAttribute, marker);
			}
		}

		return await encoder.ToTransportMessageAsync(cloudEvent, mode, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>The event's data as bytes, in each shape a CloudEvent carries it, or null when it has none.</summary>
	internal static byte[]? DataBytes(object? data) =>
		data switch
		{
			null => null,
			byte[] bytes => bytes,
			ReadOnlyMemory<byte> memory => memory.ToArray(),
			string text => Encoding.UTF8.GetBytes(text),
			JsonElement element => Encoding.UTF8.GetBytes(element.GetRawText()),
			_ => throw new InvalidOperationException(
				$"A CloudEvent whose data is a {data.GetType().Name} cannot be protected; serialize it to bytes first."),
		};
}
