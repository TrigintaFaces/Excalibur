// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Threading.Channels;

using Excalibur.Dispatch.Transport;

namespace EnvelopeAdmissionAotProbe;

internal sealed class ProbeReceiver : ITransportReceiver
{
	private readonly Channel<TransportReceivedMessage> _ready = Channel.CreateUnbounded<TransportReceivedMessage>();
	private readonly ConcurrentDictionary<string, TaskCompletionSource<ProbeSettlement>> _settled = new(StringComparer.Ordinal);
	internal ConcurrentQueue<ProbeSettlement> Settlements { get; } = new();
	public string Source => ProbeHost.TransportName;

	internal void Enqueue(TransportReceivedMessage message)
	{
		if (!_ready.Writer.TryWrite(message))
		{
			throw new InvalidOperationException("The probe queue has closed.");
		}
	}

	internal Task<ProbeSettlement> WaitForSettlementAsync(string id, CancellationToken ct) =>
		_settled.GetOrAdd(id, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

	public async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
	{
		var batch = new List<TransportReceivedMessage> { await _ready.Reader.ReadAsync(cancellationToken) };
		while (batch.Count < maxMessages && _ready.Reader.TryRead(out var message))
		{
			batch.Add(message);
		}

		return batch;
	}

	public Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken) => Record(message, "ack", null);
	public Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken) =>
		Record(message, requeue ? "requeue" : "dead-letter", reason);

	public object? GetService(Type serviceType) => serviceType == typeof(TransportReceiverCapabilities)
		? new TransportReceiverCapabilities { HasDeadLetterDestination = true, ReportsDeliveryCount = true, PacesRedelivery = true }
		: null;

	public ValueTask DisposeAsync()
	{
		_ready.Writer.TryComplete();
		return ValueTask.CompletedTask;
	}

	private Task Record(TransportReceivedMessage message, string kind, string? reason)
	{
		var settlement = new ProbeSettlement(kind, reason);
		Settlements.Enqueue(settlement);
		_settled.GetOrAdd(message.DeliveryId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(settlement);
		return Task.CompletedTask;
	}
}

internal sealed record ProbeSettlement(string Kind, string? Reason);

internal sealed class OpaqueReceiver(ITransportReceiver receiver) : DelegatingTransportReceiver(receiver);
