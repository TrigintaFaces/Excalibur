// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// The receiver subscribes its consumer to its topics once, before the first poll; an unsubscribed consumer
/// polls nothing, so a receiver resolved from the container used to return no records at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class KafkaReceiverSubscribesShould
{
	private static readonly string[] Topics = ["orders", "payments"];

	[Fact]
	public async Task Subscribe_to_its_topics_once_before_the_first_poll()
	{
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		await using var receiver = new KafkaTransportReceiver(
			consumer, "group", NullLogger<KafkaTransportReceiver>.Instance, topics: Topics);

		_ = await receiver.ReceiveAsync(1, CancellationToken.None);
		_ = await receiver.ReceiveAsync(1, CancellationToken.None);

		A.CallTo(() => consumer.Subscribe(A<IEnumerable<string>>.That.Matches(t => t.SequenceEqual(Topics))))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Leave_a_consumer_without_topics_to_its_caller()
	{
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		await using var receiver = new KafkaTransportReceiver(consumer, "group", NullLogger<KafkaTransportReceiver>.Instance);

		_ = await receiver.ReceiveAsync(1, CancellationToken.None);

		A.CallTo(() => consumer.Subscribe(A<IEnumerable<string>>._)).MustNotHaveHappened();
	}
}
