// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.CloudEvents;

/// <summary>
/// The one writer every message bus uses for its default envelope: what it writes under a binding decodes, through
/// the same binding's decoder, to a CloudEvent carrying the id, type, source and data content type it was given.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class OutboundCloudEventAttributesShould
{
	public static TheoryData<string, bool> Bindings => new()
	{
		{ nameof(CloudEventBinding.Kafka), true },
		{ nameof(CloudEventBinding.Amqp10), true },
		{ nameof(CloudEventBinding.GooglePubSub), true },
		{ nameof(CloudEventBinding.HouseConvention), true },
		{ nameof(CloudEventBinding.HouseConvention), false },
		{ nameof(CloudEventBinding.Mqtt), true },
	};

	private static CloudEventBinding Resolve(string name) => name switch
	{
		nameof(CloudEventBinding.Kafka) => CloudEventBinding.Kafka,
		nameof(CloudEventBinding.Amqp10) => CloudEventBinding.Amqp10,
		nameof(CloudEventBinding.GooglePubSub) => CloudEventBinding.GooglePubSub,
		nameof(CloudEventBinding.HouseConvention) => CloudEventBinding.HouseConvention,
		nameof(CloudEventBinding.Mqtt) => CloudEventBinding.Mqtt,
		_ => throw new ArgumentOutOfRangeException(nameof(name)),
	};

	[Theory]
	[MemberData(nameof(Bindings))]
	public async Task Write_attributes_that_the_same_binding_decodes(string bindingName, bool nativeContentType)
	{
		var binding = Resolve(bindingName);
		var context = new MessageContext();
		var properties = Write(binding, context, nativeContentType);

		var decoded = await Decode(binding, properties, nativeContentType ? OutboundCloudEventAttributes.DataContentTypeOf(context) : null);

		_ = decoded.ShouldNotBeNull();
		decoded.Id.ShouldBe("evt-1");
		decoded.Type.ShouldBe("orders.placed");
		decoded.Source!.ToString().ShouldBe("orders");
		decoded.DataContentType.ShouldBe("application/json");
		_ = decoded.Time.ShouldNotBeNull();
	}

	[Fact]
	public void Write_datacontenttype_as_an_attribute_only_when_the_transport_has_no_native_slot()
	{
		var withSlot = Write(CloudEventBinding.Kafka, new MessageContext(), nativeContentType: true);
		var without = Write(CloudEventBinding.HouseConvention, new MessageContext(), nativeContentType: false);

		withSlot.Keys.ShouldBe(["ce_specversion", "ce_id", "ce_type", "ce_source", "ce_time"], ignoreOrder: true);
		without["ce-datacontenttype"].ShouldBe("application/json");
	}

	[Fact]
	public async Task Describe_a_protected_payload_as_ciphertext_and_carry_its_marker()
	{
		var context = new MessageContext();
		context.SetPropagatedItem(TransportPayloadProtection.MarkerItem, "key-1");

		var properties = Write(CloudEventBinding.HouseConvention, context, nativeContentType: false);
		var decoded = await Decode(CloudEventBinding.HouseConvention, properties, contentType: null);

		_ = decoded.ShouldNotBeNull();
		decoded.DataContentType.ShouldBe("application/octet-stream");
		decoded[CloudEventPayloadProtection.MarkerAttribute].ShouldBe("key-1");
	}

	[Fact]
	public void Carry_no_marker_and_describe_json_when_the_payload_was_not_protected()
	{
		var properties = Write(CloudEventBinding.HouseConvention, new MessageContext(), nativeContentType: false);

		properties["ce-datacontenttype"].ShouldBe("application/json");
		properties.Keys.ShouldNotContain("ce-" + CloudEventPayloadProtection.MarkerAttribute);
	}

	[Fact]
	public void Refuse_a_binding_that_has_no_binary_mode()
	{
		_ = Should.Throw<InvalidOperationException>(() => Write(CloudEventBinding.StructuredOnly, new MessageContext(), true));
	}

	private static Dictionary<string, object> Write(CloudEventBinding binding, MessageContext context, bool nativeContentType)
	{
		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		OutboundCloudEventAttributes.Write(
			binding, context, "evt-1", "orders.placed", "orders", nativeContentType, properties, static (p, k, v) => p[k] = v);
		return properties;
	}

	private static Task<CloudNative.CloudEvents.CloudEvent?> Decode(CloudEventBinding binding, Dictionary<string, object> properties, string? contentType) =>
		new TransportReceivedMessageCloudEventDecoder(binding).TryDecodeAsync(
			new TransportReceivedMessage { DeliveryId = "m-1", Body = Encoding.UTF8.GetBytes("{}"), ContentType = contentType, Properties = properties },
			CancellationToken.None);
}
