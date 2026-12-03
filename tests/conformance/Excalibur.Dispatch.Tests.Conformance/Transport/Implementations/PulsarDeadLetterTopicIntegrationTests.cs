// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Pulsar;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Excalibur.Dispatch.Tests.Conformance.Transport.Implementations;

/// <summary>
/// Against a real Pulsar broker: a reject without requeue puts the message on the configured dead-letter
/// topic, resolved through the real <c>AddPulsarTransport</c> registration.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Transport")]
[Trait("Transport", "Pulsar")]
public sealed class PulsarDeadLetterTopicIntegrationTests(PulsarContainerFixture fixture) : IClassFixture<PulsarContainerFixture>
{
	[Fact]
	public async Task Put_a_rejected_message_on_the_dead_letter_topic()
	{
		fixture.Available.ShouldBeTrue("this arm needs a real broker and is never skipped");
		var topic = $"persistent://public/default/dlq-src-{Guid.NewGuid():N}";
		var deadLetterTopic = $"persistent://public/default/dlq-{Guid.NewGuid():N}";

		await using var provider = new ServiceCollection()
			.AddLogging()
			.AddPulsarTransport("orders", pulsar => pulsar
				.ServiceUrl(fixture.ServiceUrl).RequireTls(false).Topic(topic)
				.SubscriptionName($"orders-{Guid.NewGuid():N}")
				.SubscriptionInitialPosition(PulsarSubscriptionInitialPosition.Earliest)
				.ConfigureReceive(receive => receive.DeadLetterTopic = deadLetterTopic))
			.AddPulsarTransport("dlq", pulsar => pulsar
				.ServiceUrl(fixture.ServiceUrl).RequireTls(false).Topic(deadLetterTopic)
				.SubscriptionName($"dlq-{Guid.NewGuid():N}")
				.SubscriptionInitialPosition(PulsarSubscriptionInitialPosition.Earliest))
			.BuildServiceProvider();

		var sender = provider.GetRequiredKeyedService<ITransportSender>("orders");
		var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("orders");
		var deadLetterReceiver = provider.GetRequiredKeyedService<ITransportReceiver>("dlq");

		_ = await sender.SendAsync(new TransportMessage { Id = "poison-1", Body = "payload"u8.ToArray() }, CancellationToken.None);
		var received = await ReceiveOneAsync(receiver);

		await receiver.RejectAsync(received, "poison", requeue: false, CancellationToken.None);

		var copy = await ReceiveOneAsync(deadLetterReceiver);
		copy.Body.ToArray().ShouldBe("payload"u8.ToArray());
		copy.Properties["dead-letter-reason"].ShouldBe("poison");
		await deadLetterReceiver.AcknowledgeAsync(copy, CancellationToken.None);
	}

	private static async Task<TransportReceivedMessage> ReceiveOneAsync(ITransportReceiver receiver)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		var messages = await receiver.ReceiveAsync(1, timeout.Token);
		return messages.ShouldHaveSingleItem();
	}
}
