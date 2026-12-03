// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs;

/// <summary>
/// A reject without requeue is the dead-letter outcome. When the queue has a dead-letter queue, the
/// message must survive so SQS redrive can move it there; deleting it destroys the copy the DLQ exists
/// to keep. Without a dead-letter queue, the message is discarded (the liveness arm).
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class SqsRejectDeadLetterShould
{
    private const string QueueUrl = "https://sqs.test/queue";

    private static Message SqsMessage(string id) =>
        new() { MessageId = id, Body = "{}", ReceiptHandle = $"rh-{id}" };

    private static IAmazonSQS FakeSqsReturning(params Message[] messages)
    {
        var sqs = A.Fake<IAmazonSQS>();
        A.CallTo(() => sqs.ReceiveMessageAsync(A<ReceiveMessageRequest>._, A<CancellationToken>._))
            .Returns(Task.FromResult(new ReceiveMessageResponse { Messages = [.. messages] }));
        return sqs;
    }

    [Fact]
    public async Task Receiver_LeaveRejectedMessageForRedrive_WhenDeadLetterQueueConfigured()
    {
        var sqs = FakeSqsReturning(SqsMessage("m1"));
        var receiver = new SqsTransportReceiver(sqs, QueueUrl, NullLogger<SqsTransportReceiver>.Instance, hasDeadLetterQueue: true);
        var received = (await receiver.ReceiveAsync(1, CancellationToken.None))[0];

        await receiver.RejectAsync(received, "poison", requeue: false, CancellationToken.None);

        A.CallTo(() => sqs.DeleteMessageAsync(A<DeleteMessageRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => sqs.ChangeMessageVisibilityAsync(A<ChangeMessageVisibilityRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Receiver_DiscardRejectedMessage_WhenNoDeadLetterQueue()
    {
        var sqs = FakeSqsReturning(SqsMessage("m2"));
        var receiver = new SqsTransportReceiver(sqs, QueueUrl, NullLogger<SqsTransportReceiver>.Instance, hasDeadLetterQueue: false);
        var received = (await receiver.ReceiveAsync(1, CancellationToken.None))[0];

        await receiver.RejectAsync(received, "poison", requeue: false, CancellationToken.None);

        A.CallTo(() => sqs.DeleteMessageAsync(
            A<DeleteMessageRequest>.That.Matches(r => r.ReceiptHandle == "rh-m2"), A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Receiver_StillRequeue_WhenDeadLetterQueueConfigured()
    {
        var sqs = FakeSqsReturning(SqsMessage("m3"));
        var receiver = new SqsTransportReceiver(sqs, QueueUrl, NullLogger<SqsTransportReceiver>.Instance, hasDeadLetterQueue: true);
        var received = (await receiver.ReceiveAsync(1, CancellationToken.None))[0];

        await receiver.RejectAsync(received, "retry", requeue: true, CancellationToken.None);

        A.CallTo(() => sqs.ChangeMessageVisibilityAsync(
            A<ChangeMessageVisibilityRequest>.That.Matches(r => r.VisibilityTimeout == 1), A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Subscriber_DeleteRejectedMessage_OnlyWhenNoDeadLetterQueue(bool hasDeadLetterQueue)
    {
        var sqs = A.Fake<IAmazonSQS>();
        using var cts = new CancellationTokenSource();
        var call = 0;
        A.CallTo(() => sqs.ReceiveMessageAsync(A<ReceiveMessageRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                if (++call == 1)
                {
                    return Task.FromResult(new ReceiveMessageResponse { Messages = [SqsMessage("s1")] });
                }

                cts.Cancel();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });
        A.CallTo(() => sqs.DeleteMessageBatchAsync(A<DeleteMessageBatchRequest>._, A<CancellationToken>._))
            .Returns(Task.FromResult(new DeleteMessageBatchResponse()));

        var subscriber = new SqsTransportSubscriber(sqs, QueueUrl, QueueUrl,
            new AwsSqsVisibilityHeartbeatOptions { Enabled = false },
            NullLogger<SqsTransportSubscriber>.Instance, hasDeadLetterQueue: hasDeadLetterQueue);

        await subscriber.SubscribeAsync((_, _) => Task.FromResult(MessageAction.Reject), cts.Token);

        var deleted = A.CallTo(() => sqs.DeleteMessageBatchAsync(
            A<DeleteMessageBatchRequest>.That.Matches(r => r.Entries.Exists(e => e.ReceiptHandle == "rh-s1")),
            A<CancellationToken>._));
        if (hasDeadLetterQueue)
        {
            deleted.MustNotHaveHappened();
        }
        else
        {
            deleted.MustHaveHappened();
        }
    }
}
