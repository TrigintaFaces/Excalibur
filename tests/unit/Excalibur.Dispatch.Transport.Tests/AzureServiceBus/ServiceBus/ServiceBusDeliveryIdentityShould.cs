// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Azure.Messaging.ServiceBus;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.AzureServiceBus.ServiceBus;

/// <summary>
/// The Service Bus receiver and subscriber carry the native MessageId as <see cref="TransportReceivedMessage.MessageId"/>.
/// It is set by the sender and is the same on every redelivery, so it is the key the inbox deduplicates on. Without it
/// the message is unkeyed and a redelivery cannot be recognised.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class ServiceBusDeliveryIdentityShould
{
	private const string Source = "orders";

	[Fact]
	public async Task Carry_the_native_message_id_from_the_receiver()
	{
		var received = await ReceiveAsync(Native("order-42"));

		received.MessageId.ShouldBe("order-42");
	}

	[Fact]
	public async Task Leave_a_message_with_no_native_id_unkeyed_from_the_receiver()
	{
		var received = await ReceiveAsync(Native(string.Empty));

		received.MessageId.ShouldBeNull("an empty native id identifies nothing, so no key is invented");
	}

	[Fact]
	public async Task Carry_the_native_message_id_from_the_subscriber()
	{
		var processor = A.Fake<IServiceBusProcessorSeam>();
		Func<ProcessMessageEventArgs, Task>? raise = null;
		A.CallTo(processor).Where(call => call.Method.Name == "add_ProcessMessageAsync")
			.Invokes(call => raise = call.GetArgument<Func<ProcessMessageEventArgs, Task>>(0));
		var subscriber = new ServiceBusTransportSubscriber(processor, Source, NullLogger<ServiceBusTransportSubscriber>.Instance);
		var handled = new TaskCompletionSource<TransportReceivedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

		var run = subscriber.SubscribeAsync(
			(message, _) =>
			{
				handled.TrySetResult(message);
				return Task.FromResult(MessageAction.Acknowledge);
			},
			stop.Token);
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (raise is null)
		{
			DateTime.UtcNow.ShouldBeLessThan(deadline, "the subscriber registers its message handler");
			await Task.Delay(10);
		}

		var args = new ProcessMessageEventArgs(Native("order-42"), new InertReceiver(), CancellationToken.None);
		await raise(args);

		(await handled.Task.WaitAsync(TimeSpan.FromSeconds(10))).MessageId.ShouldBe("order-42");
		await stop.CancelAsync();
		await run;
	}

	private static ServiceBusReceivedMessage Native(string messageId) =>
		ServiceBusModelFactory.ServiceBusReceivedMessage(
			body: BinaryData.FromBytes([1]), messageId: messageId, lockTokenGuid: Guid.NewGuid(), deliveryCount: 2);

	private static async Task<TransportReceivedMessage> ReceiveAsync(ServiceBusReceivedMessage native)
	{
		var seam = A.Fake<IServiceBusReceiverSeam>();
		A.CallTo(() => seam.ReceiveMessagesAsync(1, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>([native]));
		await using var receiver = new ServiceBusTransportReceiver(seam, Source, NullLogger<ServiceBusTransportReceiver>.Instance);
		return (await receiver.ReceiveAsync(1, CancellationToken.None))[0];
	}

	private sealed class InertReceiver : ServiceBusReceiver
	{
		public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
			Task.CompletedTask;

		public override Task AbandonMessageAsync(
			ServiceBusReceivedMessage message,
			IDictionary<string, object>? propertiesToModify = null,
			CancellationToken cancellationToken = default) => Task.CompletedTask;

		public override Task DeadLetterMessageAsync(
			ServiceBusReceivedMessage message,
			IDictionary<string, object>? propertiesToModify = null,
			CancellationToken cancellationToken = default) => Task.CompletedTask;

		public override Task DeadLetterMessageAsync(
			ServiceBusReceivedMessage message,
			string deadLetterReason,
			string? deadLetterErrorDescription = null,
			CancellationToken cancellationToken = default) => Task.CompletedTask;
	}
}
