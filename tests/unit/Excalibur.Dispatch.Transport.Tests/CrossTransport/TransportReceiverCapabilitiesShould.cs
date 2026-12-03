// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport.Google;
using Excalibur.Dispatch.Transport.GooglePubSub.Internal;
using Excalibur.Dispatch.Transport.IbmMq;
using Excalibur.Dispatch.Transport.Mqtt;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.Tests.CrossTransport;

/// <summary>
/// Each receiver reports whether a reject without requeue keeps a copy, and whether its delivery count is
/// reliable. The inbound pump refuses to start without a dead-letter destination, so a report that claims
/// one the transport does not have would let the pump discard messages, and a report that denies one it
/// does have would keep a working endpoint from starting.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class TransportReceiverCapabilitiesShould
{
	[Fact]
	public async Task Service_Bus_always_has_a_dead_letter_queue_and_counts_deliveries()
	{
		await using var receiver = new ServiceBusTransportReceiver(A.Fake<IServiceBusReceiverSeam>(), "q", NullLogger<ServiceBusTransportReceiver>.Instance);

		var capabilities = TransportReceiverCapabilities.Of(receiver);

		capabilities.HasDeadLetterDestination.ShouldBeTrue();
		capabilities.ReportsDeliveryCount.ShouldBeTrue();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Pub_Sub_reports_what_its_dead_letter_policy_provides(bool hasPolicy)
	{
		await using var receiver = new PubSubTransportReceiver(
			A.Fake<ISubscriberApiClientSeam>(), "projects/p/subscriptions/s", NullLogger<PubSubTransportReceiver>.Instance,
			hasDeadLetterPolicy: hasPolicy);

		var capabilities = TransportReceiverCapabilities.Of(receiver);

		capabilities.HasDeadLetterDestination.ShouldBe(hasPolicy);
		capabilities.ReportsDeliveryCount.ShouldBe(hasPolicy, "Pub/Sub sets a delivery attempt only under a dead-letter policy");
	}

	[Theory]
	[InlineData(null, false)]
	[InlineData("DEV.BACKOUT", true)]
	public async Task IBM_MQ_has_a_dead_letter_destination_only_with_a_backout_queue(string? backoutQueue, bool expected)
	{
		await using var receiver = new IbmMqTransportReceiver(
			A.Fake<IIbmMqConnectionProvider>(), "DEV.QUEUE.1",
			new IbmMqReceiveTuningOptions { BackoutQueueName = backoutQueue }, NullLogger<IbmMqTransportReceiver>.Instance);

		var capabilities = TransportReceiverCapabilities.Of(receiver);

		capabilities.HasDeadLetterDestination.ShouldBe(expected);
		capabilities.ReportsDeliveryCount.ShouldBeTrue();
	}

	[Fact]
	public async Task MQTT_has_no_dead_letter_destination_and_no_count()
	{
		await using var receiver = new MqttTransportReceiver(
			A.Fake<IMqttConnectionProvider>(), new MqttOptions { Host = "h", ClientId = "c", Topic = "t" }, NullLogger<MqttTransportReceiver>.Instance);

		var capabilities = TransportReceiverCapabilities.Of(receiver);

		capabilities.HasDeadLetterDestination.ShouldBeFalse();
		capabilities.ReportsDeliveryCount.ShouldBeFalse();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RabbitMQ_has_a_dead_letter_destination_only_with_a_dead_letter_exchange(bool hasDeadLetterExchange)
	{
		await using var receiver = new RabbitMqTransportReceiver(
			A.Fake<IChannel>(), "q", "q", NullLogger<RabbitMqTransportReceiver>.Instance, hasDeadLetterExchange: hasDeadLetterExchange);

		var capabilities = TransportReceiverCapabilities.Of(receiver);

		capabilities.HasDeadLetterDestination.ShouldBe(hasDeadLetterExchange);
		capabilities.ReportsDeliveryCount.ShouldBeFalse("only quorum queues count deliveries");
	}
}
