// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

namespace EnvelopeAdmissionAotProbe;

/// <summary>Exercises concurrent preparation and ordered dispatch/settlement in the actual native pump.</summary>
internal static class ProbeScheduling
{
	private const string First = "native-fifo-first";
	private const string Second = "native-fifo-second";
	private const string Third = "native-fifo-third";

	internal static async Task RunAsync(ProbeChecks checks)
	{
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		using var schedule = new Schedule(deadline.Token);
		await using var host = new ProbeHost(configure: schedule.Configure);
		try
		{
			await host.StartAsync(deadline.Token);
			host.Queue.Enqueue(await MessageAsync(host, First, deadline.Token));
			await schedule.FirstScopeEntered.Task.WaitAsync(deadline.Token);
			host.Queue.Enqueue(await MessageAsync(host, Second, deadline.Token));
			await schedule.SecondPrepared.Task.WaitAsync(deadline.Token);
			checks.Require(!schedule.FirstScopeRelease.IsSet, "second preparation overlaps the blocked first scope");
			await RequirePendingAsync(schedule.SecondHandled.Task, checks, "later preparation cannot overtake the first dispatch", deadline.Token);
			checks.Require(host.Serializer.Deserializations == 0, "FIFO admission precedes payload deserialization");

			host.Queue.Enqueue(await MessageAsync(host, Third, deadline.Token));
			await RequirePendingAsync(schedule.ThirdReceived.Task, checks, "two outstanding deliveries fill the single-concurrency buffer", deadline.Token);
			checks.Require(Volatile.Read(ref schedule.Received) == 2, "the third queued delivery has not been received");

			schedule.FirstScopeRelease.Set();
			await schedule.FirstSettling.Task.WaitAsync(deadline.Token);
			checks.Require(schedule.Handled.ToArray().SequenceEqual([First]), "the first admitted delivery dispatches first");
			await RequirePendingAsync(schedule.SecondHandled.Task, checks, "the predecessor owns order through settlement", deadline.Token);
			checks.Require(host.Serializer.Deserializations == 1, "the successor does not deserialize before predecessor settlement");
			checks.Require(!schedule.ThirdReceived.Task.IsCompleted, "held settlement retains its buffer slot");
			schedule.FirstSettlementRelease.TrySetResult();

			await schedule.SecondSettling.Task.WaitAsync(deadline.Token);
			await schedule.ThirdPrepared.Task.WaitAsync(deadline.Token);
			checks.Require(schedule.Handled.ToArray().SequenceEqual([First, Second]), "accepted deliveries dispatch in admitted order");
			checks.Require(schedule.Settled.ToArray().SequenceEqual([First + ":ack"]), "only the first acknowledgement has completed");
			checks.Require(Volatile.Read(ref schedule.Received) == 3, "releasing a buffer slot admits the queued third delivery");
			checks.Require(host.Protector.Restorations == 3, "all three admitted bodies restore through the standard wrapper");
			checks.Require(host.Serializer.Deserializations == 2, "the prepared third delivery still waits before deserialization");

			var stopping = host.StopAsync(deadline.Token);
			await RequirePendingAsync(host.Execution, checks, "shutdown drains the outstanding settlement and its successor", deadline.Token);
			checks.Require(!stopping.IsCompleted, "StopAsync has not returned while settlement is held");
			checks.Require(!schedule.ThirdSettling.Task.IsCompleted, "shutdown requeue cannot overtake predecessor settlement");
			schedule.SecondSettlementRelease.TrySetResult();
			await stopping;
			checks.Require(host.Execution.IsCompletedSuccessfully, "the actual pump execution drained successfully");
			checks.Require(schedule.Settled.ToArray().SequenceEqual([First + ":ack", Second + ":ack", Third + ":requeue"]),
				"every delivery settles once in admitted order, including the shutdown successor");
			checks.Require(schedule.Handled.ToArray().SequenceEqual([First, Second]), "the stopped successor never invokes its dispatcher");
			checks.Require(host.Serializer.Deserializations == 2, "the stopped successor never deserializes");
			checks.Require(Volatile.Read(ref schedule.Outstanding) == 0 && Volatile.Read(ref schedule.MostOutstanding) == 2,
				"the two-delivery bound includes settlement and all received deliveries eventually settle");
			checks.Require(Volatile.Read(ref schedule.Scopes) == 3 && Volatile.Read(ref schedule.DisposedScopes) == 3,
				"every concurrently prepared receive scope is disposed before drain completes");
			Console.WriteLine($"counts: native FIFO scheduling; receive={schedule.Received}; restore={host.Protector.Restorations}; "
				+ $"deserialize={host.Serializer.Deserializations}; dispatches={schedule.Handled.Count}; settled={schedule.Settled.Count}; "
				+ $"maxOutstanding={schedule.MostOutstanding}; disposedScopes={schedule.DisposedScopes}");
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	private static async Task<TransportReceivedMessage> MessageAsync(ProbeHost host, string id, CancellationToken ct)
	{
		var bytes = host.Serializer.Serialize(new AcceptedNotice(id));
		var body = await host.Protector.ProtectSendAsync(bytes, typeof(AcceptedNotice).FullName, ct);
		return new TransportReceivedMessage
		{
			DeliveryId = id,
			MessageId = id,
			MessageType = typeof(AcceptedNotice).FullName,
			Body = body.Payload,
			DeliveryCount = 1,
			Properties = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["tenant-id"] = ProbeHost.Tenant,
				["DispatchEncryption"] = id,
			},
		};
	}

	private static async Task RequirePendingAsync(Task task, ProbeChecks checks, string message, CancellationToken ct)
	{
		var observation = Task.Delay(TimeSpan.FromMilliseconds(250), ct);
		var completed = await Task.WhenAny(task, observation);
		ct.ThrowIfCancellationRequested();
		checks.Require(completed != task, message);
	}

	private sealed class Schedule(CancellationToken deadline) : IDisposable
	{
		internal ManualResetEventSlim FirstScopeRelease { get; } = new();
		internal TaskCompletionSource FirstScopeEntered { get; } = Signal();
		internal TaskCompletionSource SecondPrepared { get; } = Signal();
		internal TaskCompletionSource ThirdPrepared { get; } = Signal();
		internal TaskCompletionSource ThirdReceived { get; } = Signal();
		internal TaskCompletionSource SecondHandled { get; } = Signal();
		internal TaskCompletionSource FirstSettling { get; } = Signal();
		internal TaskCompletionSource SecondSettling { get; } = Signal();
		internal TaskCompletionSource ThirdSettling { get; } = Signal();
		internal TaskCompletionSource FirstSettlementRelease { get; } = Signal();
		internal TaskCompletionSource SecondSettlementRelease { get; } = Signal();
		internal ConcurrentQueue<string> Handled { get; } = new();
		internal ConcurrentQueue<string> Settled { get; } = new();
		internal int Scopes;
		internal int DisposedScopes;
		internal int Received;
		internal int Outstanding;
		internal int MostOutstanding;

		internal void Configure(IServiceCollection services, ProbeHost host)
		{
			services.AddScoped<IDispatcher>(provider =>
			{
				if (Interlocked.Increment(ref Scopes) == 1)
				{
					FirstScopeEntered.TrySetResult();
					// Hold before entering the wrapper's restoration gate, so the second delivery can prepare.
					FirstScopeRelease.Wait(deadline);
				}
				return new ScheduledDispatcher(provider, this);
			});
			services.AddSingleton<ITransportPayloadProtector>(new ScheduledProtector(host.Protector, this));
			services.AddKeyedSingleton<ITransportReceiver>(ProbeHost.TransportName,
				(provider, _) => new PayloadRestoringTransportReceiver(new ScheduledReceiver(host.Queue, this), provider));
		}

		internal void ReleaseAll()
		{
			FirstScopeRelease.Set();
			FirstSettlementRelease.TrySetResult();
			SecondSettlementRelease.TrySetResult();
		}

		public void Dispose()
		{
			ReleaseAll();
			FirstScopeRelease.Dispose();
		}
	}

	private sealed class ScheduledProtector(ProbeProtector inner, Schedule schedule) : ITransportPayloadProtector
	{
		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			inner.ProtectAsync(payload, context, cancellationToken);

		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			inner.ProtectSendAsync(payload, messageType, cancellationToken);

		public async ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
		{
			var restored = await inner.UnprotectAsync(payload, ProbeProtector.Marker, tenantId, cancellationToken);
			if (marker == Second)
			{
				schedule.SecondPrepared.TrySetResult();
			}
			else if (marker == Third)
			{
				schedule.ThirdPrepared.TrySetResult();
			}
			return restored;
		}
	}

	private sealed class ScheduledDispatcher(IServiceProvider services, Schedule schedule) : IDispatcher, IAsyncDisposable
	{
		public IServiceProvider ServiceProvider => services;

		public ValueTask<IMessageResult> DispatchAsync<TMessage>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchMessage
		{
			cancellationToken.ThrowIfCancellationRequested();
			var value = ((AcceptedNotice)(object)message).Value;
			schedule.Handled.Enqueue(value);
			if (value == Second)
			{
				schedule.SecondHandled.TrySetResult();
			}
			return ValueTask.FromResult<IMessageResult>(MessageResult.Success());
		}

		public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchAction<TResponse> => throw new NotSupportedException();

		public ValueTask DisposeAsync()
		{
			Interlocked.Increment(ref schedule.DisposedScopes);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class ScheduledReceiver(ITransportReceiver inner, Schedule schedule) : DelegatingTransportReceiver(inner)
	{
		public override async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			var messages = await base.ReceiveAsync(maxMessages, cancellationToken);
			foreach (var message in messages)
			{
				Interlocked.Increment(ref schedule.Received);
				Raise(ref schedule.MostOutstanding, Interlocked.Increment(ref schedule.Outstanding));
				if (message.DeliveryId == Third)
				{
					schedule.ThirdReceived.TrySetResult();
				}
			}
			return messages;
		}

		public override async Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
		{
			await BeforeSettlementAsync(message);
			await base.AcknowledgeAsync(message, cancellationToken);
			schedule.Settled.Enqueue(message.DeliveryId + ":ack");
			Interlocked.Decrement(ref schedule.Outstanding);
		}

		public override async Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
		{
			await BeforeSettlementAsync(message);
			await base.RejectAsync(message, reason, requeue, cancellationToken);
			schedule.Settled.Enqueue(message.DeliveryId + (requeue ? ":requeue" : ":dead-letter"));
			Interlocked.Decrement(ref schedule.Outstanding);
		}

		private async Task BeforeSettlementAsync(TransportReceivedMessage message)
		{
			if (message.DeliveryId == First)
			{
				schedule.FirstSettling.TrySetResult();
				await schedule.FirstSettlementRelease.Task;
			}
			else if (message.DeliveryId == Second)
			{
				schedule.SecondSettling.TrySetResult();
				await schedule.SecondSettlementRelease.Task;
			}
			else
			{
				schedule.ThirdSettling.TrySetResult();
			}
		}
	}

	private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

	private static void Raise(ref int highWater, int value)
	{
		var observed = Volatile.Read(ref highWater);
		while (value > observed)
		{
			var previous = Interlocked.CompareExchange(ref highWater, value, observed);
			if (previous == observed)
			{
				return;
			}
			observed = previous;
		}
	}
}
