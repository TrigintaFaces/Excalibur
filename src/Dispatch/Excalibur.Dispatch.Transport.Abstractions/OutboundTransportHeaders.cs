// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// The headers a message bus writes on its default (non-CloudEvents) path, so that the receiving side reads what
/// it needs from them: the message type and id the inbound pump resolves the handler and the inbox key from, and
/// every propagated item, as the CloudEvents path carries each one as an extension attribute.
/// </summary>
internal static class OutboundTransportHeaders
{
	/// <summary>The header naming the message type, read by every transport receiver.</summary>
	internal const string MessageType = "message-type";

	/// <summary>The header carrying the producer's message id where the transport has no native field for it.</summary>
	internal const string MessageId = "message-id";

	/// <summary>The header carrying the content type where the transport has no native field for it.</summary>
	internal const string ContentType = "content-type";

	/// <summary>
	/// The one attribute carrying every propagated item, on a transport whose attribute count is too small to give
	/// each its own (Amazon SQS and SNS allow ten).
	/// </summary>
	internal const string PackedItems = "dispatch-items";

	/// <summary>
	/// Gets the name the message travels under: the context's, else the declared one. A type without a declared
	/// name still sends, under its CLR name, so a send that worked before these headers existed keeps working.
	/// </summary>
	internal static string MessageTypeOf(IDispatchMessage message, IMessageContext context) =>
		MessageTypeOf(message.GetType(), context);

	/// <summary>Gets the name a message of <paramref name="type" /> travels under.</summary>
	internal static string MessageTypeOf(Type type, IMessageContext context) =>
		context.GetMessageType() is { Length: > 0 } named
			? named
			: MessageNameHelper.GetDeclaredName(type) ?? type.FullName ?? type.Name;

	// Brokers refuse an empty attribute value, so an empty context value is treated as absent.

	/// <summary>Gets the message id, minting one when the context has none.</summary>
	internal static string MessageIdOf(IMessageContext context) =>
		context.MessageId is { Length: > 0 } id ? id : Uuid7Extensions.GenerateString();

	/// <summary>Gets the content type, defaulting to JSON.</summary>
	internal static string ContentTypeOf(IMessageContext context) =>
		context.GetContentType() is { Length: > 0 } contentType ? contentType : "application/json";

	/// <summary>Encodes every propagated item of <paramref name="context" /> as one JSON object, or returns null when there are none.</summary>
	internal static string? PackItems(IMessageContext context)
	{
		var items = context.GetPropagatedItems();
		if (items.Count == 0)
		{
			return null;
		}

		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			foreach (var item in items)
			{
				writer.WriteString(item.Key, item.Value);
			}

			writer.WriteEndObject();
		}

		return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
	}

	/// <summary>
	/// Adds each item packed in <paramref name="packed" /> to <paramref name="properties" />, without replacing a
	/// header the message also carries under the same name.
	/// </summary>
	/// <returns><see langword="false" /> when the value is not a packed set of items; nothing is added then.</returns>
	internal static bool TryUnpackItems(string packed, IDictionary<string, object> properties)
	{
		var unpacked = new List<KeyValuePair<string, string>>();
		try
		{
			var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(packed));
			if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
			{
				return false;
			}

			while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
			{
				var key = reader.GetString()!;
				if (!reader.Read() || reader.TokenType != JsonTokenType.String)
				{
					return false;
				}

				unpacked.Add(new KeyValuePair<string, string>(key, reader.GetString()!));
			}

			if (reader.TokenType != JsonTokenType.EndObject)
			{
				return false;
			}
		}
		catch (JsonException)
		{
			return false;
		}

		foreach (var item in unpacked)
		{
			_ = properties.TryAdd(item.Key, item.Value);
		}

		return true;
	}
}
