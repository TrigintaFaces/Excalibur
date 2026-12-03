// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Applies the registered <see cref="ITransportPayloadProtector" /> where a body is serialized outbound and
/// deserialized inbound.
/// </summary>
internal static class TransportPayloadProtection
{
	/// <summary>
	/// The propagated item the protection marker travels as: a header of this name, one packed attribute on SQS and
	/// SNS, or the lower-case extension attribute <c>dispatchencryption</c> on a CloudEvent.
	/// </summary>
	internal const string MarkerItem = "DispatchEncryption";

	/// <summary>The context item the inbound pump sets to the marker of a body it restored.</summary>
	internal const string RestoredItem = "transport.payload-protected";

	/// <summary>The provider-data key a receiver sets on a message whose body it already restored.</summary>
	internal const string RestoredProviderData = "transport.payload-restored";

	/// <summary>
	/// The provider-data key a receiver sets, to the reason, on a message that carries the marker and could not be
	/// restored. Its body is still protected and must not be read as the message; reject it to dead-letter.
	/// </summary>
	internal const string RestoreFailedProviderData = "transport.payload-restore-failed";

	/// <summary>
	/// Protects <paramref name="payload" /> with the protector registered in the context's services, and records the
	/// marker as a propagated item so every transport carries it. Returns the payload unchanged when none applies.
	/// </summary>
	internal static async ValueTask<byte[]> ProtectAsync(byte[] payload, IMessageContext context, CancellationToken cancellationToken)
	{
		if (context.RequestServices?.GetService<ITransportPayloadProtector>() is not { } protector)
		{
			return payload;
		}

		var protectedPayload = await protector.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		if (protectedPayload.Marker is not { } marker)
		{
			_ = context.RemovePropagatedItem(MarkerItem);
			return payload;
		}

		context.SetPropagatedItem(MarkerItem, marker);
		return protectedPayload.Payload.ToArray();
	}
}
