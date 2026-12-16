// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>
/// A handler must be able to read what the transport knows about the delivery it is running for, through a
/// typed accessor rather than an untyped context item.
/// </summary>
/// <remarks>
/// <para>
/// Before this, broker properties reached a handler only under the <c>"transport.properties"</c>
/// <see cref="IMessageContext.Items"/> key, and a transport's native values — a Kafka partition and offset,
/// an Azure Service Bus sequence number — did not reach it at all. A handler that logs where a message came
/// from, or that keys on a broker sequence, had nothing supported to read.
/// </para>
/// <para>
/// These arms run the REAL inbound pump: <see cref="EnvelopeAdmissionFixture"/> starts
/// <c>TransportInboundPump</c> from the production registration over a fake receiver, and the assertions
/// read what the real handler was handed. Only the broker is faked; every line of context construction
/// under test is production code.
/// </para>
/// <para>
/// SAFETY AND LIVENESS. The presence arms alone are satisfied by a feature stamped onto every context,
/// which would make a plain in-process dispatch claim a transport delivered it. The absence arm is the
/// pair, and it is the one that fails if the feature is ever set anywhere but the pump.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport.Abstractions")]
public sealed class TransportDeliveryFeatureShould
{
	[Fact]
	public async Task ReportTheTransportNameAndBothIdentifiersToTheHandler()
	{
		await using var fixture = await EnvelopeAdmissionFixture.StartAsync();

		var message = EnvelopeAdmissionFixture.Message(
			new EnvelopeAdmissionFixture.AcceptedEvent("v"),
			deliveryId: "delivery-7",
			messageId: "message-7");

		var settlement = await fixture.DeliverAndDrainAsync(message);

		// Diagnostics first, so a failure to dispatch at all is not read as a feature failure.
		settlement.Kind.ShouldBe("ack");
		fixture.Observations.Handled.ShouldBe(1);

		var delivery = fixture.Observations.Delivery.ShouldNotBeNull();
		delivery.TransportName.ShouldBe("admission");
		delivery.DeliveryId.ShouldBe("delivery-7");
		delivery.MessageId.ShouldBe("message-7");
	}

	/// <summary>
	/// The two values a handler most often wants and could not previously reach: the transport's native
	/// coordinates, under the published key constants.
	/// </summary>
	[Fact]
	public async Task ReportTheTransportsNativeValuesUnderThePublishedKeys()
	{
		await using var fixture = await EnvelopeAdmissionFixture.StartAsync();

		var message = EnvelopeAdmissionFixture.Message(
			new EnvelopeAdmissionFixture.AcceptedEvent("v"),
			providerData: new Dictionary<string, object>(StringComparer.Ordinal)
			{
				[TransportOrderingMetadata.KafkaPartitionKey] = 3,
				[TransportOrderingMetadata.KafkaOffsetKey] = 4242L,
				[TransportOrderingMetadata.AzureServiceBusSequenceKey] = 99L,
			});

		_ = await fixture.DeliverAndDrainAsync(message);

		var delivery = fixture.Observations.Delivery.ShouldNotBeNull();

		delivery.TryGetProviderValue(TransportOrderingMetadata.KafkaPartitionKey, out var partition).ShouldBeTrue();
		partition.ShouldBe(3);

		delivery.TryGetProviderValue(TransportOrderingMetadata.KafkaOffsetKey, out var offset).ShouldBeTrue();
		offset.ShouldBe(4242L);

		delivery.TryGetProviderValue(TransportOrderingMetadata.AzureServiceBusSequenceKey, out var sequence).ShouldBeTrue();
		sequence.ShouldBe(99L);

		// Key names belong to the transport, so every lookup is miss-possible. A reader must get false
		// rather than an exception for a key this transport does not report.
		delivery.TryGetProviderValue("a.key.no.transport.reports", out var absent).ShouldBeFalse();
		absent.ShouldBeNull();
	}

	/// <summary>
	/// The headers the message arrived with are readable through the same typed surface.
	/// </summary>
	[Fact]
	public async Task ReportThePropertiesTheMessageArrivedWith()
	{
		await using var fixture = await EnvelopeAdmissionFixture.StartAsync();

		_ = await fixture.DeliverAndDrainAsync(
			EnvelopeAdmissionFixture.Message(new EnvelopeAdmissionFixture.AcceptedEvent("v")));

		var delivery = fixture.Observations.Delivery.ShouldNotBeNull();

		// The fixture's message factory sets this one property on every message it builds.
		delivery.TryGetProperty("DispatchEncryption", out var value).ShouldBeTrue();
		value.ShouldBe("identity-probe");

		delivery.TryGetProperty("not-a-header-on-this-message", out var absent).ShouldBeFalse();
		absent.ShouldBeNull();
	}

	/// <summary>
	/// <see langword="null"/> <c>MessageId</c> reaches the handler AS null, because that is a different fact
	/// from "the identity was unavailable here".
	/// </summary>
	/// <remarks>
	/// Null means the message has no identity that survives redelivery, so no deduplication can apply to it.
	/// A feature that substituted the delivery identifier would hand a handler a value that looks like a
	/// deduplication key and is not — the exact confusion the two members are named apart to prevent.
	/// </remarks>
	[Fact]
	public async Task ReportANullMessageIdAsNullRatherThanSubstitutingTheDeliveryIdentifier()
	{
		await using var fixture = await EnvelopeAdmissionFixture.StartAsync();

		var message = EnvelopeAdmissionFixture.Message(
			new EnvelopeAdmissionFixture.AcceptedEvent("v"),
			deliveryId: "delivery-only",
			noMessageId: true);

		_ = await fixture.DeliverAndDrainAsync(message);

		var delivery = fixture.Observations.Delivery.ShouldNotBeNull();
		delivery.DeliveryId.ShouldBe("delivery-only");
		delivery.MessageId.ShouldBeNull();
	}

	/// <summary>
	/// LIVENESS, and the arm that keeps the feature honest: a dispatch no transport delivered reads
	/// <see langword="null"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Absence stays absence. The pump is the only writer, so an in-process dispatch pays nothing for the
	/// feature and cannot be mistaken for a received message. Without this arm, a feature stamped onto every
	/// context satisfies every arm above while telling an in-process handler that a broker delivered its
	/// message.
	/// </para>
	/// <para>
	/// MUTANT: move the <c>SetTransportDeliveryFeature</c> call out of the pump's context builder and into
	/// <c>MessageContext</c>'s construction, or stamp a default feature in the accessor instead of returning
	/// null — every other arm here stays green and this one goes red.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task ReportNoDeliveryForADispatchNoTransportDelivered()
	{
		await using var fixture = await EnvelopeAdmissionFixture.StartAsync();

		var dispatcher = fixture.Services.GetRequiredService<IDispatcher>();
		_ = await dispatcher.DispatchAsync(
			new EnvelopeAdmissionFixture.AcceptedEvent("in-process"),
			CancellationToken.None);

		fixture.Observations.Handled.ShouldBe(1, "the handler must have run, or this arm asserts nothing");
		fixture.Observations.Delivery.ShouldBeNull();
	}
}
