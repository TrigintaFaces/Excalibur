// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Google;
using Excalibur.Dispatch.Transport.GooglePubSub.Internal;

using Google.Cloud.PubSub.V1;
using Google.Protobuf;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.GooglePubSub;

/// <summary>
/// A reject without requeue is the dead-letter outcome. With a dead-letter policy the message is
/// nacked so Pub/Sub can route it to the dead-letter topic; acknowledging it would remove it before the
/// policy ever sees it. Without a policy it is acknowledged (discarded) so it does not loop forever.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class PubSubRejectDeadLetterShould
{
    private const string Subscription = "projects/test/subscriptions/test-sub";

    private static async Task<(ISubscriberApiClientSeam Client, PubSubTransportReceiver Receiver, TransportReceivedMessage Message)>
        ReceiveOneAsync(bool hasDeadLetterPolicy)
    {
        var client = A.Fake<ISubscriberApiClientSeam>();
        var response = new PullResponse();
        response.ReceivedMessages.Add(new ReceivedMessage
        {
            AckId = "ack-1",
            Message = new PubsubMessage { MessageId = "m1", Data = ByteString.CopyFromUtf8("{}") },
        });
        A.CallTo(() => client.PullAsync(A<PullRequest>._, A<CancellationToken>._)).Returns(Task.FromResult(response));
        var receiver = new PubSubTransportReceiver(client, Subscription, NullLogger<PubSubTransportReceiver>.Instance,
            hasDeadLetterPolicy: hasDeadLetterPolicy);
        var messages = await receiver.ReceiveAsync(1, CancellationToken.None);
        return (client, receiver, messages[0]);
    }

    [Fact]
    public async Task Receiver_NackRejectedMessage_WhenDeadLetterPolicyConfigured()
    {
        var (client, receiver, message) = await ReceiveOneAsync(hasDeadLetterPolicy: true);

        await receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None);

        A.CallTo(() => client.ModifyAckDeadlineAsync(Subscription,
            A<IEnumerable<string>>.That.Matches(ids => ids.Contains("ack-1")), 0, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => client.AcknowledgeAsync(A<string>._, A<IEnumerable<string>>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Receiver_AcknowledgeRejectedMessage_WhenNoDeadLetterPolicy()
    {
        var (client, receiver, message) = await ReceiveOneAsync(hasDeadLetterPolicy: false);

        await receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None);

        A.CallTo(() => client.AcknowledgeAsync(Subscription,
            A<IEnumerable<string>>.That.Matches(ids => ids.Contains("ack-1")), A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Subscriber_SettleRejectedMessage_ByDeadLetterPolicy(bool hasDeadLetterPolicy)
    {
        var client = A.Fake<ISubscriberClientSeam>();
        Func<PubsubMessage, CancellationToken, Task<SubscriberClient.Reply>>? sdkHandler = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => client.StartAsync(A<Func<PubsubMessage, CancellationToken, Task<SubscriberClient.Reply>>>._))
            .Invokes(call =>
            {
                sdkHandler = call.GetArgument<Func<PubsubMessage, CancellationToken, Task<SubscriberClient.Reply>>>(0);
                started.TrySetResult();
            })
            .Returns(Task.CompletedTask);

        using var cts = new CancellationTokenSource();
        var subscriber = new PubSubTransportSubscriber(client, Subscription, NullLogger<PubSubTransportSubscriber>.Instance,
            hasDeadLetterPolicy: hasDeadLetterPolicy);
        var subscribeTask = subscriber.SubscribeAsync((_, _) => Task.FromResult(MessageAction.Reject), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var reply = await sdkHandler!(new PubsubMessage { MessageId = "s1", Data = ByteString.CopyFromUtf8("{}") }, CancellationToken.None);

        reply.ShouldBe(hasDeadLetterPolicy ? SubscriberClient.Reply.Nack : SubscriberClient.Reply.Ack);

        await cts.CancelAsync();
        await subscribeTask;
    }
}
