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
/// The Pub/Sub receiver and subscriber carry a redelivery-stable identity as
/// <see cref="TransportReceivedMessage.MessageId"/>: the server-assigned message id, which every redelivery of a
/// publish keeps, else the producer's <c>message-id</c> attribute. When neither exists the Id is a fresh Guid that a
/// redelivery does not carry, so the message is left unkeyed rather than keyed on it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class PubSubDeliveryIdentityShould
{
	private const string Source = "projects/test-project/subscriptions/orders-subscription";

	[Theory]
	[InlineData("srv-1", null, "srv-1")]
	[InlineData("", "order-42", "order-42")]
	[InlineData("", null, null)]
	public async Task Carry_a_redelivery_stable_id_from_the_receiver(string nativeId, string? attributeId, string? expected)
	{
		var client = A.Fake<ISubscriberApiClientSeam>();
		var response = new PullResponse();
		response.ReceivedMessages.Add(new ReceivedMessage { AckId = "ack-1", Message = Native(nativeId, attributeId) });
		A.CallTo(() => client.PullAsync(A<PullRequest>._, A<CancellationToken>._)).Returns(Task.FromResult(response));
		await using var receiver = new PubSubTransportReceiver(client, Source, NullLogger<PubSubTransportReceiver>.Instance);

		var received = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		received.MessageId.ShouldBe(expected);
	}

	[Theory]
	[InlineData("srv-1", null, "srv-1")]
	[InlineData("", "order-42", "order-42")]
	[InlineData("", null, null)]
	public async Task Carry_a_redelivery_stable_id_from_the_subscriber(string nativeId, string? attributeId, string? expected)
	{
		var client = A.Fake<ISubscriberClientSeam>();
		Func<PubsubMessage, CancellationToken, Task<SubscriberClient.Reply>>? handler = null;
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => client.StartAsync(A<Func<PubsubMessage, CancellationToken, Task<SubscriberClient.Reply>>>._))
			.Invokes((Func<PubsubMessage, CancellationToken, Task<SubscriberClient.Reply>> h) =>
			{
				handler = h;
				started.TrySetResult();
			})
			.Returns(Task.CompletedTask);
		await using var subscriber = new PubSubTransportSubscriber(client, Source, NullLogger<PubSubTransportSubscriber>.Instance);
		string? seen = "unset";
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

		var run = subscriber.SubscribeAsync(
			(message, _) =>
			{
				seen = message.MessageId;
				return Task.FromResult(MessageAction.Acknowledge);
			},
			stop.Token);
		await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
		_ = await handler!(Native(nativeId, attributeId), CancellationToken.None);

		seen.ShouldBe(expected);
		await stop.CancelAsync();
		await run;
	}

	private static PubsubMessage Native(string nativeId, string? attributeId)
	{
		var message = new PubsubMessage { MessageId = nativeId, Data = ByteString.CopyFrom([1]) };
		if (attributeId is not null)
		{
			message.Attributes["message-id"] = attributeId;
		}

		return message;
	}
}
