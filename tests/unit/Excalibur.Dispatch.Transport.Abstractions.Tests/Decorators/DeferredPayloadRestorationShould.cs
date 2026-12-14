// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;

using CloudNative.CloudEvents;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Decorators;

[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Concurrency")]
public sealed class DeferredPayloadRestorationShould
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

	[Fact]
	public async Task SerializeDeferredProtectorCallsOnOneWrapper()
	{
		var protector = new BarrierProtector(3);
		using var services = Services(protector);
		await using var receiver = Receiver(services);
		var operations = new List<Task>();
		try
		{
			_ = Start(receiver, Message("owner"), operations, CancellationToken.None);
			await protector.EnteredAsync(0);
			_ = Start(receiver, Message("second"), operations, CancellationToken.None);
			_ = Start(receiver, Message("third"), operations, CancellationToken.None);

			// Calling an async method runs its prefix to the first incomplete await. Both later calls have
			// reached the occupied gate; an ungated protector would already have recorded their entry.
			protector.Calls.ShouldBe(1);
			protector.Active.ShouldBe(1);
			protector.HasEntered(1).ShouldBeFalse();
			protector.HasEntered(2).ShouldBeFalse();

			protector.Release(0);
			await protector.EnteredAsync(1);
			protector.Calls.ShouldBe(2);
			protector.Active.ShouldBe(1);
			protector.HasEntered(2).ShouldBeFalse();

			// Entry ordinal describes whichever waiter wins. The test imposes no FIFO requirement.
			protector.Release(1);
			await protector.EnteredAsync(2);
			protector.Active.ShouldBe(1);
			protector.Release(2);
			await Task.WhenAll(operations).WaitAsync(Deadline);
			protector.MaximumActive.ShouldBe(1);
			protector.Active.ShouldBe(0);
		}
		finally
		{
			await DrainAsync(protector, operations);
		}
	}

	[Fact]
	public async Task LeaveACancelledWaiterUntouchedWithoutReleasingTheOwnersPermit()
	{
		var protector = new BarrierProtector(3);
		using var services = Services(protector);
		await using var receiver = Receiver(services);
		using var cancellation = new CancellationTokenSource();
		var operations = new List<Task>();
		var waiting = Message("cancelled-waiter");
		var originalBody = waiting.Body;
		var bodyBytes = originalBody.ToArray();
		var cloudEvent = (CloudEvent)waiting.ProviderData["cloudevent"];
		var originalData = cloudEvent.Data;
		var dataBytes = ((byte[])originalData!).ToArray();
		var sentinel = waiting.ProviderData["sentinel"];
		try
		{
			_ = Start(receiver, Message("owner"), operations, CancellationToken.None);
			await protector.EnteredAsync(0);
			var cancelled = Start(receiver, waiting, operations, cancellation.Token);
			cancelled.IsCompleted.ShouldBeFalse("the owner is still inside the protector");
			cancellation.Cancel();
			_ = await Should.ThrowAsync<OperationCanceledException>(() => cancelled.WaitAsync(Deadline));

			protector.Calls.ShouldBe(1, "the cancelled waiter must never call the protector");
			waiting.Body.Equals(originalBody).ShouldBeTrue();
			waiting.Body.ToArray().ShouldBe(bodyBytes);
			waiting.ProviderData["cloudevent"].ShouldBeSameAs(cloudEvent);
			cloudEvent.Data.ShouldBeSameAs(originalData);
			((byte[])cloudEvent.Data!).ShouldBe(dataBytes);
			cloudEvent["dispatchencryption"].ShouldBe("barrier");
			waiting.Properties["DispatchEncryption"].ShouldBe("barrier");
			waiting.Properties.Count.ShouldBe(1);
			waiting.ProviderData["sentinel"].ShouldBeSameAs(sentinel);
			waiting.ProviderData.Count.ShouldBe(2);
			waiting.ProviderData.ShouldNotContainKey("transport.payload-restored");
			waiting.ProviderData.ShouldNotContainKey("transport.payload-restore-failed");

			var survivor = Start(receiver, Message("survivor"), operations, CancellationToken.None);
			survivor.IsCompleted.ShouldBeFalse();
			protector.Calls.ShouldBe(1, "a cancelled waiter must not release a permit it never acquired");
			protector.HasEntered(1).ShouldBeFalse();
			protector.Active.ShouldBe(1);
			protector.Release(0);
			await protector.EnteredAsync(1);
			protector.Release(1);
			await survivor.WaitAsync(Deadline);
			await operations[0].WaitAsync(Deadline);
			protector.Calls.ShouldBe(2);
			protector.MaximumActive.ShouldBe(1);
			protector.Active.ShouldBe(0);
		}
		finally
		{
			await DrainAsync(protector, operations);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AdmitAQueuedCallAfterTheOwnerFailsOrIsCancelled(bool cancelOwner)
	{
		var protector = new BarrierProtector(2);
		using var services = Services(protector);
		await using var receiver = Receiver(services);
		using var cancellation = new CancellationTokenSource();
		var ownerMessage = Message("owner");
		var laterMessage = Message("later");
		var operations = new List<Task>();
		try
		{
			var owner = Start(receiver, ownerMessage, operations, cancellation.Token);
			await protector.EnteredAsync(0);
			var later = Start(receiver, laterMessage, operations, CancellationToken.None);
			protector.Calls.ShouldBe(1);
			protector.HasEntered(1).ShouldBeFalse();

			if (cancelOwner)
			{
				cancellation.Cancel();
				_ = await Should.ThrowAsync<OperationCanceledException>(() => owner.WaitAsync(Deadline));
				ownerMessage.ProviderData.ShouldNotContainKey("transport.payload-restore-failed");
			}
			else
			{
				protector.Fail(0, new CryptographicException("the owner cannot restore this body"));
				await owner.WaitAsync(Deadline);
				ownerMessage.ProviderData.ShouldContainKey("transport.payload-restore-failed");
			}

			ownerMessage.ProviderData.ShouldNotContainKey("transport.payload-restored");
			await protector.EnteredAsync(1);
			protector.Active.ShouldBe(1);
			protector.Release(1);
			await later.WaitAsync(Deadline);
			laterMessage.ProviderData["transport.payload-restored"].ShouldBe("barrier");
			laterMessage.ProviderData.ShouldNotContainKey("transport.payload-restore-failed");
			protector.MaximumActive.ShouldBe(1);
			protector.Active.ShouldBe(0);
		}
		finally
		{
			await DrainAsync(protector, operations);
		}
	}

	[Fact]
	public async Task ReleaseTheGateWhenProtectorResolutionThrowsBeforeRestoration()
	{
		var protector = new BarrierProtector(1);
		var resolutions = 0;
		using var services = new ServiceCollection()
			.AddTransient<ITransportPayloadProtector>(provider =>
			{
				if (Interlocked.Increment(ref resolutions) == 1)
				{
					throw new InvalidOperationException("protector resolution failed");
				}
				return protector;
			})
			.BuildServiceProvider();
		await using var receiver = Receiver(services);
		var failedMessage = Message("resolution-failure");
		var operations = new List<Task>();
		try
		{
			var failed = Start(receiver, failedMessage, operations, CancellationToken.None);
			var failure = await Should.ThrowAsync<InvalidOperationException>(() => failed.WaitAsync(Deadline));
			failure.Message.ShouldBe("protector resolution failed");
			resolutions.ShouldBe(1);
			protector.Calls.ShouldBe(0);
			failedMessage.ProviderData.ShouldNotContainKey("transport.payload-restored");
			failedMessage.ProviderData.ShouldNotContainKey("transport.payload-restore-failed");

			var later = Start(receiver, Message("after-resolution-failure"), operations, CancellationToken.None);
			await protector.EnteredAsync(0);
			protector.Release(0);
			await later.WaitAsync(Deadline);
			resolutions.ShouldBe(2);
			protector.Calls.ShouldBe(1);
		}
		finally
		{
			await DrainAsync(protector, operations);
		}
	}

	[Fact]
	public async Task KeepTheGateLocalToEachWrapper()
	{
		var protector = new BarrierProtector(2);
		using var services = Services(protector);
		await using var firstReceiver = Receiver(services);
		await using var secondReceiver = Receiver(services);
		var operations = new List<Task>();
		try
		{
			_ = Start(firstReceiver, Message("first-wrapper"), operations, CancellationToken.None);
			await protector.EnteredAsync(0);
			_ = Start(secondReceiver, Message("second-wrapper"), operations, CancellationToken.None);
			await protector.EnteredAsync(1);
			protector.Active.ShouldBe(2, "separate wrappers do not share a restoration lock");
			protector.MaximumActive.ShouldBe(2);
			protector.Release(0);
			protector.Release(1);
			await Task.WhenAll(operations).WaitAsync(Deadline);
		}
		finally
		{
			await DrainAsync(protector, operations);
		}
	}

	private static ServiceProvider Services(ITransportPayloadProtector protector) =>
		new ServiceCollection().AddSingleton(protector).BuildServiceProvider();

	private static PayloadRestoringTransportReceiver Receiver(IServiceProvider services) =>
		new(A.Fake<ITransportReceiver>(), services);

	private static TransportReceivedMessage Message(string id)
	{
		var cloudEvent = new CloudEvent
		{
			Id = id,
			Type = "deferred-gate",
			Source = new Uri("urn:deferred-gate"),
			Data = "cloud-ciphertext"u8.ToArray(),
		};
		cloudEvent["dispatchencryption"] = "barrier";
		var message = new TransportReceivedMessage
		{
			DeliveryId = id,
			Body = "body-ciphertext"u8.ToArray(),
			Properties = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["DispatchEncryption"] = "barrier",
			},
		};
		message.ProviderData["cloudevent"] = cloudEvent;
		message.ProviderData["sentinel"] = new object();
		return message;
	}

	private static Task Start(PayloadRestoringTransportReceiver receiver, TransportReceivedMessage message,
		List<Task> operations, CancellationToken cancellationToken)
	{
		var operation = RestoreAsync(receiver, message, cancellationToken);
		operations.Add(operation);
		return operation;
	}

	private static async Task RestoreAsync(PayloadRestoringTransportReceiver receiver, TransportReceivedMessage message,
		CancellationToken cancellationToken) => await receiver.RestoreDeferredAsync(message, cancellationToken);

	private static async Task DrainAsync(BarrierProtector protector, List<Task> operations)
	{
		protector.ReleaseAll();
		var completion = Task.WhenAll(operations);
		try
		{
			await completion.WaitAsync(Deadline);
		}
		catch (Exception) when (completion.IsCompleted)
		{
			// Each operation's expected outcome is checked in the test. Cleanup still waits for all work
			// before disposing the wrapper; a timeout while work remains incomplete is never suppressed.
		}
	}

	private sealed class BarrierProtector(int capacity) : ITransportPayloadProtector
	{
		private readonly CallBarrier[] _barriers = Enumerable.Range(0, capacity).Select(index => new CallBarrier()).ToArray();
		private int _calls;
		private int _active;
		private int _maximumActive;
		internal int Calls => Volatile.Read(ref _calls);
		internal int Active => Volatile.Read(ref _active);
		internal int MaximumActive => Volatile.Read(ref _maximumActive);
		internal bool HasEntered(int index) => _barriers[index].Entered.Task.IsCompleted;
		internal Task EnteredAsync(int index) => _barriers[index].Entered.Task.WaitAsync(Deadline);
		internal void Release(int index) => _barriers[index].Completion.TrySetResult("restored"u8.ToArray());
		internal void Fail(int index, Exception exception) => _barriers[index].Completion.TrySetException(exception);
		internal void ReleaseAll()
		{
			foreach (var barrier in _barriers)
			{
				_ = barrier.Completion.TrySetResult("restored"u8.ToArray());
			}
		}

		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context,
			CancellationToken cancellationToken) => throw new InvalidOperationException("Only restoration is exercised.");

		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType,
			CancellationToken cancellationToken) => throw new InvalidOperationException("Only restoration is exercised.");

		public async ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId,
			CancellationToken cancellationToken)
		{
			var barrier = _barriers[Interlocked.Increment(ref _calls) - 1];
			var active = Interlocked.Increment(ref _active);
			int previous;
			do
			{
				previous = Volatile.Read(ref _maximumActive);
				if (previous >= active)
				{
					break;
				}
			}
			while (Interlocked.CompareExchange(ref _maximumActive, active, previous) != previous);
			_ = barrier.Entered.TrySetResult();
			try
			{
				return await barrier.Completion.Task.WaitAsync(cancellationToken);
			}
			finally
			{
				_ = Interlocked.Decrement(ref _active);
			}
		}

		private sealed class CallBarrier
		{
			internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
			internal TaskCompletionSource<ReadOnlyMemory<byte>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		}
	}
}
