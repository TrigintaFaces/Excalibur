// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Decorators;

/// <summary>
/// A transport sender or receiver used directly, outside a message bus, applies the registered protector: a direct
/// send protects the body and records the marker, a direct receive restores it and records that it did, so the
/// inbound pump does not restore it twice. A protector that refuses stops the send.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class PayloadProtectingTransportShould
{
	[Fact]
	public async Task Protect_a_direct_send_and_record_the_marker()
	{
		var (sender, sent) = Sender();
		var services = Services(new Reversing());
		var protecting = new PayloadProtectingTransportSender(sender, services);
		var message = new TransportMessage { Body = "abc"u8.ToArray(), MessageType = "tests.secret" };

		_ = await protecting.SendAsync(message, CancellationToken.None);

		var delivered = sent.ShouldHaveSingleItem();
		delivered.Body.ToArray().ShouldBe("cba"u8.ToArray());
		delivered.Properties["DispatchEncryption"].ShouldBe("rev");
	}

	[Fact]
	public async Task Send_unchanged_when_no_protector_is_registered()
	{
		var (sender, sent) = Sender();
		var protecting = new PayloadProtectingTransportSender(sender, new ServiceCollection().BuildServiceProvider());

		_ = await protecting.SendAsync(new TransportMessage { Body = "abc"u8.ToArray() }, CancellationToken.None);

		sent.ShouldHaveSingleItem().Body.ToArray().ShouldBe("abc"u8.ToArray());
	}

	[Fact]
	public async Task Not_send_when_the_protector_refuses()
	{
		var (sender, sent) = Sender();
		var refusing = A.Fake<ITransportPayloadProtector>();
		_ = A.CallTo(() => refusing.ProtectSendAsync(A<ReadOnlyMemory<byte>>._, A<string?>._, A<CancellationToken>._))
			.ThrowsAsync(new InvalidOperationException("must be encrypted and cannot be"));
		var protecting = new PayloadProtectingTransportSender(sender, Services(refusing));

		_ = await Should.ThrowAsync<InvalidOperationException>(() =>
			protecting.SendAsync(new TransportMessage { Body = "abc"u8.ToArray() }, CancellationToken.None));

		sent.ShouldBeEmpty("a body that must be protected and cannot be is not sent");
	}

	[Fact]
	public async Task Restore_a_direct_receive_and_record_that_it_did()
	{
		var receiver = A.Fake<ITransportReceiver>();
		var message = new TransportReceivedMessage
		{
			DeliveryId = "m-1",
			Body = "cba"u8.ToArray(),
			Properties = new Dictionary<string, object>(StringComparer.Ordinal) { ["DispatchEncryption"] = "rev" },
		};
		_ = A.CallTo(() => receiver.ReceiveAsync(A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<TransportReceivedMessage>>([message]));
		var restoring = new PayloadRestoringTransportReceiver(receiver, Services(new Reversing()));

		var received = (await restoring.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		received.Body.ToArray().ShouldBe("abc"u8.ToArray());
		received.ProviderData["transport.payload-restored"].ShouldBe("rev", "the pump must not restore it again");
	}

	/// <summary>
	/// A message carrying the marker that cannot be restored is never handed on as an ordinary body: it is marked
	/// failed with the reason, whether the protector throws or none is registered. A message without the marker
	/// passes through unchanged.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Mark_a_protected_receive_that_cannot_be_restored_as_failed(bool protectorRegistered)
	{
		var throwing = A.Fake<ITransportPayloadProtector>();
		_ = A.CallTo(() => throwing.UnprotectAsync(A<ReadOnlyMemory<byte>>._, A<string>._, A<string?>._, A<CancellationToken>._))
			.ThrowsAsync(new System.Security.Cryptography.CryptographicException("the key was not found"));
		var plain = new TransportReceivedMessage { DeliveryId = "m-plain", Body = "abc"u8.ToArray() };
		var protectedMessage = new TransportReceivedMessage
		{
			DeliveryId = "m-2",
			Body = "cipher"u8.ToArray(),
			Properties = new Dictionary<string, object>(StringComparer.Ordinal) { ["DispatchEncryption"] = "rev" },
		};
		var receiver = A.Fake<ITransportReceiver>();
		_ = A.CallTo(() => receiver.ReceiveAsync(A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<TransportReceivedMessage>>([plain, protectedMessage]));
		var services = protectorRegistered ? Services(throwing) : new ServiceCollection().BuildServiceProvider();
		var restoring = new PayloadRestoringTransportReceiver(receiver, services);

		var received = await restoring.ReceiveAsync(2, CancellationToken.None);

		var failed = received.Single(static m => m.DeliveryId == "m-2");
		failed.ProviderData.ShouldContainKey("transport.payload-restore-failed");
		failed.ProviderData.ShouldNotContainKey("transport.payload-restored");
		var untouched = received.Single(static m => m.DeliveryId == "m-plain");
		untouched.Body.ToArray().ShouldBe("abc"u8.ToArray());
		untouched.ProviderData.ShouldBeEmpty("a message without the marker passes through unchanged");
	}

	private static IServiceProvider Services(ITransportPayloadProtector protector) =>
		new ServiceCollection().AddSingleton(protector).BuildServiceProvider();

	private static (ITransportSender Sender, List<TransportMessage> Sent) Sender()
	{
		var sent = new List<TransportMessage>();
		var sender = A.Fake<ITransportSender>();
		_ = A.CallTo(() => sender.SendAsync(A<TransportMessage>._, A<CancellationToken>._))
			.ReturnsLazily((TransportMessage m, CancellationToken _) =>
			{
				sent.Add(m);
				return Task.FromResult(SendResult.Success(m.Id));
			});
		return (sender, sent);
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
