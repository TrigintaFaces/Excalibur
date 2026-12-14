// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using CloudNative.CloudEvents;

using DotPulsar;
using DotPulsar.Abstractions;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Testing.Transport;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Tests.CloudEvents;

/// <summary>
/// Runs the CloudEvents transport conformance suite against the Pulsar transport.
/// </summary>
/// <remarks>
/// <para>
/// <b>This transport speaks both modes.</b> Its message bus publishes a binary-mode CloudEvent by default
/// (<c>ce-</c> properties), its sender applies the shared encoding decorator, which publishes structured
/// JSON, and its registration decodes both. The binary arm encodes through the real message bus, so what the
/// bus writes is what the registered receiver is shown.
/// </para>
/// <para>
/// <b>This transport has no bespoke adapter.</b> Where SQS and Kafka each own an encoder, Pulsar carries
/// the shared one, so the encoding seam here drives that decorator over a substituted sender and captures
/// what it produced. All of it is public surface — the decorator type is internal, the extension that
/// applies it is not.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class PulsarCloudEventConformanceTests : CloudEventTransportConformanceTests
{
	private const string TransportName = "pulsar-conformance";

	private readonly List<IMessage<byte[]>> _inbound = [];

	/// <inheritdoc />
	protected override IReadOnlyCollection<CloudEventMode> SupportedModes => [CloudEventMode.Binary, CloudEventMode.Structured];

	/// <inheritdoc />
	protected override Task<ITransportReceiver> CreateReceiverAsync()
	{
		var consumer = A.Fake<IConsumer<byte[]>>();

		_ = A.CallTo(() => consumer.Receive(A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				if (_inbound.Count == 0)
				{
					// The receiver drains until nothing is ready; cancellation is how it learns that.
					throw new OperationCanceledException();
				}

				var next = _inbound[0];
				_inbound.RemoveAt(0);
				return new ValueTask<IMessage<byte[]>>(next);
			});

		var client = A.Fake<IPulsarClient>();
		_ = A.CallTo(() => client.CreateConsumer(A<ConsumerOptions<byte[]>>._)).Returns(consumer);

		var services = new ServiceCollection();

		// The conformance kit exercises a transport's own UseCloudEvents entry point, which cannot
		// choose a consumer's serialization strategy on their behalf. Registering it here is what a
		// host does by calling AddCloudEvents; without it the transport's fail-fast guard fires.
		services.AddSingleton(TestCloudEventSerializers.Reflection);
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton(TransportName, client);
		_ = services.AddPulsarTransport(TransportName, _ => { });

		var provider = services.BuildServiceProvider();

		return Task.FromResult(provider.GetRequiredKeyedService<ITransportReceiver>(TransportName));
	}

	/// <inheritdoc />
	protected override Task SeedMessagesAsync(
		ITransportReceiver receiver, IReadOnlyList<TransportReceivedMessage> messages)
	{
		_inbound.Clear();

		foreach (var message in messages)
		{
			var properties = message.Properties.ToDictionary(
				static pair => pair.Key,
				static pair => pair.Value?.ToString() ?? string.Empty,
				StringComparer.Ordinal);

			// This transport puts the media type on the wire as an ordinary property, which is where its
			// own receiver looks for it. Mirroring that here is what makes the fixture faithful.
			if (message.ContentType is not null)
			{
				properties["content-type"] = message.ContentType;
			}

			var body = message.Body.ToArray();

			var pulsarMessage = A.Fake<IMessage<byte[]>>();
			_ = A.CallTo(() => pulsarMessage.Properties).Returns(properties);
			_ = A.CallTo(() => pulsarMessage.Value()).Returns(body);

			_inbound.Add(pulsarMessage);
		}

		return Task.CompletedTask;
	}

	/// <inheritdoc />
	protected override async Task<TransportReceivedMessage> EncodeAsync(
		CloudEvent cloudEvent, CloudEventMode mode)
	{
		if (mode == CloudEventMode.Binary)
		{
			return await EncodeThroughMessageBusAsync(cloudEvent);
		}

		TransportMessage? captured = null;

		var inner = A.Fake<ITransportSender>();
		_ = A.CallTo(() => inner.SendAsync(A<TransportMessage>._, A<CancellationToken>._))
			.Invokes((TransportMessage sent, CancellationToken _) => captured = sent)
			.Returns(Task.FromResult(SendResult.Success("pulsar-conformance-1")));

		var encoding = inner.WithCloudEventEncoding();

		var outbound = new TransportMessage
		{
			Body = Payload,
			Properties = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["cloudevent"] = cloudEvent,
			},
		};

		_ = await encoding.SendAsync(outbound, CancellationToken.None);

		var wire = captured ?? outbound;

		return new TransportReceivedMessage
		{
			DeliveryId = "pulsar-wire-1",
			Body = wire.Body,
			// Structured mode is identified by its MEDIA TYPE, and this transport carries that on the
			// message envelope rather than among the properties. Dropping it here produced a false RED
			// that read exactly like a decode failure.
			ContentType = wire.ContentType,
			EnqueuedAt = DateTimeOffset.UtcNow,
			Properties = wire.Properties
				.Where(static pair => pair.Value is not CloudEvent)
				.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
		};
	}

	/// <summary>
	/// LIVENESS. Binary-mode round trip from Pulsar's message bus to its registered receiver.
	/// </summary>
	[Fact]
	public Task Round_trip_a_binary_mode_event() =>
		VerifyBinaryModeRoundTripsThroughItsOwnReceiver();

	/// <summary>
	/// LIVENESS. Structured-mode round trip through Pulsar's own send and receive paths.
	/// </summary>
	[Fact]
	public Task Round_trip_a_structured_mode_event() =>
		VerifyStructuredModeRoundTripsThroughItsOwnReceiver();

	/// <summary>
	/// SAFETY. Ordinary Pulsar traffic is not reported as a CloudEvent.
	/// </summary>
	[Fact]
	public Task Leave_ordinary_traffic_alone() =>
		VerifyOrdinaryTrafficIsNotReportedAsCloudEvent();

	// The default envelope: the message bus publishes the event's payload with its id and type taken from the
	// context, which is how a dispatched message reaches it.
	private async Task<TransportReceivedMessage> EncodeThroughMessageBusAsync(CloudEvent cloudEvent)
	{
		MessageMetadata? metadata = null;
		byte[]? body = null;
		var producer = A.Fake<IProducer<byte[]>>();
		_ = A.CallTo(() => producer.Send(A<MessageMetadata>._, A<byte[]>._, A<CancellationToken>._))
			.Invokes((MessageMetadata m, byte[] b, CancellationToken _) =>
			{
				metadata = m;
				body = b;
			})
			.Returns(new ValueTask<MessageId>(MessageId.Earliest));
		var serializer = A.Fake<Excalibur.Dispatch.Serialization.IPayloadSerializer>();
		_ = A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns(Payload.ToArray());
		await using var bus = new Excalibur.Dispatch.Transport.Pulsar.PulsarMessageBus(
			producer,
			serializer,
			cloudEvent.Source!.ToString(),
			Microsoft.Extensions.Logging.Abstractions.NullLogger<Excalibur.Dispatch.Transport.Pulsar.PulsarMessageBus>.Instance);

		var context = new Excalibur.Dispatch.Messaging.MessageContext { MessageId = cloudEvent.Id };
		context.SetMessageType(cloudEvent.Type);
		_ = await bus.PublishAsync(A.Fake<IDispatchEvent>(), context, CancellationToken.None);

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (var key in new[] { "ce-specversion", "ce-id", "ce-type", "ce-source", "ce-time", "content-type", "message-type", "message-id" })
		{
			if (metadata![key] is { } value)
			{
				properties[key] = value;
			}
		}

		return new TransportReceivedMessage
		{
			DeliveryId = "pulsar-wire-binary",
			Body = body,
			EnqueuedAt = DateTimeOffset.UtcNow,
			Properties = properties,
		};
	}
}
