// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.CloudEvents;

/// <summary>
/// Google Cloud Pub/Sub has a published CloudEvents protocol binding: binary-mode attributes are
/// <c>ce-</c>-prefixed message attributes, and the message's <c>content-type</c> attribute is the event's
/// <c>datacontenttype</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class PubSubCloudEventBindingShould
{
    private static TransportReceivedMessage Binary(string? contentType, params (string Key, object Value)[] extra)
    {
        var properties = new Dictionary<string, object>
        {
            ["ce-specversion"] = "1.0",
            ["ce-id"] = "evt-1",
            ["ce-type"] = "order.placed",
            ["ce-source"] = "//pubsub.googleapis.com/projects/p/topics/t",
        };
        foreach (var (key, value) in extra)
        {
            properties[key] = value;
        }

        return new TransportReceivedMessage
        {
            DeliveryId = "m-1",
            ContentType = contentType,
            Body = Encoding.UTF8.GetBytes("{}"),
            Properties = properties,
        };
    }

    [Fact]
    public async Task Decode_the_ce_prefixed_attributes()
    {
        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.GooglePubSub)
            .TryDecodeAsync(Binary(null), CancellationToken.None);

        decoded.ShouldNotBeNull().Id.ShouldBe("evt-1");
    }

    [Fact]
    public async Task Read_datacontenttype_from_the_message_content_type()
    {
        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.GooglePubSub)
            .TryDecodeAsync(Binary("application/json"), CancellationToken.None);

        decoded.ShouldNotBeNull().DataContentType.ShouldBe("application/json");
    }

    [Fact]
    public async Task Prefer_the_explicit_datacontenttype_attribute()
    {
        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.GooglePubSub)
            .TryDecodeAsync(Binary("text/plain", ("ce-datacontenttype", "application/json")), CancellationToken.None);

        decoded.ShouldNotBeNull().DataContentType.ShouldBe("application/json");
    }
}
