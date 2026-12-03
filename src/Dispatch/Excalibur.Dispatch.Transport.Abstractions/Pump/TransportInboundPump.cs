// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Abstractions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Outcome = Excalibur.Dispatch.Transport.TransportMessageProcessor.Outcome;
using OutcomeKind = Excalibur.Dispatch.Transport.TransportMessageProcessor.OutcomeKind;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Carries messages from one transport's pull receiver to their handlers and settles each one: the
/// framework-owned receive loop for an inbound endpoint.
/// </summary>
/// <remarks>
/// <para>
/// <b>Settlement.</b> A handled message, or one the inbox reports as already processed, is acknowledged. One
/// the inbox reports as in flight elsewhere is requeued after the redelivery backoff, never acknowledged,
/// because its holder may still fail. A deterministic failure -- an unknown type, a payload that does not
/// deserialize, a tenant the endpoint refuses, a validation or authorization result -- is dead-lettered at
/// once. Any other failure is requeued after the backoff until the attempt count reaches
/// <see cref="TransportConsumerOptions.MaxDeliveryAttempts"/>, then dead-lettered.
/// </para>
/// <para>
/// <b>Cancellation.</b> When the transport reports that the delivery was lost (a revoked partition, a lapsed
/// lock) the handler's token is cancelled and the message is not settled through that delivery. On shutdown
/// an unfinished message is requeued.
/// </para>
/// <para>
/// <b>Ordering.</b> Messages sharing an ordering key (<see cref="TransportReceivedMessage.MessageGroupId"/>,
/// else <see cref="TransportReceivedMessage.PartitionKey"/>) are handed to handlers one at a time in receive
/// order. A failed message releases its key, so order is not kept under failure.
/// </para>
/// <para>
/// <b>Delivery guarantee.</b> At least once; handlers must be idempotent. The model of this loop is
/// <c>spec/tla/TransportInboundPump.tla</c>.
/// </para>
/// </remarks>
internal sealed partial class TransportInboundPump : BackgroundService
{
	private const int MaxTrackedAttempts = 10_000;

	private readonly string _transportName;
	private readonly IServiceProvider _services;
	private readonly TransportConsumerOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;
	private readonly Dictionary<string, Queue<TransportReceivedMessage>> _keys = new(StringComparer.Ordinal);
	private readonly Lock _keysGate = new();
	private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
	private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
	private readonly SemaphoreSlim _runPermits;
	private readonly SemaphoreSlim _bufferSlots;
	private readonly int _bufferSize;

	private ITransportReceiver? _receiver;
	private TransportReceiverCapabilities _capabilities = new();
	private TransportMessageProcessor? _processor;

	public TransportInboundPump(
		string transportName,
		IServiceProvider services,
		IOptionsMonitor<TransportConsumerOptions> options,
		TimeProvider? timeProvider,
		ILogger<TransportInboundPump> logger)
	{
		_transportName = transportName ?? throw new ArgumentNullException(nameof(transportName));
		_services = services ?? throw new ArgumentNullException(nameof(services));
		_options = (options ?? throw new ArgumentNullException(nameof(options))).Get(transportName);
		_timeProvider = timeProvider ?? TimeProvider.System;
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_runPermits = new SemaphoreSlim(_options.MaxConcurrentMessages, _options.MaxConcurrentMessages);
		_bufferSize = _options.MaxConcurrentMessages * 2;
		_bufferSlots = new SemaphoreSlim(_bufferSize, _bufferSize);
	}

	/// <summary>
	/// Resolves the receiver and refuses, before anything is received, an endpoint that would lose messages.
	/// </summary>
	public override Task StartAsync(CancellationToken cancellationToken)
	{
		_receiver = _services.GetKeyedService<ITransportReceiver>(_transportName)
			?? throw new InvalidOperationException(
				$"The inbound pump for transport '{_transportName}' found no ITransportReceiver registered under that name.");
		_capabilities = TransportReceiverCapabilities.Of(_receiver);
		if (!_capabilities.ReportsDeliveryCount
			&& _services.GetService<IServiceProviderIsService>()?.IsService(typeof(IInboxStore)) != true)
		{
			throw new InvalidOperationException(
				$"The inbound pump for transport '{_transportName}' cannot start: the transport reports no reliable delivery count, so the attempt limit needs a count kept by an inbox store, and none is registered. Register an inbox store.");
		}

		if (!_capabilities.HasDeadLetterDestination)
		{
			throw new InvalidOperationException(
				$"The inbound pump for transport '{_transportName}' cannot start: the transport reports no dead-letter destination, so a message that fails for good would be discarded. Configure one for this transport.");
		}

		var serializer = _services.GetService<IPayloadSerializer>()
			?? throw new InvalidOperationException(
				$"The inbound pump for transport '{_transportName}' cannot start: no IPayloadSerializer is registered, so no received message could be read. Register serialization (AddPluggableSerialization).");
		_processor = new TransportMessageProcessor(
			_transportName, _services, _options, serializer, _timeProvider, _capabilities.ReportsDeliveryCount, _logger);

		LogStarted(_transportName, _options.MaxConcurrentMessages);
		return base.StartAsync(cancellationToken);
	}

	/// <inheritdoc />
	public override void Dispose()
	{
		_runPermits.Dispose();
		_bufferSlots.Dispose();
		base.Dispose();
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		var receiver = _receiver!;
		try
		{
			while (!stoppingToken.IsCancellationRequested)
			{
				await _bufferSlots.WaitAsync(stoppingToken).ConfigureAwait(false);
				var taken = 1;
				while (taken < _bufferSize && _bufferSlots.Wait(0))
				{
					taken++;
				}

				IReadOnlyList<TransportReceivedMessage> batch;
				try
				{
					batch = await receiver.ReceiveAsync(taken, stoppingToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					_ = _bufferSlots.Release(taken);
					break;
				}
				catch (Exception ex)
				{
					_ = _bufferSlots.Release(taken);
					LogReceiveFailed(_transportName, ex);
					await DelayAsync(RedeliveryBackoff.Base, stoppingToken).ConfigureAwait(false);
					continue;
				}

				if (batch.Count < taken)
				{
					_ = _bufferSlots.Release(taken - batch.Count);
				}

				foreach (var message in batch)
				{
					Admit(message, stoppingToken);
				}
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
		}

		await Task.WhenAll(_inFlight.Keys).ConfigureAwait(false);
		LogStopped(_transportName);
	}

	private static string? OrderingKey(TransportReceivedMessage message) => message.MessageGroupId ?? message.PartitionKey;

	/// <summary>Starts the message now, or queues it behind the message holding its ordering key.</summary>
	private void Admit(TransportReceivedMessage message, CancellationToken stoppingToken)
	{
		if (OrderingKey(message) is { } key)
		{
			lock (_keysGate)
			{
				if (_keys.TryGetValue(key, out var waiting))
				{
					waiting.Enqueue(message);
					return;
				}

				_keys[key] = new Queue<TransportReceivedMessage>();
			}
		}

		Start(message, stoppingToken);
	}

	private void Start(TransportReceivedMessage message, CancellationToken stoppingToken)
	{
		var task = RunAsync(message, stoppingToken);
		_ = _inFlight.TryAdd(task, 0);
		_ = task.ContinueWith(
			static (t, state) => _ = ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
			_inFlight,
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);
	}

	private async Task RunAsync(TransportReceivedMessage message, CancellationToken stoppingToken)
	{
		await Task.Yield();
		try
		{
			// The permit is taken only by the head of its key's queue, so a hot key cannot hold every permit.
			await _runPermits.WaitAsync(CancellationToken.None).ConfigureAwait(false);
			try
			{
				await ProcessAsync(message, stoppingToken).ConfigureAwait(false);
			}
			finally
			{
				_ = _runPermits.Release();
			}
		}
		finally
		{
			_ = _bufferSlots.Release();
			ReleaseKey(message, stoppingToken);
		}
	}

	private void ReleaseKey(TransportReceivedMessage message, CancellationToken stoppingToken)
	{
		if (OrderingKey(message) is not { } key)
		{
			return;
		}

		TransportReceivedMessage? next = null;
		lock (_keysGate)
		{
			if (_keys.TryGetValue(key, out var waiting))
			{
				if (!waiting.TryDequeue(out next))
				{
					_ = _keys.Remove(key);
				}
			}
		}

		if (next is not null)
		{
			Start(next, stoppingToken);
		}
	}

	private async Task ProcessAsync(TransportReceivedMessage message, CancellationToken stoppingToken)
	{
		var lost = TransportDeliveryLease.TryGetLostToken(message, out var lostToken) ? lostToken : CancellationToken.None;
		using var handlerCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lost);
		handlerCts.CancelAfter(_options.ProcessingTimeout);

		Outcome outcome;
		try
		{
			outcome = await _processor!.DispatchAsync(message, handlerCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (handlerCts.IsCancellationRequested)
		{
			if (lost.IsCancellationRequested)
			{
				LogDeliveryLost(_transportName, message.Id);
				return;
			}

			if (stoppingToken.IsCancellationRequested)
			{
				// Shutdown: the work did not finish, so the message goes back now rather than after a backoff.
				await SettleAsync(message, Outcome.Requeue, "shutdown", delay: false).ConfigureAwait(false);
				return;
			}

			outcome = Outcome.Retry("the handler exceeded the processing timeout");
		}
		catch (Exception ex)
		{
			outcome = Outcome.Retry(ex.Message);
		}

		if (lost.IsCancellationRequested)
		{
			// The delivery was lost while the handler ran; this consumer no longer owns it.
			LogDeliveryLost(_transportName, message.Id);
			return;
		}

		await SettleAsync(message, outcome, outcome.Reason, delay: true).ConfigureAwait(false);
	}

	private async Task SettleAsync(TransportReceivedMessage message, Outcome outcome, string reason, bool delay)
	{
		var receiver = _receiver!;
		try
		{
			switch (outcome.Kind)
			{
				case OutcomeKind.Acknowledge:
					ForgetAttempts(message);
					await receiver.AcknowledgeAsync(message, CancellationToken.None).ConfigureAwait(false);
					return;

				case OutcomeKind.DeadLetter:
					ForgetAttempts(message);
					LogDeadLettered(_transportName, message.Id, reason);
					await receiver.RejectAsync(message, reason, requeue: false, CancellationToken.None).ConfigureAwait(false);
					return;

				case OutcomeKind.Retry when Attempts(message, outcome) >= _options.MaxDeliveryAttempts:
					ForgetAttempts(message);
					LogDeadLettered(_transportName, message.Id, reason);
					await receiver.RejectAsync(message, reason, requeue: false, CancellationToken.None).ConfigureAwait(false);
					return;

				default:
					if (delay && !_capabilities.PacesRedelivery)
					{
						await DelayAsync(RedeliveryBackoff.For(message.DeliveryCount), CancellationToken.None).ConfigureAwait(false);
					}

					LogRequeued(_transportName, message.Id, reason);
					await receiver.RejectAsync(message, reason, requeue: true, CancellationToken.None).ConfigureAwait(false);
					return;
			}
		}
		catch (Exception ex)
		{
			// The message stays with the broker and is redelivered; nothing here may discard it.
			LogSettlementFailed(_transportName, message.Id, ex);
		}
	}

	/// <summary>
	/// The attempt count: the broker's where it reports a reliable one, otherwise one kept by this pump.
	/// </summary>
	/// <remarks>
	/// The pump's count lives in this process, so a crash or a move to another consumer restarts it; with
	/// finitely many such events the count still reaches the limit.
	/// </remarks>
	private int Attempts(TransportReceivedMessage message, Outcome outcome)
	{
		if (_capabilities.ReportsDeliveryCount && message.DeliveryCount is { } count)
		{
			return count;
		}

		if (outcome.DurableAttempts is { } durable)
		{
			return durable;
		}

		var key = message.MessageId ?? message.Id;
		if (_attempts.Count >= MaxTrackedAttempts && !_attempts.ContainsKey(key))
		{
			_attempts.Clear();
		}

		return _attempts.AddOrUpdate(key, 1, static (_, n) => n + 1);
	}

	private void ForgetAttempts(TransportReceivedMessage message) =>
		_ = _attempts.TryRemove(message.MessageId ?? message.Id, out _);

	private async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
	{
		try
		{
			await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
	}

	[LoggerMessage(TransportAbstractionsEventId.PumpStarted, LogLevel.Information,
		"Inbound pump for transport {TransportName} started with {MaxConcurrentMessages} concurrent message(s).")]
	private partial void LogStarted(string transportName, int maxConcurrentMessages);

	[LoggerMessage(TransportAbstractionsEventId.PumpStopped, LogLevel.Information,
		"Inbound pump for transport {TransportName} stopped.")]
	private partial void LogStopped(string transportName);

	[LoggerMessage(TransportAbstractionsEventId.PumpMessageDeadLettered, LogLevel.Warning,
		"Inbound pump for transport {TransportName}: message {DeliveryId} was dead-lettered: {Reason}")]
	private partial void LogDeadLettered(string transportName, string deliveryId, string reason);

	[LoggerMessage(TransportAbstractionsEventId.PumpMessageRequeued, LogLevel.Information,
		"Inbound pump for transport {TransportName}: message {DeliveryId} was requeued: {Reason}")]
	private partial void LogRequeued(string transportName, string deliveryId, string reason);

	[LoggerMessage(TransportAbstractionsEventId.PumpSettlementFailed, LogLevel.Error,
		"Inbound pump for transport {TransportName}: settling message {DeliveryId} failed; it stays with the broker and is redelivered.")]
	private partial void LogSettlementFailed(string transportName, string deliveryId, Exception exception);

	[LoggerMessage(TransportAbstractionsEventId.PumpReceiveFailed, LogLevel.Error,
		"Inbound pump for transport {TransportName}: receiving failed.")]
	private partial void LogReceiveFailed(string transportName, Exception exception);

	[LoggerMessage(TransportAbstractionsEventId.PumpDeliveryLost, LogLevel.Warning,
		"Inbound pump for transport {TransportName}: the delivery of message {DeliveryId} was lost while it was handled; it is left for redelivery.")]
	private partial void LogDeliveryLost(string transportName, string deliveryId);

}
