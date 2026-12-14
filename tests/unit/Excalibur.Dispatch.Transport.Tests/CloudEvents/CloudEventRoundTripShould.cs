// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.SQS;
using Amazon.SQS.Model;

using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Aws;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport.Decorators;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.CloudEvents;

/// <summary>
/// Binds the whole inbound round trip for a transport: what its adapter EMITS, the receiver a consumer
/// RESOLVES decodes back into a CloudEvent.
/// </summary>
/// <remarks>
/// <para>
/// <b>Neither half is named by this file, and that is the point.</b> The attribute spellings come from the
/// message the real adapter produced, and the decoding binding comes from the transport's own
/// registration - not from a literal here. An earlier version of this file supplied the binding itself and
/// was therefore GREEN against the exact defect it was written to lock: reverting the registration to the
/// one that shipped the encode-without-decode fault left it passing, because the file was never asking the
/// registration anything.
/// </para>
/// <para>
/// <b>Why resolving the receiver is not enough on its own.</b> The sibling resolution arms assert that the
/// registration wrapped the receiver in the decoding decorator. That type was already present before the
/// fix - only the binding ARGUMENT changed - so a type assertion is green on both sides of the defect and
/// cannot discriminate it. The decoded event is the property that can.
/// </para>
/// <para>
/// <b>No infrastructure.</b> The vendor client is faked and hands back exactly the attributes the adapter
/// wrote, so the transport's own receive path maps them and the registered decoder reads them. Nothing
/// here connects to a broker.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class CloudEventRoundTripShould
{
    private const string TransportName = "roundtrip";

    /// <summary>
    /// LIVENESS. What the SQS adapter emits, the receiver SQS registers decodes back into the event.
    /// </summary>
    [Fact]
    public async Task Decode_what_the_Sqs_adapter_emits()
    {
        var adapter = new AwsSqsCloudEventAdapter(
            Microsoft.Extensions.Options.Options.Create(EventOptions()),
            TestCloudEventSerializers.Reflection,
            NullLogger<AwsSqsCloudEventAdapter>.Instance);

        var emitted = await adapter.ToTransportMessageAsync(
            Event(), CloudEventMode.Binary, CancellationToken.None);

        var services = new ServiceCollection();
        _ = services.AddLogging();

        // Registered BEFORE the transport, which uses TryAddKeyedSingleton for its client - so this fake
        // wins and every other part of the registration stays exactly as a consumer gets it.
        _ = services.AddKeyedSingleton(TransportName, SqsClientReturning(emitted));
        _ = services.AddAwsSqsTransport(TransportName, _ => { });

        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);

        var received = await receiver.ReceiveAsync(1, CancellationToken.None);

        var providerData = received.ShouldHaveSingleItem().ProviderData;

        providerData.ShouldContainKey(
            CloudEventDecodingTransportReceiver.CloudEventProviderDataKey,
            "SQS publishes these attribute names and the receiver its own registration builds could "
            + "not read them back, so a CloudEvent this framework emitted arrives at a consumer of "
            + "this framework as ordinary traffic - indistinguishable from a message that never "
            + $"carried CloudEvents markers. Names actually emitted: {Names(emitted)}");

        // PRESENCE IS A WEAKER CLAIM THAN THE CAPABILITY. A decoder that attached an empty or wrong
        // event satisfies the key check above completely. The attributes are what a consumer actually
        // reads off the decoded event, so the round trip is only closed once the values that went out
        // are the values that come back - which is the property the requirement states, and the one a
        // per-attribute spelling bug (the defect class this whole seam guards) would break while
        // leaving the key in place.
        var decoded = providerData[CloudEventDecodingTransportReceiver.CloudEventProviderDataKey]
            .ShouldBeOfType<CloudEvent>();

        var sent = Event();
        decoded.Id.ShouldBe(sent.Id, "the decoded event's id is not the one the adapter emitted");
        decoded.Type.ShouldBe(sent.Type, "the decoded event's type is not the one the adapter emitted");
        decoded.Source.ShouldBe(sent.Source, "the decoded event's source is not the one the adapter emitted");
    }

    /// <summary>
    /// LIVENESS, for lineage. A message's cause and correlation, written onto the event the way the envelope
    /// converter writes them, come back off the event the registered receiver decodes, and the converter
    /// restores them. This is the whole live receive path: adapter out, registered decoder in.
    /// </summary>
    /// <remarks>
    /// Without this a transport can carry the event's id, type and source faithfully and still deliver every
    /// message as a root: the causal chain ends at the broker and nothing reports it.
    /// </remarks>
    [Theory]
    [InlineData(CloudEventMode.Binary)]
    [InlineData(CloudEventMode.Structured)]
    public async Task Carry_the_cause_and_correlation_of_a_message_across_Sqs(CloudEventMode mode)
    {
        var options = EventOptions();
        var converter = new CloudEventEnvelopeConverter(options);
        var outbound = await converter.FromEnvelopeAsync(
            new MessageEnvelope
            {
                MessageId = "message-1",
                CorrelationId = "correlation-1",
                CausationId = "parent-message-0",
                MessageType = "orders.created",
                Body = "payload",
                ContentType = "text/plain",
            },
            CancellationToken.None);

        var adapter = new AwsSqsCloudEventAdapter(
            Microsoft.Extensions.Options.Options.Create(options),
            TestCloudEventSerializers.Reflection,
            NullLogger<AwsSqsCloudEventAdapter>.Instance);
        var emitted = await adapter.ToTransportMessageAsync(outbound, mode, CancellationToken.None);

        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddKeyedSingleton(TransportName, SqsClientReturning(emitted));
        _ = services.AddAwsSqsTransport(TransportName, _ => { });

        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        var received = await receiver.ReceiveAsync(1, CancellationToken.None);

        var decoded = received.ShouldHaveSingleItem()
            .ProviderData[CloudEventDecodingTransportReceiver.CloudEventProviderDataKey]
            .ShouldBeOfType<CloudEvent>();
        var restored = await converter.ToEnvelopeAsync(decoded, CancellationToken.None);

        restored.CorrelationId.ShouldBe("correlation-1", $"names actually emitted: {Names(emitted)}");
        restored.CausationId.ShouldBe("parent-message-0", $"names actually emitted: {Names(emitted)}");
    }

    /// <summary>
    /// SAFETY. A message carrying none of the adapter's attributes is not reported as a CloudEvent.
    /// </summary>
    /// <remarks>
    /// The pair to the arm above, and not a formality: a decoder that attached an event to every inbound
    /// message would satisfy the liveness arm completely while telling a consumer nothing.
    /// </remarks>
    [Fact]
    public async Task Attach_no_event_to_a_message_that_carries_none()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddKeyedSingleton(TransportName, SqsClientReturning(new SendMessageRequest
        {
            MessageBody = "ordinary traffic",
            MessageAttributes = [],
        }));
        _ = services.AddAwsSqsTransport(TransportName, _ => { });

        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);

        var received = await receiver.ReceiveAsync(1, CancellationToken.None);

        received.ShouldHaveSingleItem().ProviderData.ShouldNotContainKey(
            CloudEventDecodingTransportReceiver.CloudEventProviderDataKey,
            "a plain message must stay plain - reporting an event here would make the liveness arm above "
            + "pass for a decoder that never read anything");

        // Nor as a malformed one: a decoder that read every plain message as a broken CloudEvent attaches
        // no event either, and the pump would dead-letter ordinary traffic.
        received[0].ProviderData.ShouldNotContainKey(CloudEventDecodingTransportReceiver.CloudEventErrorProviderDataKey);
    }

    /// <summary>
    /// LIVENESS, for lineage, on the PUBLISH half only. What the Event Hubs adapter emits, in both content
    /// modes, the shared AMQP 1.0 decoder reads back, and the converter restores the cause and correlation.
    /// </summary>
    /// <remarks>
    /// <b>This is weaker than the SQS arm above, and deliberately says so.</b> Event Hubs registers no
    /// receiver, so there is no registration to ask for the binding: the binding is named here, and the
    /// event-to-received-message mapping is this test's own (body, content type, application properties -
    /// the same three things the Service Bus receiver copies). It proves the wire format is one the shared
    /// decoder reads; it does not prove a receive path, because there is none.
    /// </remarks>
    [Theory]
    [InlineData(CloudEventMode.Binary)]
    [InlineData(CloudEventMode.Structured)]
    public async Task Emit_from_Event_Hubs_an_event_the_AMQP_decoder_reads_with_its_cause_and_correlation(CloudEventMode mode)
    {
        var options = EventOptions();
        var converter = new CloudEventEnvelopeConverter(options);
        var outbound = await converter.FromEnvelopeAsync(
            new MessageEnvelope
            {
                MessageId = "message-1",
                CorrelationId = "correlation-1",
                CausationId = "parent-message-0",
                MessageType = "orders.created",
                Body = "payload",
                ContentType = "text/plain",
            },
            CancellationToken.None);

        var adapter = new AzureEventHubsCloudEventAdapter(
            Microsoft.Extensions.Options.Options.Create(options),
            TestCloudEventSerializers.Reflection);
        var emitted = await adapter.ToTransportMessageAsync(outbound, mode, CancellationToken.None);

        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Amqp10)
            .TryDecodeAsync(AsReceived(emitted), CancellationToken.None);

        var names = string.Join(", ", emitted.Properties.Keys);
        var restored = await converter.ToEnvelopeAsync(
            decoded.ShouldNotBeNull($"the decoder saw no CloudEvent; names actually emitted: {names}"),
            CancellationToken.None);

        restored.MessageType.ShouldBe("orders.created", $"names actually emitted: {names}");
        restored.CorrelationId.ShouldBe("correlation-1", $"names actually emitted: {names}");
        restored.CausationId.ShouldBe("parent-message-0", $"names actually emitted: {names}");
    }

    /// <summary>
    /// SAFETY. A plain Event Hubs event is not reported as a CloudEvent by the same decoder.
    /// </summary>
    [Fact]
    public async Task Read_no_event_out_of_a_plain_Event_Hubs_event()
    {
        var plain = new EventData(BinaryData.FromString("ordinary traffic")) { ContentType = "text/plain" };
        plain.Properties["message-type"] = "orders.created";

        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Amqp10)
            .TryDecodeAsync(AsReceived(plain), CancellationToken.None);

        decoded.ShouldBeNull();
    }

    /// <summary>
    /// SAFETY. Event Hubs is publish-only: its registration contributes no receiver, and an inbound pump
    /// pointed at it refuses to start and says why, instead of starting and receiving nothing.
    /// </summary>
    [Fact]
    public async Task Refuse_to_start_an_inbound_pump_over_Event_Hubs_which_registers_no_receiver()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddAzureEventHubsTransport(TransportName, hub => hub
            .ConnectionString("Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v")
            .EventHubName("orders-hub"));
        _ = services.AddTransportInboundPump(TransportName);

        await using var provider = services.BuildServiceProvider();

        provider.GetKeyedService<ITransportReceiver>(TransportName).ShouldBeNull();
        provider.GetKeyedService<ITransportSubscriber>(TransportName).ShouldBeNull();

        var pump = provider.GetServices<IHostedService>().OfType<TransportInboundPump>().ShouldHaveSingleItem();
        var refusal = await Should.ThrowAsync<InvalidOperationException>(
            () => pump.StartAsync(CancellationToken.None));
        refusal.Message.ShouldContain("no ITransportReceiver");
    }

    /// <summary>
    /// LIVENESS, through the registration. With CloudEvents registered for Event Hubs, the message bus the
    /// Event Hubs registration builds publishes the full CloudEvent the adapter encodes, in the configured
    /// content mode, and the shared AMQP 1.0 decoder reads the message's type and lineage back.
    /// </summary>
    /// <remarks>
    /// The arm above hands the adapter an event directly; this one asks the REGISTRATION for the bus, so it
    /// fails when the registration builds a bus that never receives the encoder. Its partner is
    /// <c>DefaultCloudEventEnvelopeShould.Publish_an_Event_Hubs_event_that_decodes_under_the_AMQP_binding</c>:
    /// with no CloudEvents registration the bus publishes the default binary envelope.
    /// </remarks>
    [Theory]
    [InlineData(CloudEventMode.Binary)]
    [InlineData(CloudEventMode.Structured)]
    public async Task Publish_the_registered_CloudEvent_encoding_through_the_bus_Event_Hubs_registers(CloudEventMode mode)
    {
        var sent = new List<EventData>();
        var producer = A.Fake<IEventHubProducer>();
        _ = A.CallTo(() => producer.CreateBatchAsync(A<CancellationToken>._))
            .Returns(EventHubsModelFactory.EventDataBatch(1024 * 1024, sent));
        _ = A.CallTo(() => producer.SendAsync(A<EventDataBatch>._, A<CancellationToken>._)).Returns(Task.CompletedTask);

        var serializer = A.Fake<IPayloadSerializer>();
        _ = A.CallTo(() => serializer.SerializeObject(A<object>._, A<Type>._)).Returns("{}"u8.ToArray());

        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddSingleton(serializer);
        _ = services.AddSingleton(TestCloudEventSerializers.Reflection);
        _ = services.AddKeyedSingleton(TransportName, producer);
        _ = services.AddCloudEventsForEventHubs(configureGeneral: o =>
        {
            o.DefaultSource = new Uri("https://test.excalibur.io");
            o.DefaultMode = mode;
        });
        _ = services.AddAzureEventHubsTransport(TransportName, hub => hub
            .ConnectionString("Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v")
            .EventHubName("orders-hub"));

        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredKeyedService<AzureEventHubMessageBus>(TransportName);

        await bus.PublishAsync(
            new Placed(),
            new MessageContext { MessageId = "message-1", CorrelationId = "correlation-1", CausationId = "parent-message-0" },
            CancellationToken.None);

        var emitted = sent.ShouldHaveSingleItem();
        emitted.ContentType.StartsWith("application/cloudevents", StringComparison.Ordinal).ShouldBe(
            mode == CloudEventMode.Structured,
            "the content type is the structured media type in structured mode only; in binary mode it is the data's own");

        var decoded = await new TransportReceivedMessageCloudEventDecoder(CloudEventBinding.Amqp10)
            .TryDecodeAsync(AsReceived(emitted), CancellationToken.None);
        var restored = await provider.GetRequiredService<ICloudEventEnvelopeConverter>()
            .ToEnvelopeAsync(decoded.ShouldNotBeNull(), CancellationToken.None);

        // The default envelope carries neither as a CloudEvent attribute, so these two are what tell the
        // registered encoding from the default one in binary mode, where the content type cannot.
        restored.MessageType.ShouldBe(PlacedName);
        restored.CorrelationId.ShouldBe("correlation-1");
        restored.CausationId.ShouldBe(
            "parent-message-0",
            "CloudEvents is registered for Event Hubs and the registered bus still published its default envelope");
    }

    private const string PlacedName = "tests.roundtrip.placed";

    [MessageName(PlacedName)]
    private sealed class Placed : IDispatchEvent;

    private static TransportReceivedMessage AsReceived(EventData emitted) =>
        new()
        {
            DeliveryId = emitted.MessageId ?? "m-1",
            Body = emitted.EventBody.ToMemory(),
            ContentType = emitted.ContentType,
            Properties = emitted.Properties.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
        };

    /// <summary>
    /// A client whose receive call hands back one message carrying exactly what the adapter wrote.
    /// </summary>
    private static IAmazonSQS SqsClientReturning(SendMessageRequest emitted)
    {
        var client = A.Fake<IAmazonSQS>();

        _ = A.CallTo(() => client.ReceiveMessageAsync(
                A<ReceiveMessageRequest>._, A<CancellationToken>._))
            .Returns(new ReceiveMessageResponse
            {
                Messages =
                [
                    new Message
                    {
                        MessageId = "m-1",
                        ReceiptHandle = "r-1",
                        Body = emitted.MessageBody,
                        MessageAttributes = emitted.MessageAttributes,
                    },
                ],
            });

        return client;
    }

    private static string Names(SendMessageRequest emitted) =>
        string.Join(", ", emitted.MessageAttributes.Keys);

    private static CloudEventOptions EventOptions() =>
        new() { DefaultSource = new Uri("https://test.excalibur.io") };

    private static CloudEvent Event() =>
        new(CloudEventsSpecVersion.V1_0)
        {
            Id = "evt-1",
            Type = "order.placed",
            Source = new Uri("https://source.excalibur.io"),
            Data = "payload",
            DataContentType = "text/plain",
        };
}
