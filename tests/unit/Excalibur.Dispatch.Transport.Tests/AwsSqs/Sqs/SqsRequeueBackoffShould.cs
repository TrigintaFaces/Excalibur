// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly (FakeItEasy stores ValueTask)

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs.Sqs;

/// <summary>
/// A requeued SQS message becomes visible again after a backoff that grows with its receive count, never at
/// once: a visibility of zero redelivers immediately, so a failing handler spins against its dependency.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Platform")]
public sealed class SqsRequeueBackoffShould
{
	private const string QueueUrl = "https://sqs.us-east-1.amazonaws.com/123456789/test-queue";

	[Theory]
	[InlineData("1", 1)]
	[InlineData("3", 4)]
	[InlineData("40", 60)]
	public async Task Receiver_requeue_with_a_visibility_that_grows_with_the_receive_count(string receiveCount, int expectedSeconds)
	{
		var sqs = A.Fake<IAmazonSQS>();
		A.CallTo(() => sqs.ReceiveMessageAsync(A<ReceiveMessageRequest>._, A<CancellationToken>._))
			.Returns(new ReceiveMessageResponse { Messages = [Message(receiveCount)] });
		await using var receiver = new SqsTransportReceiver(sqs, QueueUrl, NullLogger<SqsTransportReceiver>.Instance);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		await receiver.RejectAsync(message, "transient", requeue: true, CancellationToken.None);

		A.CallTo(() => sqs.ChangeMessageVisibilityAsync(
				A<ChangeMessageVisibilityRequest>.That.Matches(r => r.VisibilityTimeout == expectedSeconds), A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData(false, "3", 4)] // the handler asked for a requeue
	[InlineData(true, "3", 4)]  // the handler threw
	public async Task Subscriber_requeue_with_the_same_backoff(bool handlerThrows, string receiveCount, int expectedSeconds)
	{
		var sqs = A.Fake<IAmazonSQS>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		var calls = 0;
		A.CallTo(() => sqs.ReceiveMessageAsync(A<ReceiveMessageRequest>._, A<CancellationToken>._))
			.ReturnsLazily(_ =>
			{
				if (++calls == 1)
				{
					return Task.FromResult(new ReceiveMessageResponse { Messages = [Message(receiveCount)] });
				}

				cts.Cancel();
				return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
			});
		await using var subscriber = new SqsTransportSubscriber(
			sqs, "test-source", QueueUrl, new AwsSqsVisibilityHeartbeatOptions(), NullLogger<SqsTransportSubscriber>.Instance);

		await subscriber.SubscribeAsync(
			(_, _) => handlerThrows ? throw new TimeoutException("dependency down") : Task.FromResult(MessageAction.Requeue),
			cts.Token);

		A.CallTo(() => sqs.ChangeMessageVisibilityBatchAsync(
				A<ChangeMessageVisibilityBatchRequest>.That.Matches(r => r.Entries.Count == 1 && r.Entries[0].VisibilityTimeout == expectedSeconds),
				A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	private static Message Message(string receiveCount) => new()
	{
		MessageId = "sqs-1",
		Body = "x",
		ReceiptHandle = "rh-1",
		Attributes = new Dictionary<string, string> { ["ApproximateReceiveCount"] = receiveCount },
	};
}
