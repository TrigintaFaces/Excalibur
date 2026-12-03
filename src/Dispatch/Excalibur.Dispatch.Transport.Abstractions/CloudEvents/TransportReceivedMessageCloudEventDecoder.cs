// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;

using CloudNative.CloudEvents;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Decodes a <see cref="CloudEvent"/> from a <see cref="TransportReceivedMessage"/>, the transport-neutral
/// shape every <see cref="ITransportReceiver"/> normalizes into.
/// </summary>
/// <remarks>
/// <para>
/// This is the single decoder the <see cref="ICloudEventDecoder{TInbound}"/> contract calls for: one
/// implementation over the neutral inbound type rather than one per provider. It is possible because
/// <see cref="ITransportReceiver"/> is <b>defined</b> in terms of <see cref="TransportReceivedMessage"/> —
/// normalization is the contract, not a convention — so every provider's message reaches this decoder in
/// the same shape.
/// </para>
/// <para>
/// <b>The attribute names are NOT uniform across transports, and that is the one thing that could make a
/// single decoder silently wrong.</b> Binary-mode CloudEvents attributes arrive in
/// <see cref="TransportReceivedMessage.Properties"/> under several different conventions, because each
/// transport's own wire format dictates the spelling: bare (<c>type</c>), hyphen-prefixed
/// (<c>ce-type</c>), short-underscore (<c>ce_type</c>, which the CloudEvents Kafka binding assigns
/// because a Kafka header key cannot carry a hyphen), long-underscore (<c>cloudEvents_type</c>,
/// which the AMQP binding assigns and prefers because an underscore is usable in a JMS selector) and
/// long-colon (<c>cloudEvents:type</c>, which the same AMQP binding also permits and which earlier
/// revisions of it permitted <i>exclusively</i> — so a conformant AMQP producer emits it and a decoder
/// that probed only the underscore would silently fail to read half that binding's traffic).
/// A decoder that recognised only one convention would decode some transports
/// and hand the rest through undecoded — the failure would be silent, per-transport, and would look
/// exactly like a message that simply carried no CloudEvent. Every convention listed below is therefore probed for every
/// attribute.
/// </para>
/// <para>
/// <b>Total by contract.</b> Every inbound message has a defined outcome: <see langword="null"/> when the
/// message carries no marker (the caller passes it through untouched), a value when it decodes, and a
/// thrown exception when a marker is present but the message is malformed. Returning
/// <see langword="null"/> for a malformed CloudEvent would silently downgrade a corrupt message to an
/// ordinary one.
/// </para>
/// <para>
/// <b>The marker is <c>specversion</c>, and nothing else.</b> It is required in every mode, so a
/// conformant producer always sends it, and its name is specific enough not to collide with ordinary
/// message metadata. That matters because the bare, unprefixed spelling above is also probed: attributes
/// such as <c>id</c>, <c>type</c> and <c>source</c> are ordinary words that routine traffic carries for
/// its own reasons, so treating them as the marker would refuse plain messages as malformed CloudEvents.
/// A new required attribute must not be added to the detection test for the same reason.
/// </para>
/// </remarks>
internal sealed class TransportReceivedMessageCloudEventDecoder(CloudEventBinding binding)
	: ICloudEventDecoder<TransportReceivedMessage>
{
	// How THIS TRANSPORT'S binding names attributes, and nothing else. A universal list would make every
	// transport honour every other binding's spelling: an AMQP attribute name recognised on MQTT, a bare
	// name recognised everywhere.
	private readonly CloudEventBinding _binding = binding ?? throw new ArgumentNullException(nameof(binding));

	/// <summary>The media type identifying a structured-mode CloudEvent, per the CloudEvents spec.</summary>
	private const string StructuredModeMediaType = "application/cloudevents+json";

	/// <inheritdoc />
	public Task<CloudEvent?> TryDecodeAsync(
		TransportReceivedMessage transportMessage,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(transportMessage);
		cancellationToken.ThrowIfCancellationRequested();

		if (IsStructuredMode(transportMessage))
		{
			return Task.FromResult<CloudEvent?>(DecodeStructured(transportMessage));
		}

		// Binary mode is detected on specversion ALONE, and the choice of attribute is the whole safety
		// property. The spec makes specversion required in every mode, so a conformant producer always
		// sends it; it is also the one CloudEvents attribute whose name does not collide with ordinary
		// message metadata. Detecting on id/type/source instead would misread routine traffic, because
		// those names are probed unprefixed too — a plain message carrying a property called "id" would
		// be read as a partially-attributed CloudEvent and refused, turning a normal send into an error
		// on every transport.
		var specVersion = FindAttribute(transportMessage, "specversion");

		if (specVersion is null)
		{
			// Not a CloudEvent. The caller keeps the original message untouched.
			return Task.FromResult<CloudEvent?>(null);
		}

		var id = FindAttribute(transportMessage, "id");
		var type = FindAttribute(transportMessage, "type");
		var source = FindAttribute(transportMessage, "source");

		if (id is null || type is null || source is null)
		{
			throw new InvalidOperationException(
				"The received message declares a CloudEvents specversion but is missing at least one of the "
				+ "required id, type and source attributes. A partially-attributed message is malformed "
				+ "rather than absent, so it is refused instead of being passed through as an ordinary "
				+ "message.");
		}

		return Task.FromResult<CloudEvent?>(DecodeBinary(transportMessage, specVersion, id, type, source));
	}

	private static bool IsStructuredMode(TransportReceivedMessage message) =>
		message.ContentType?.StartsWith(StructuredModeMediaType, StringComparison.OrdinalIgnoreCase) == true;

	/// <summary>
	/// Decodes a structured-mode CloudEvent from the message body.
	/// </summary>
	/// <remarks>
	/// Parsed with <see cref="JsonDocument"/> rather than a reflection-based formatter, and the reason is
	/// structural rather than stylistic: this decoder runs inside a decorator over
	/// <see cref="ITransportReceiver"/>, so anything it requires is inherited by the core transport
	/// contract. A reflection-based decode would force <c>RequiresUnreferencedCode</c> onto
	/// <see cref="ITransportReceiver.ReceiveAsync"/> itself and AOT-annotate every receive call in the
	/// framework, including the ones that never touch CloudEvents. The envelope uses primitive attribute values,
	/// so it needs no reflection; payload values retain their JSON or binary representation for the
	/// consumer to interpret.
	/// </remarks>
	private static CloudEvent DecodeStructured(TransportReceivedMessage message)
	{
		if (message.Body.IsEmpty)
		{
			throw new InvalidOperationException(
				"The received message declares the structured CloudEvents content type but carries an empty "
				+ "body, so there is nothing to decode.");
		}

		using var document = JsonDocument.Parse(message.Body);
		var root = document.RootElement;

		if (root.ValueKind != JsonValueKind.Object)
		{
			throw new InvalidOperationException(
				"The received message declares the structured CloudEvents content type but its body is not a "
				+ "JSON object.");
		}

		var id = ReadString(root, "id");
		var type = ReadString(root, "type");
		var source = ReadString(root, "source");

		if (id is null || type is null || source is null)
		{
			throw new InvalidOperationException(
				"The received message declares the structured CloudEvents content type but is missing at "
				+ "least one of the required id, type and source attributes.");
		}

		var specVersion = ReadString(root, "specversion");
		var cloudEvent = new CloudEvent(ResolveSpecVersion(specVersion))
		{
			Id = id,
			Type = type,
			Source = ToSourceUri(source),
			Data = ReadStructuredData(root),
		};

		ApplyOptionalAttributes(
			cloudEvent,
			ReadString(root, "datacontenttype"),
			ReadString(root, "subject"),
			ReadString(root, "dataschema"),
			ReadString(root, "time"));

		ApplyStructuredExtensions(cloudEvent, root);
		return cloudEvent;
	}

	private static void ApplyStructuredExtensions(CloudEvent cloudEvent, JsonElement root)
	{
		foreach (var property in root.EnumerateObject())
		{
			if (property.Name is "specversion" or "data" or "data_base64"
				|| cloudEvent.GetAttribute(property.Name) is { IsExtension: false }
				|| property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False
					or JsonValueKind.Number or JsonValueKind.String))
			{
				continue;
			}

			var attributeType = property.Value.ValueKind switch
			{
				JsonValueKind.True or JsonValueKind.False => CloudEventAttributeType.Boolean,
				JsonValueKind.Number => CloudEventAttributeType.Integer,
				JsonValueKind.String => CloudEventAttributeType.String,
				_ => throw new InvalidOperationException("The structured CloudEvent extension has no supported primitive mapping."),
			};
			object value = property.Value.ValueKind switch
			{
				JsonValueKind.True or JsonValueKind.False => property.Value.GetBoolean(),
				JsonValueKind.Number => property.Value.GetInt32(),
				_ => property.Value.GetString()!,
			};

			try
			{
				var attribute = CloudEventAttribute.CreateExtension(property.Name, attributeType);
				cloudEvent[attribute] = value;
			}
			catch (ArgumentException error)
			{
				throw new InvalidOperationException("The structured CloudEvent extension is invalid.", error);
			}
		}
	}

	private static string? ReadString(JsonElement root, string name) =>
		root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	/// <summary>
	/// Extracts the structured-mode payload, preferring the spec's base64 form for binary data.
	/// </summary>
	private static object? ReadStructuredData(JsonElement root)
	{
		if (root.TryGetProperty("data_base64", out var base64) && base64.ValueKind == JsonValueKind.String)
		{
			return base64.GetBytesFromBase64();
		}

		if (!root.TryGetProperty("data", out var data))
		{
			return null;
		}

		if (data.ValueKind != JsonValueKind.String && !IsJsonDataContentType(ReadString(root, "datacontenttype")))
		{
			throw new InvalidOperationException("A structured CloudEvent with a non-JSON data content type can only contain string data.");
		}

		// Retain non-string JSON as a value rather than binary so forwarding preserves its representation.
		// Clone owns the value beyond the enclosing JsonDocument's lifetime; no consumer CLR type is inferred.
		// An explicit JSON null remains distinct from an absent data member.
		return data.ValueKind == JsonValueKind.String
			? data.GetString()
			: data.Clone();
	}

	private CloudEvent DecodeBinary(
		TransportReceivedMessage message,
		string specVersion,
		string id,
		string type,
		string source)
	{
		// The caller has already resolved specversion — it is what identified this message as a
		// CloudEvent at all. Taking it as a parameter rather than re-reading it keeps detection and
		// construction reading the same value, so the two can never disagree about which spelling won.
		var cloudEvent = new CloudEvent(ResolveSpecVersion(specVersion))
		{
			Id = id,
			Type = type,
			Source = ToSourceUri(source),
			Data = message.Body.IsEmpty ? null : message.Body.ToArray(),
		};

		// Every protocol binding maps datacontenttype to the transport's own content type in binary mode
		// (HTTP, Kafka, AMQP, MQTT and Pub/Sub alike); a prefixed attribute, where a producer sends one, wins.
		ApplyOptionalAttributes(
			cloudEvent,
			FindAttribute(message, "datacontenttype") ?? message.ContentType,
			FindAttribute(message, "subject"),
			FindAttribute(message, "dataschema"),
			FindAttribute(message, "time"));

		ApplyBinaryExtensions(cloudEvent, message);
		return cloudEvent;
	}

	/// <summary>
	/// Copies every attribute the binding carries that is not a context attribute into the event as a
	/// string-typed extension, so binary mode keeps what structured mode keeps.
	/// </summary>
	/// <remarks>
	/// Binary mode carries no type information, so an extension arrives as its canonical string form, as the
	/// protocol bindings specify. Under a prefixed binding a key carrying the prefix is a CloudEvents
	/// attribute by declaration, so an invalid attribute name there is refused. Under the bare binding every
	/// property is a candidate, and one whose name is not a valid attribute name is ordinary metadata and is
	/// left alone.
	/// </remarks>
	private void ApplyBinaryExtensions(CloudEvent cloudEvent, TransportReceivedMessage message)
	{
		foreach (var (key, raw) in message.Properties)
		{
			if (raw is null || AttributeNameOf(key) is not { } name)
			{
				continue;
			}

			if (name is "specversion" or "data" || cloudEvent.GetAttribute(name) is not null)
			{
				// A context attribute, or an extension an earlier prefix already supplied.
				continue;
			}

			if (!IsValidAttributeName(name))
			{
				if (_binding.Match == CloudEventAttributeMatch.Bare)
				{
					continue;
				}

				throw new InvalidOperationException(
					$"The received message carries the binary-mode CloudEvents attribute '{key}', whose name is not a "
					+ "valid CloudEvents attribute name (lowercase letters and digits only).");
			}

			cloudEvent[CloudEventAttribute.CreateExtension(name, CloudEventAttributeType.String)] = raw as string ?? raw.ToString()!;
		}
	}

	private string? AttributeNameOf(string key)
	{
		if (_binding.Match == CloudEventAttributeMatch.Bare)
		{
			return key;
		}

		foreach (var prefix in _binding.AttributePrefixes)
		{
			if (key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.Ordinal))
			{
				return key[prefix.Length..];
			}
		}

		return null;
	}

	private static bool IsValidAttributeName(string name)
	{
		foreach (var c in name)
		{
			if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')))
			{
				return false;
			}
		}

		return name.Length > 0;
	}

	/// <summary>
	/// Resolves the declared spec version, falling back to the default only when the attribute is absent.
	/// </summary>
	/// <remarks>
	/// An unrecognised version is refused rather than read under the default, because the attribute set and
	/// its meaning are defined per version: decoding a future version's event as 1.0 would report attributes
	/// the producer did not mean.
	/// </remarks>
	private static CloudEventsSpecVersion ResolveSpecVersion(string? specVersion) =>
		specVersion is null
			? CloudEventsSpecVersion.Default
			: CloudEventsSpecVersion.FromVersionId(specVersion)
				?? throw new InvalidOperationException(
					$"The received message declares CloudEvents specversion '{specVersion}', which this decoder does "
					+ "not support.");

	/// <summary>
	/// Converts the source attribute to a URI, preserving it as a relative reference when it is not
	/// absolute — the CloudEvents spec permits either.
	/// </summary>
	private static Uri ToSourceUri(string source) =>
		Uri.TryCreate(source, UriKind.RelativeOrAbsolute, out var uri) ? uri : new Uri(source, UriKind.Relative);

	/// <summary>
	/// Applies the optional attributes shared by both modes, skipping any the message does not carry.
	/// </summary>
	private static void ApplyOptionalAttributes(
		CloudEvent cloudEvent,
		string? dataContentType,
		string? subject,
		string? dataSchema,
		string? time)
	{
		if (dataContentType is not null)
		{
			cloudEvent.DataContentType = dataContentType;
		}

		if (subject is not null)
		{
			cloudEvent.Subject = subject;
		}

		if (dataSchema is not null && Uri.TryCreate(dataSchema, UriKind.RelativeOrAbsolute, out var schemaUri))
		{
			cloudEvent.DataSchema = schemaUri;
		}

		if (time is not null
			&& DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
		{
			cloudEvent.Time = timestamp;
		}
	}

	/// <summary>
	/// Finds a CloudEvents attribute under any of the prefixes a transport may have used.
	/// </summary>
	private string? FindAttribute(TransportReceivedMessage message, string attributeName)
	{
		switch (_binding.Match)
		{
			case CloudEventAttributeMatch.None:
				// No binding, so no binary mode. Structured decoding never reaches here.
				return null;

			case CloudEventAttributeMatch.Bare:
				return Read(message, attributeName);

			default:
				foreach (var prefix in _binding.AttributePrefixes)
				{
					if (Read(message, prefix + attributeName) is { } value)
					{
						return value;
					}
				}

				return null;
		}

		// Exact key lookup, never a scan of the property bag. That is what makes the bare-name binding
		// safe: it asks for "specversion", it does not ask which properties look like attributes. A
		// future change to prefix-scanning would make the bare binding match everything, so if this
		// becomes a search, the bare case needs its own guard first.
		static string? Read(TransportReceivedMessage message, string key) =>
			message.Properties.TryGetValue(key, out var value) && value is not null
				? value as string ?? value.ToString()
				: null;
	}

	private static bool IsJsonDataContentType(string? contentType)
	{
		if (contentType is null)
		{
			return true;
		}

		if (contentType.Length == 0)
		{
			return false;
		}

		var mediaType = new System.Net.Mime.ContentType(contentType).MediaType;
		return mediaType.EndsWith("/json", StringComparison.Ordinal)
			|| mediaType.EndsWith("+json", StringComparison.Ordinal);
	}
}
