// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// The default envelope every message bus publishes: the message as a binary-mode CloudEvent, its payload left as
/// serialized and its context attributes written as transport headers under the transport's protocol binding.
/// </summary>
/// <remarks>
/// One writer for every bus, so a CloudEvent leaving the process carries the same attributes whichever broker it
/// travels on, and what it writes is what <see cref="TransportReceivedMessageCloudEventDecoder"/> reads under the
/// same binding. No payload serializer and no reflection are involved.
/// </remarks>
internal static class OutboundCloudEventAttributes
{
	/// <summary>The CloudEvents specification version every default envelope declares.</summary>
	internal const string SpecVersion = "1.0";

	/// <summary>
	/// Gets the media type of the body a bus is about to send: the context's (JSON by default), or
	/// <c>application/octet-stream</c> when the payload was protected, because the body is then ciphertext.
	/// </summary>
	/// <param name="context">The message context, read after the payload has been protected.</param>
	/// <returns>The media type of the body.</returns>
	internal static string DataContentTypeOf(IMessageContext context) =>
		EncryptionMarkerOf(context) is null
			? OutboundTransportHeaders.ContentTypeOf(context)
			: CloudEventPayloadProtection.ProtectedContentType;

	/// <summary>Writes the binary-mode context attributes under <paramref name="binding" />.</summary>
	/// <typeparam name="TState">The header collection type.</typeparam>
	/// <param name="binding">The transport's protocol binding; it decides the attribute spelling.</param>
	/// <param name="context">The message context, read after the payload has been protected.</param>
	/// <param name="id">The event id: the message id the bus also writes for the receiver, so one id names the message.</param>
	/// <param name="type">The event type: the name the message travels under.</param>
	/// <param name="source">The event source: the destination the bus publishes to.</param>
	/// <param name="hasNativeContentType">
	/// Whether the bus carries <see cref="DataContentTypeOf" /> in the transport's own content-type slot, which every
	/// binding maps <c>datacontenttype</c> to. When it does not, the attribute is written under the binding instead.
	/// </param>
	/// <param name="state">The header collection the attributes are written to.</param>
	/// <param name="set">Writes one attribute to <paramref name="state" />.</param>
	/// <exception cref="InvalidOperationException">The binding has no binary mode.</exception>
	/// <remarks>
	/// All or nothing: the required attributes are written together, because a receiver refuses a message that
	/// declares <c>specversion</c> and lacks any of them. A protected payload also carries the protection marker as
	/// the <c>dispatchencryption</c> extension, which the inbound pump restores the body from.
	/// </remarks>
	internal static void Write<TState>(
		CloudEventBinding binding,
		IMessageContext context,
		string id,
		string type,
		string source,
		bool hasNativeContentType,
		TState state,
		Action<TState, string, string> set)
	{
		var prefix = binding.Match switch
		{
			CloudEventAttributeMatch.Prefixed => binding.AttributePrefixes[0],
			CloudEventAttributeMatch.Bare => string.Empty,
			_ => throw new InvalidOperationException(
				$"The '{binding.Name}' CloudEvents binding has no binary mode, so its attributes cannot be written as headers."),
		};

		set(state, prefix + "specversion", SpecVersion);
		set(state, prefix + "id", id);
		set(state, prefix + "type", type);
		set(state, prefix + "source", source);
		set(state, prefix + "time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
		if (!hasNativeContentType)
		{
			set(state, prefix + "datacontenttype", DataContentTypeOf(context));
		}

		if (EncryptionMarkerOf(context) is { } marker)
		{
			set(state, prefix + CloudEventPayloadProtection.MarkerAttribute, marker);
		}
	}

	private static string? EncryptionMarkerOf(IMessageContext context)
	{
		foreach (var item in context.GetPropagatedItems())
		{
			if (string.Equals(item.Key, TransportPayloadProtection.MarkerItem, StringComparison.Ordinal))
			{
				return item.Value;
			}
		}

		return null;
	}
}
