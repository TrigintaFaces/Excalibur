// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.CloudEvents;

/// <summary>
/// On the CloudEvents path the protector replaces only the event's data: the data is protected, the content type
/// says so, the marker travels as the <c>dispatchencryption</c> extension attribute, and every other attribute is
/// left readable. Without a protector the bridge's own conversion is used unchanged.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class CloudEventPayloadProtectionShould
{
	[Fact]
	public async Task Protect_only_the_data_and_record_the_marker_as_an_extension_attribute()
	{
		var (bridge, encoder, sent) = Fakes();
		var context = Context(new ServiceCollection().AddSingleton<ITransportPayloadProtector>(new Reversing()).BuildServiceProvider());

		_ = await CloudEventPayloadProtection.ToTransportAsync(bridge, encoder, Envelope(), context, CancellationToken.None);

		var cloudEvent = sent.ShouldHaveSingleItem();
		((byte[])cloudEvent.Data!).ShouldBe("}1{"u8.ToArray());
		cloudEvent.DataContentType.ShouldBe("application/octet-stream");
		cloudEvent["dispatchencryption"].ShouldBe("rev");
		cloudEvent.Type.ShouldBe("tests.order", "every other attribute stays readable");
		cloudEvent.Id.ShouldBe("ce-1");
	}

	[Fact]
	public async Task Use_the_bridges_own_conversion_when_no_protector_is_registered()
	{
		var (bridge, encoder, sent) = Fakes();
		var context = Context(new ServiceCollection().BuildServiceProvider());

		var result = await CloudEventPayloadProtection.ToTransportAsync(bridge, encoder, Envelope(), context, CancellationToken.None);

		result.ShouldBe("bridged");
		sent.ShouldBeEmpty();
	}

	private static MessageContext Context(IServiceProvider services) => new() { RequestServices = services };

	private static MessageEnvelope Envelope() => new(A.Fake<IDispatchMessage>());

	private static (IEnvelopeCloudEventBridge Bridge, ICloudEventEncoder<string> Encoder, List<CloudEvent> Sent) Fakes()
	{
		var bridge = A.Fake<IEnvelopeCloudEventBridge>();
		_ = A.CallTo(() => bridge.ToTransportAsync<CloudEvent>(A<MessageEnvelope>._, A<CloudEventMode>._, A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult(new CloudEvent
			{
				Id = "ce-1",
				Type = "tests.order",
				Source = new Uri("urn:test"),
				DataContentType = "application/json",
				Data = "{1}"u8.ToArray(),
			}));
		_ = A.CallTo(() => bridge.ToTransportAsync<string>(A<MessageEnvelope>._, A<CloudEventMode>._, A<CancellationToken>._))
			.Returns(Task.FromResult("bridged"));

		var sent = new List<CloudEvent>();
		var encoder = A.Fake<ICloudEventEncoder<string>>();
		_ = A.CallTo(() => encoder.Options).Returns(new CloudEventOptions());
		_ = A.CallTo(() => encoder.ToTransportMessageAsync(A<CloudEvent>._, A<CloudEventMode>._, A<CancellationToken>._))
			.ReturnsLazily((CloudEvent e, CloudEventMode _, CancellationToken _) =>
			{
				sent.Add(e);
				return Task.FromResult("encoded");
			});
		return (bridge, encoder, sent);
	}

	private sealed class Reversing : ITransportPayloadProtector
	{
		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(payload.ToArray().Reverse().ToArray(), "rev"));

		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(payload.ToArray().Reverse().ToArray(), "rev"));

		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken) =>
			ValueTask.FromResult<ReadOnlyMemory<byte>>(payload.ToArray().Reverse().ToArray());
	}
}
