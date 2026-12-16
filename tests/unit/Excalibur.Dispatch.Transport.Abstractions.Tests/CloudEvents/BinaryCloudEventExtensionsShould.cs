// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using CloudNative.CloudEvents;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.CloudEvents;

/// <summary>
/// Binary-mode decoding keeps every attribute the binding carries, not only the ones the decoder names,
/// and refuses a specversion it does not understand instead of reading the event under another version.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class BinaryCloudEventExtensionsShould
{
    public static TheoryData<string, string> Bindings => new()
    {
        { nameof(CloudEventBinding.Kafka), "ce_" },
        { nameof(CloudEventBinding.HouseConvention), "ce-" },
        { nameof(CloudEventBinding.Amqp10), "cloudEvents_" },
        { nameof(CloudEventBinding.Amqp10), "cloudEvents:" },
        { nameof(CloudEventBinding.IbmMq), "ce_" },
        { nameof(CloudEventBinding.Mqtt), "" },
    };

    private static CloudEventBinding Resolve(string name) => name switch
    {
        nameof(CloudEventBinding.Kafka) => CloudEventBinding.Kafka,
        nameof(CloudEventBinding.HouseConvention) => CloudEventBinding.HouseConvention,
        nameof(CloudEventBinding.Amqp10) => CloudEventBinding.Amqp10,
        nameof(CloudEventBinding.IbmMq) => CloudEventBinding.IbmMq,
        nameof(CloudEventBinding.Mqtt) => CloudEventBinding.Mqtt,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static TransportReceivedMessage Binary(string prefix, string specVersion = "1.0", params (string Key, object Value)[] extra)
    {
        var properties = new Dictionary<string, object>
        {
            [prefix + "specversion"] = specVersion,
            [prefix + "id"] = "evt-1",
            [prefix + "type"] = "order.placed",
            [prefix + "source"] = "https://example.test/orders",
        };
        foreach (var (key, value) in extra)
        {
            properties[key] = value;
        }

        return new TransportReceivedMessage { DeliveryId = "m-1", Body = Encoding.UTF8.GetBytes("{}"), Properties = properties };
    }

    [Theory]
    [MemberData(nameof(Bindings))]
    public async Task Keep_extension_attributes_carried_under_the_binding(string binding, string prefix)
    {
        var message = Binary(prefix, extra:
        [
            (prefix + "partitionkey", "customer-7"),
            (prefix + "traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"),
        ]);

        var decoded = await new TransportReceivedMessageCloudEventDecoder(Resolve(binding))
            .TryDecodeAsync(message, CancellationToken.None);

        _ = decoded.ShouldNotBeNull();
        decoded["partitionkey"].ShouldBe("customer-7");
        decoded["traceparent"].ShouldBe("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
    }

    /// <summary>
    /// SAFETY partner. A property outside the binding's prefix is ordinary metadata, never an extension.
    /// </summary>
    [Fact]
    public async Task Not_read_properties_outside_the_binding_prefix_as_extensions()
    {
        var message = Binary("ce_", extra: [("tenant", "t-1"), ("dispatch.messagetype", "X")]);

        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Kafka)
            .TryDecodeAsync(message, CancellationToken.None);

        _ = decoded.ShouldNotBeNull();
        decoded.ExtensionAttributes.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Bindings))]
    public async Task Refuse_an_unknown_specversion(string binding, string prefix)
    {
        var message = Binary(prefix, specVersion: "9.9");

        _ = await Should.ThrowAsync<InvalidOperationException>(
            () => new TransportReceivedMessageCloudEventDecoder(Resolve(binding)).TryDecodeAsync(message, CancellationToken.None));
    }

    [Fact]
    public async Task Refuse_an_unknown_specversion_in_structured_mode()
    {
        var message = new TransportReceivedMessage
        {
            DeliveryId = "m-1",
            ContentType = "application/cloudevents+json",
            Body = Encoding.UTF8.GetBytes("""{"specversion":"9.9","id":"e","type":"t","source":"s"}"""),
        };

        _ = await Should.ThrowAsync<InvalidOperationException>(
            () => new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Kafka).TryDecodeAsync(message, CancellationToken.None));
    }

    /// <summary>
    /// LIVENESS partner: the version every producer sends still decodes.
    /// </summary>
    [Fact]
    public async Task Decode_specversion_1_0()
    {
        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Kafka)
            .TryDecodeAsync(Binary("ce_"), CancellationToken.None);

        decoded.ShouldNotBeNull().SpecVersion.ShouldBe(CloudEventsSpecVersion.V1_0);
    }
}
