// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly (FakeItEasy stores ValueTask)

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs.Sqs;

/// <summary>
/// When the visibility heartbeat stops -- an extension fails, or the extension budget runs out -- the message
/// becomes visible to other consumers while the handler still runs. The handler's token is cancelled, and the
/// message is not settled through the lapsed delivery, so the consumer that now holds it decides its fate.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Platform")]
public sealed class SqsHeartbeatLossShould
{
	private const string QueueUrl = "https://sqs.us-east-1.amazonaws.com/123456789/test-queue";

	[Theory]
	[InlineData(true)]  // the extension call fails
	[InlineData(false)] // the extension budget is exhausted
	public async Task Cancel_the_handler_and_not_settle_when_the_heartbeat_stops(bool extensionFails)
	{
		var sqs = A.Fake<IAmazonSQS>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		SingleMessage(sqs, cts);
		if (extensionFails)
		{
			A.CallTo(() => sqs.ChangeMessageVisibilityAsync(A<ChangeMessageVisibilityRequest>._, A<CancellationToken>._))
				.ThrowsAsync(new AmazonSQSException("ReceiptHandle is invalid"));
		}

		var heartbeat = new AwsSqsVisibilityHeartbeatOptions
		{
			Enabled = true,
			Interval = TimeSpan.FromMilliseconds(50),
			VisibilityTimeout = TimeSpan.FromSeconds(5),
			MaxExtension = extensionFails ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(120),
		};
		await using var subscriber = new SqsTransportSubscriber(sqs, "test-source", QueueUrl, heartbeat, NullLogger<SqsTransportSubscriber>.Instance);
		var handlerCancelled = false;

		await subscriber.SubscribeAsync(
			async (_, ct) =>
			{
				try
				{
					await Task.Delay(TimeSpan.FromSeconds(10), ct);
				}
				catch (OperationCanceledException) when (!cts.IsCancellationRequested)
				{
					handlerCancelled = true;
					return MessageAction.Acknowledge; // a handler that finishes anyway must not settle a lapsed delivery
				}

				return MessageAction.Acknowledge;
			},
			cts.Token);

		handlerCancelled.ShouldBeTrue("losing the visibility lock must cancel the handler's token");
		A.CallTo(() => sqs.DeleteMessageBatchAsync(A<DeleteMessageBatchRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => sqs.ChangeMessageVisibilityBatchAsync(A<ChangeMessageVisibilityBatchRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	/// <summary>LIVENESS. A handler that finishes while the heartbeat holds the lock is settled normally.</summary>
	[Fact]
	public async Task Settle_a_handler_that_finishes_while_the_heartbeat_holds()
	{
		var sqs = A.Fake<IAmazonSQS>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		SingleMessage(sqs, cts);
		var heartbeat = new AwsSqsVisibilityHeartbeatOptions
		{
			Enabled = true,
			Interval = TimeSpan.FromMilliseconds(50),
			VisibilityTimeout = TimeSpan.FromSeconds(5),
			MaxExtension = TimeSpan.FromMinutes(1),
		};
		await using var subscriber = new SqsTransportSubscriber(sqs, "test-source", QueueUrl, heartbeat, NullLogger<SqsTransportSubscriber>.Instance);

		await subscriber.SubscribeAsync(
			async (_, ct) =>
			{
				await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
				return MessageAction.Acknowledge;
			},
			cts.Token);

		A.CallTo(() => sqs.DeleteMessageBatchAsync(
				A<DeleteMessageBatchRequest>.That.Matches(r => r.Entries.Exists(e => e.ReceiptHandle == "rh-1")), A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	private static void SingleMessage(IAmazonSQS sqs, CancellationTokenSource cts)
	{
		var calls = 0;
		A.CallTo(() => sqs.ReceiveMessageAsync(A<ReceiveMessageRequest>._, A<CancellationToken>._))
			.ReturnsLazily(_ =>
			{
				if (++calls == 1)
				{
					return Task.FromResult(new ReceiveMessageResponse
					{
						Messages = [new Message { MessageId = "m-1", Body = "x", ReceiptHandle = "rh-1" }],
					});
				}

				cts.Cancel();
				return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
			});
	}
}
