// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using CloudNative.CloudEvents;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.CloudEvents;

/// <summary>
/// Binds the public way a consumer reads a decoded inbound CloudEvent, on both the pull and the push
/// path, with no string key typed by the consumer.
/// </summary>
/// <remarks>
/// Every arm drives the REAL decoder over a wire-shaped message; none stubs the decoder. The inner
/// receiver and subscriber are the only fakes.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ReceivedCloudEventAccessShould
{
    private const string StructuredBody =
        """{"specversion":"1.0","id":"evt-1","type":"order.placed","source":"urn:orders","data":"hello"}""";

    [Fact]
    public async Task Expose_the_decoded_event_on_the_pull_path()
    {
        var message = Structured(StructuredBody);

        var received = await Pull(message).ReceiveAsync(10, CancellationToken.None);

        received.ShouldHaveSingleItem().TryGetCloudEvent(out var cloudEvent).ShouldBeTrue();
        cloudEvent!.Id.ShouldBe("evt-1");
        cloudEvent.Type.ShouldBe("order.placed");
        message.TryGetCloudEventDecodeError(out _).ShouldBeFalse(
            "decoded and malformed are mutually exclusive");
    }

    [Fact]
    public async Task Report_neither_an_event_nor_an_error_for_ordinary_traffic()
    {
        var message = new TransportReceivedMessage { DeliveryId = "m-1", Body = Encoding.UTF8.GetBytes("plain") };

        _ = await Pull(message).ReceiveAsync(10, CancellationToken.None);

        message.TryGetCloudEvent(out var cloudEvent).ShouldBeFalse();
        cloudEvent.ShouldBeNull();
        message.TryGetCloudEventDecodeError(out var error).ShouldBeFalse();
        error.ShouldBeNull();
    }

    [Fact]
    public async Task Expose_the_decode_failure_of_a_malformed_event_on_the_pull_path()
    {
        var message = Structured("this is not json");

        _ = await Pull(message).ReceiveAsync(10, CancellationToken.None);

        message.TryGetCloudEventDecodeError(out var error).ShouldBeTrue(
            "a malformed CloudEvent must be distinguishable from a message that never was one");
        _ = error.ShouldNotBeNull();
        message.TryGetCloudEvent(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Decode_before_the_handler_runs_on_the_push_path()
    {
        var message = Structured(StructuredBody);
        CloudEvent? seen = null;

        var action = await Push(message, (delivered, _) =>
        {
            delivered.TryGetCloudEvent(out seen).ShouldBeTrue();
            return Task.FromResult(MessageAction.Reject);
        });

        _ = seen.ShouldNotBeNull("a push subscriber's handler must see the decoded event, as a pull caller does");
        seen.Id.ShouldBe("evt-1");
        action.ShouldBe(MessageAction.Reject, "the handler's settlement decision passes through unchanged");
    }

    [Fact]
    public async Task Still_deliver_a_malformed_event_to_the_push_handler_carrying_its_failure()
    {
        var message = Structured("this is not json");
        var delivered = false;
        Exception? error = null;

        _ = await Push(message, (m, _) =>
        {
            delivered = true;
            m.TryGetCloudEventDecodeError(out error).ShouldBeTrue();
            return Task.FromResult(MessageAction.Acknowledge);
        });

        delivered.ShouldBeTrue("a malformed event is delivered with an annotation, never dropped");
        _ = error.ShouldNotBeNull();
    }

    [Fact]
    public async Task Pass_ordinary_traffic_to_the_push_handler_unmarked()
    {
        var message = new TransportReceivedMessage { DeliveryId = "m-1", Body = Encoding.UTF8.GetBytes("plain") };

        _ = await Push(message, (_, _) => Task.FromResult(MessageAction.Acknowledge));

        message.ProviderData.ShouldBeEmpty();
    }

    private static TransportReceivedMessage Structured(string body) => new()
    {
        DeliveryId = "m-1",
        ContentType = "application/cloudevents+json; charset=utf-8",
        Body = Encoding.UTF8.GetBytes(body),
    };

    private static ITransportReceiver Pull(TransportReceivedMessage message)
    {
        var inner = A.Fake<ITransportReceiver>();
        _ = A.CallTo(() => inner.ReceiveAsync(A<int>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<TransportReceivedMessage>>([message]));

        return inner.WithCloudEventDecoding(CloudEventBinding.StructuredOnly);
    }

    /// <summary>
    /// Subscribes through the decorated subscriber, then plays the broker: hands <paramref name="message"/>
    /// to whatever handler reached the inner subscriber and returns that handler's answer.
    /// </summary>
    private static async Task<MessageAction> Push(
        TransportReceivedMessage message,
        Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler)
    {
        Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>>? reachedInner = null;
        var inner = A.Fake<ITransportSubscriber>();
        _ = A.CallTo(() => inner.SubscribeAsync(
                A<Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>>>._,
                A<CancellationToken>._))
            .Invokes(call => reachedInner =
                call.GetArgument<Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>>>(0))
            .Returns(Task.CompletedTask);

        await inner.WithCloudEventDecoding(CloudEventBinding.StructuredOnly)
            .SubscribeAsync(handler, CancellationToken.None);

        return await reachedInner!(message, CancellationToken.None);
    }
}
