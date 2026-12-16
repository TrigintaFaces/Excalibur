// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.Mqtt;

using MQTTnet;
using MQTTnet.Packets;

namespace Excalibur.Dispatch.Transport.Tests.Mqtt;

/// <summary>
/// Binds the producer's message identity across the MQTT wire: the sender writes it, and the receiver
/// reports it as the received message's identity, so a redelivery is recognisable as the same message.
/// </summary>
/// <remarks>
/// <para>
/// Every arm resolves the keyed sender and receiver through <c>AddMqttTransport</c> and plays the broker
/// through a fake MQTT client. Assertions are on the native message handed to that client and on what the
/// receiver returns for a native message raised on it.
/// </para>
/// <para>
/// No broker is involved. That a real broker retransmits user properties unchanged on a QoS 1 redelivery
/// is a property of MQTT 5, not something these arms measure.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class MqttMessageIdentityShould : IAsyncDisposable
{
	private const string Name = "mqtt-identity";
	private const string MessageIdProperty = "message-id";
	private const string Tag = "x-delivery-tag";

	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

	private readonly IMqttClient _client = A.Fake<IMqttClient>();
	private readonly List<MqttApplicationMessage> _published = [];
	private readonly List<string> _acknowledged = [];
	private readonly ServiceProvider _provider;

	public MqttMessageIdentityShould()
	{
		_ = A.CallTo(() => _client.IsConnected).Returns(true);
		_ = A.CallTo(() => _client.PublishAsync(A<MqttApplicationMessage>._, A<CancellationToken>._))
			.Invokes(call => _published.Add(call.GetArgument<MqttApplicationMessage>(0)!))
			.Returns(new MqttClientPublishResult(0, MqttClientPublishReasonCode.Success, null, []));

		var connection = A.Fake<IMqttConnectionProvider>();
		_ = A.CallTo(() => connection.CreateClient()).Returns(_client);
		_ = A.CallTo(() => connection.BuildClientOptions("sub"))
			.Returns(new MqttClientOptionsBuilder().WithTcpServer("localhost")
				.WithCleanStart(false).WithSessionExpiryInterval(3600).Build());

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton(Name, connection);
		_ = services.AddMqttTransport(Name, options =>
		{
			options.Host = "localhost";
			options.ClientId = "identity";
			options.Topic = "orders/events";
			options.RequireTls = false;
		});
		_provider = services.BuildServiceProvider();
	}

	private ITransportSender Sender => _provider.GetRequiredKeyedService<ITransportSender>(Name);

	private ITransportReceiver Receiver => _provider.GetRequiredKeyedService<ITransportReceiver>(Name);

	public async ValueTask DisposeAsync()
	{
		await _provider.DisposeAsync();
		_client.Dispose();
	}

	[Fact]
	public async Task Write_the_message_id_to_the_wire_as_a_user_property()
	{
		var message = TransportMessage.FromString("body");
		message.Id = "order-42";
		message.Properties["x-client"] = "checkout";

		(await Sender.SendAsync(message, CancellationToken.None)).IsSuccess.ShouldBeTrue();

		var wire = _published.ShouldHaveSingleItem();
		wire.UserProperties.ShouldNotBeNull().Where(p => p.Name == MessageIdProperty)
			.ShouldHaveSingleItem().Value.ShouldBe("order-42");
		wire.UserProperties.ShouldContain(p => p.Name == "x-client" && p.Value == "checkout");
	}

	[Fact]
	public async Task Write_the_message_id_when_the_message_carries_no_other_property()
	{
		var message = TransportMessage.FromString("body");
		message.Id = "order-43";

		_ = await Sender.SendAsync(message, CancellationToken.None);

		_published.ShouldHaveSingleItem().UserProperties.ShouldNotBeNull()
			.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
				p => p.Name.ShouldBe(MessageIdProperty),
				p => p.Value.ShouldBe("order-43"));
	}

	[Fact]
	public async Task Let_the_message_id_win_over_a_same_named_application_property()
	{
		var message = TransportMessage.FromString("body");
		message.Id = "order-44";
		message.Properties[MessageIdProperty] = "forged";

		_ = await Sender.SendAsync(message, CancellationToken.None);

		_published.ShouldHaveSingleItem().UserProperties.ShouldNotBeNull()
			.Where(p => p.Name == MessageIdProperty).ShouldHaveSingleItem().Value.ShouldBe("order-44",
				"two user properties of one name would leave the receiver's identity to whichever came last");
	}

	[Fact]
	public async Task Report_the_producers_id_and_keep_it_across_a_redelivery()
	{
		var first = await DeliverAndReceiveAsync("first", producerId: "order-42", duplicate: false);
		var redelivery = await DeliverAndReceiveAsync("redelivery", producerId: "order-42", duplicate: true);

		first.DeliveryId.ShouldBe("order-42");
		redelivery.DeliveryId.ShouldBe("order-42",
			"a QoS 1 redelivery carries the same user properties, so a consumer deduplicating on the "
			+ "received message's Id must see the same value both times");
		redelivery.DeliveryCount.ShouldBeNull("DUP says delivered before, not how often");
		first.DeliveryCount.ShouldBe(1);
	}

	[Fact]
	public async Task Report_the_id_the_sender_wrote()
	{
		var message = TransportMessage.FromString("body");
		message.Id = "order-45";
		_ = await Sender.SendAsync(message, CancellationToken.None);

		var received = await RaiseAndReceiveAsync(_published.ShouldHaveSingleItem(), "round-trip");

		received.DeliveryId.ShouldBe("order-45", "the sender and the receiver must agree on the property that carries the id");
	}

	/// <summary>
	/// SAFETY, and the hazard this change must not reopen: two deliveries of ONE producer message, both
	/// outstanding, settle independently. A settlement map keyed on the reported identity would let the
	/// second delivery replace the first's handle, so acknowledging the first would acknowledge the second.
	/// </summary>
	[Fact]
	public async Task Settle_two_outstanding_deliveries_of_one_producer_message_independently()
	{
		var first = await DeliverAndReceiveAsync("first", producerId: "order-42", duplicate: false);
		var second = await DeliverAndReceiveAsync("second", producerId: "order-42", duplicate: true);
		first.DeliveryId.ShouldBe(second.DeliveryId, "the condition under test: both deliveries report one identity");

		await Receiver.AcknowledgeAsync(first, CancellationToken.None);
		_acknowledged.ShouldBe(["first"], "acknowledging one delivery settled a different packet");

		// LIVENESS: the sibling's handle survived the first settlement.
		await Receiver.AcknowledgeAsync(second, CancellationToken.None);
		_acknowledged.ShouldBe(["first", "second"]);

		// And a handle is consumed exactly once.
		_ = await Should.ThrowAsync<TransportSettlementException>(
			() => Receiver.AcknowledgeAsync(first, CancellationToken.None));
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public async Task Fall_back_to_a_distinct_generated_id_when_the_producer_sent_none(string? producerId)
	{
		var first = await DeliverAndReceiveAsync("first", producerId, duplicate: false);
		var second = await DeliverAndReceiveAsync("second", producerId, duplicate: false);

		first.DeliveryId.ShouldNotBeNullOrWhiteSpace();
		second.DeliveryId.ShouldNotBeNullOrWhiteSpace();
		first.DeliveryId.ShouldNotBe(second.DeliveryId);

		await Receiver.AcknowledgeAsync(second, CancellationToken.None);
		_acknowledged.ShouldBe(["second"]);
	}

	private Task<TransportReceivedMessage> DeliverAndReceiveAsync(string tag, string? producerId, bool duplicate)
	{
		List<MqttUserProperty> userProperties = [];
		if (producerId is not null)
		{
			userProperties.Add(new MqttUserProperty(MessageIdProperty, producerId));
		}

		return RaiseAndReceiveAsync(
			new MqttApplicationMessage { Topic = "orders/events", Dup = duplicate, UserProperties = userProperties },
			tag);
	}

	/// <summary>
	/// Plays the broker: raises <paramref name="wire"/> on the client the receiver subscribed, and returns
	/// the message the receiver hands back. The acknowledge callback records <paramref name="tag"/>, so an
	/// arm sees which PACKET was settled rather than merely that a settlement happened.
	/// </summary>
	private async Task<TransportReceivedMessage> RaiseAndReceiveAsync(MqttApplicationMessage wire, string tag)
	{
		wire.UserProperties ??= [];
		wire.UserProperties.Add(new MqttUserProperty(Tag, tag));

		// Started first: receiving is what creates the client subscription the delivery is raised on.
		var receiving = Receiver.ReceiveAsync(1, CancellationToken.None);

		_client.ApplicationMessageReceivedAsync +=
			Raise.FreeForm<Func<MqttApplicationMessageReceivedEventArgs, Task>>.With(
				new MqttApplicationMessageReceivedEventArgs(
					"client-1",
					wire,
					new MqttPublishPacket { PacketIdentifier = 7 },
					(_, _) =>
					{
						_acknowledged.Add(tag);
						return Task.CompletedTask;
					}));

		var received = (await receiving.WaitAsync(Patience)).ShouldHaveSingleItem();
		received.Properties[Tag].ShouldBe(tag);
		return received;
	}
}
