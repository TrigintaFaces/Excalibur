// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using Confluent.Kafka;

using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// Regression coverage for the Kafka arm of 2hgehp. Before this fix, <c>KafkaMessageBus</c> accepted
/// an <c>ICloudEventEncoder</c>, null-checked it, and logged that it had "resolved" the mapper for the
/// publish path -- then never called any of its methods, so the native envelope shipped regardless of
/// configuration. This proves the mapper is now actually INVOKED: only <see cref="IProducer{TKey,TValue}"/>
/// is faked, the mapper/bridge/envelope-converter are the real production types.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class KafkaMessageBusShould : UnitTestBase
{
	[Fact]
	public async Task PublishEvent_WhenCloudEventsConfigured_EmitsCloudEventOnDefaultSend()
	{
		var producer = A.Fake<IProducer<string, byte[]>>();
		var serializer = A.Fake<IPayloadSerializer>();
		var options = new KafkaOptions { Topic = "dispatch-topic" };

		// Binary mode is what 2hgehp's AC literally asks to assert (specversion/type/source/id as
		// wire headers/attributes). Kafka's structured mode carries only a content-type header plus
		// the whole CloudEvent as the JSON body -- it does not duplicate ce_* headers there.
		var cloudEventOptions = Microsoft.Extensions.Options.Options.Create(
			new CloudEventOptions { DefaultMode = CloudEventMode.Binary });
		var mapper = new KafkaCloudEventAdapter(
			cloudEventOptions,
			TestCloudEventSerializers.Reflection,
			new KafkaCloudEventOptions(),
			NullLogger<KafkaCloudEventAdapter>.Instance);
		var bridge = new EnvelopeCloudEventBridge(
			new CloudEventEnvelopeConverter(cloudEventOptions.Value),
			[new CloudEventEncoderAdapter<Message<string, string>>(mapper)]);

		Message<string, byte[]>? captured = null;
		_ = A.CallTo(() => producer.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._))
			.Invokes((string _, Message<string, byte[]> m, CancellationToken _) => captured = m)
			.Returns(Task.FromResult(new DeliveryResult<string, byte[]>()));

		await using var bus = new KafkaMessageBus(
			producer,
			serializer,
			Microsoft.Extensions.Options.Options.Create(options),
			NullLogger<KafkaMessageBus>.Instance,
			mapper,
			cloudEventOptions: null,
			cloudEventBridge: bridge,
			topicMappings: new Dictionary<Type, string> { [typeof(TestCloudEventBusEvent)] = "mapped-cloud-events" });

		var evt = new TestCloudEventBusEvent();
		var context = FakeMessageContexts.Create();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		A.CallTo(() => context.MessageId).Returns(Guid.NewGuid().ToString());

		await bus.PublishAsync(evt, context, CancellationToken.None);

		// The serializer is never consulted on the CloudEvents path -- the mapper owns encoding.
		A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).MustNotHaveHappened();
		A.CallTo(() => producer.ProduceAsync("mapped-cloud-events", A<Message<string, byte[]>>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();

		_ = captured.ShouldNotBeNull();
		// Kafka's CloudEvents binding prefixes headers with "ce_" (underscore) -- a Kafka header key
		// cannot carry the HTTP-style "ce-" hyphen -- unlike AWS/RabbitMQ's "ce-" attributes.
		var headerNames = captured!.Headers!.Select(h => h.Key).ToArray();
		headerNames.ShouldContain("ce_type");
		headerNames.ShouldContain("ce_id");
		headerNames.ShouldContain("ce_specversion");
	}

	private static async Task<Message<string, byte[]>> PublishPlainAsync(KafkaOptions options, string? messageId)
	{
		var producer = A.Fake<IProducer<string, byte[]>>();
		var serializer = A.Fake<IPayloadSerializer>();
		A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns([1, 2, 3]);
		Message<string, byte[]>? captured = null;
		_ = A.CallTo(() => producer.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._))
			.Invokes((string _, Message<string, byte[]> m, CancellationToken _) => captured = m)
			.Returns(Task.FromResult(new DeliveryResult<string, byte[]>()));

		await using var bus = new KafkaMessageBus(producer, serializer, Microsoft.Extensions.Options.Options.Create(options),
			NullLogger<KafkaMessageBus>.Instance);
		var context = FakeMessageContexts.Create();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		A.CallTo(() => context.MessageId).Returns(messageId);

		await bus.PublishAsync(new TestCloudEventBusEvent(), context, CancellationToken.None);
		return captured.ShouldNotBeNull();
	}

	private static string? Header(Message<string, byte[]> message, string key) =>
		message.Headers.TryGetLastBytes(key, out var bytes) ? System.Text.Encoding.UTF8.GetString(bytes) : null;

	/// <summary>
	/// Without any CloudEvents registration, a publish is a conformant binary-mode CloudEvent under the Kafka
	/// binding, so another system can type and deduplicate it.
	/// </summary>
	[Fact]
	public async Task PublishEvent_ByDefault_CarriesKafkaBindingCloudEventAttributes()
	{
		var message = await PublishPlainAsync(new KafkaOptions { Topic = "orders" }, "msg-42");

		Header(message, "ce_specversion").ShouldBe("1.0");
		Header(message, "ce_id").ShouldBe("msg-42");
		Header(message, "ce_type").ShouldBe("tests.KafkaMessageBusShould.TestCloudEventBusEvent");
		Header(message, "ce_source").ShouldNotBeNullOrWhiteSpace();
		Header(message, "ce_time").ShouldNotBeNullOrWhiteSpace();
		message.Value.ShouldBe(new byte[] { 1, 2, 3 });

		var received = new TransportReceivedMessage
		{
			DeliveryId = "r",
			Body = message.Value,
			Properties = message.Headers.ToDictionary(h => h.Key, h => (object)System.Text.Encoding.UTF8.GetString(h.GetValueBytes())),
		};
		var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Kafka).TryDecodeAsync(received, CancellationToken.None);
		decoded.ShouldNotBeNull().Id.ShouldBe("msg-42");
	}

	[Fact]
	public async Task PublishEvent_ByDefault_GeneratesAnIdWhenTheContextHasNone()
	{
		var message = await PublishPlainAsync(new KafkaOptions { Topic = "orders" }, messageId: null);

		Header(message, "ce_id").ShouldNotBeNullOrWhiteSpace();
		Header(message, "ce_id").ShouldBe(Header(message, "message-id"), "one id names the message: the CloudEvent id and the receiver's message id are minted once");
	}

	/// <summary>
	/// The opt-out publishes the plain record: no CloudEvents attributes at all.
	/// </summary>
	[Fact]
	public async Task PublishEvent_WhenCloudEventAttributesDisabled_CarriesNoCloudEventAttributes()
	{
		var message = await PublishPlainAsync(new KafkaOptions { Topic = "orders", PublishCloudEventAttributes = false }, "msg-42");

		message.Headers.Select(h => h.Key).ShouldNotContain(k => k.StartsWith("ce_", StringComparison.Ordinal));
	}

	[MessageName("tests.KafkaMessageBusShould.TestCloudEventBusEvent")]
	private sealed class TestCloudEventBusEvent : IDispatchEvent
	{
	}
}
