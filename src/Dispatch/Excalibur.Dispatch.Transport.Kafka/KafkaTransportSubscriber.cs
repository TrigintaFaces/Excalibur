// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Decorators;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Kafka implementation of <see cref="ITransportSubscriber"/>.
/// Uses Confluent.Kafka's <see cref="IConsumer{TKey,TValue}"/> for push-based message delivery
/// via a consume loop.
/// </summary>
/// <remarks>
/// <para>
/// The consumer poll loop calls <see cref="IConsumer{TKey,TValue}.Consume(TimeSpan)"/> and invokes the
/// handler callback for each received message. Message settlement is determined by the returned <see cref="MessageAction"/>:
/// </para>
/// <list type="bullet">
/// <item><see cref="MessageAction.Acknowledge"/> commits the offset (auto-commit or explicit).</item>
/// <item><see cref="MessageAction.Reject"/> copies the record to the dead-letter destination and then advances; with no
/// destination, or when the copy fails, the record is kept and redelivered.</item>
/// <item><see cref="MessageAction.Requeue"/> seeks back to the current offset for redelivery.</item>
/// </list>
/// <para>
/// A handler that <em>throws</em> reaches no decision, so the message is sought back for redelivery
/// exactly as <see cref="MessageAction.Requeue"/> would — never left in place. Kafka offsets are
/// positional, so a message left unsettled is not merely delayed: the next settled message commits a
/// position past it and it is never redelivered. Consumers should therefore expect a throwing handler
/// to see the same message again, and must route poison messages through a terminal
/// <see cref="MessageAction.Reject"/> rather than by throwing.
/// </para>
/// <para>
/// This is the direct-use API: handlers run on the poll loop, one record at a time, and the consumer does not poll
/// while a handler runs. A consumer that does not poll within <c>max.poll.interval.ms</c> is removed from its group and
/// its partitions' records run on another member, so handlers must finish inside that interval. Each invocation's
/// token is cancelled at a budget below it (90% when registered by the transport), and a handler that outlives the
/// budget is treated as lost even if it returns: its record is not committed, it is sought back at once (no redelivery
/// backoff, which would carry the consumer past the interval), and the overrun is logged and counted. For handlers that can run longer, use the inbound pump, which runs them off the poll loop.
/// </para>
/// <para>
/// Provider-specific data is stored in <see cref="TransportReceivedMessage.ProviderData"/>:
/// <c>"kafka.partition"</c>, <c>"kafka.offset"</c>, and <c>"kafka.topic"</c>.
/// </para>
/// </remarks>
internal sealed partial class KafkaTransportSubscriber : ITransportSubscriber
{
	private readonly KafkaConsumerSession _session;
	private readonly KafkaReceiveLifetime _lifetime;
	private readonly bool _ownsSession;
	private readonly ILogger _logger;
	private readonly int? _maxPayloadBytes;
	private readonly bool _decodeConfluentFraming;
	private readonly KafkaPartitionProgress _progress;
	private readonly KafkaPoisonRecordRouter _poison;
	private readonly TimeProvider _timeProvider;
	private readonly TimeSpan? _handlerBudget;
	private readonly Counter<long>? _budgetExceeded;
	private const string HandlerBudgetExceededMetric = "dispatch.transport.messages.handler_budget_exceeded";
	private static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(100);

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaTransportSubscriber"/> class.
	/// </summary>
	/// <param name="consumer">The Kafka consumer instance.</param>
	/// <param name="source">The source topic name.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound-payload length, in bytes, enforced before the body is materialized, or
	/// <see langword="null"/> to opt out (unbounded). Defaults to 4 MiB.
	/// </param>
	/// <param name="decodeConfluentFraming">
	/// When <see langword="true"/> (a Confluent Schema Registry-configured transport), a Confluent-framed
	/// inbound payload (magic byte + schema id) has its 5-byte header stripped so the downstream deserializer
	/// receives the raw payload. The .NET message type is carried in the <c>message-type</c> header, so the
	/// schema id itself is not needed to deserialize. Non-framed payloads are passed through untouched.
	/// </param>
	/// <param name="progress">
	/// The partition progress tracker shared with the consumer's rebalance handlers. Settlements go through
	/// it so the committed offset is the lowest offset still owed and never passes a message that
	/// has not reached a decision. Defaults to a private tracker when none is supplied.
	/// </param>
	/// <param name="poison">
	/// Where a record that cannot become a message is sent before its offset is settled. When it is
	/// <see langword="null"/> such a record is discarded with an Error log.
	/// </param>
	/// <param name="timeProvider">The clock that paces redeliveries. Defaults to the system clock.</param>
	/// <param name="handlerBudget">
	/// How long one handler invocation may run, kept below <c>max.poll.interval.ms</c>; <see langword="null"/> for no
	/// budget.
	/// </param>
	/// <param name="meter">The meter that counts handlers outliving the budget, or <see langword="null"/>.</param>
	public KafkaTransportSubscriber(
		IConsumer<string, byte[]> consumer,
		string source,
		ILogger<KafkaTransportSubscriber> logger,
		int? maxPayloadBytes = PayloadSizeGuard.DefaultMaxPayloadBytes,
		bool decodeConfluentFraming = false,
		KafkaPartitionProgress? progress = null,
		KafkaPoisonRecordRouter? poison = null,
		TimeProvider? timeProvider = null,
		TimeSpan? handlerBudget = null,
		Meter? meter = null)
		: this(KafkaConsumerSession.Own(consumer, source, logger, progress), source, logger,
			maxPayloadBytes, decodeConfluentFraming, poison, timeProvider, handlerBudget, meter, ownsSession: true)
	{
	}

	private KafkaTransportSubscriber(
		KafkaConsumerSession session,
		string source,
		ILogger<KafkaTransportSubscriber> logger,
		int? maxPayloadBytes,
		bool decodeConfluentFraming,
		KafkaPoisonRecordRouter? poison,
		TimeProvider? timeProvider,
		TimeSpan? handlerBudget,
		Meter? meter,
		bool ownsSession)
	{
		_session = session ?? throw new ArgumentNullException(nameof(session));
		Source = source ?? throw new ArgumentNullException(nameof(source));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_lifetime = new KafkaReceiveLifetime(logger, source);
		_ownsSession = ownsSession;
		_maxPayloadBytes = maxPayloadBytes;
		_decodeConfluentFraming = decodeConfluentFraming;
		_progress = session.Progress;
		_poison = poison ?? new KafkaPoisonRecordRouter(deadLetter: null, meter: null, Source, _logger);
		_timeProvider = timeProvider ?? TimeProvider.System;
		_handlerBudget = handlerBudget;
		_budgetExceeded = meter?.CreateCounter<long>(
			HandlerBudgetExceededMetric, "{messages}", "Handlers that outlived the poll-interval budget; their records were not committed");
	}

	internal static KafkaTransportSubscriber CreateShared(
		KafkaConsumerSession session,
		string source,
		ILogger<KafkaTransportSubscriber> logger,
		int? maxPayloadBytes,
		bool decodeConfluentFraming,
		KafkaPoisonRecordRouter poison,
		TimeSpan handlerBudget,
		Meter meter) =>
		new(session, source, logger, maxPayloadBytes, decodeConfluentFraming, poison,
			timeProvider: null, handlerBudget, meter, ownsSession: false);

	/// <summary>
	/// Materializes the transport body, stripping Confluent Schema Registry framing when this transport is
	/// schema-registry-configured and the payload carries the Confluent wire-format header.
	/// </summary>
	private byte[] MaterializeBody(byte[]? value)
	{
		if (value is null || value.Length == 0)
		{
			return [];
		}

		if (_decodeConfluentFraming && ConfluentWireFormat.TryReadSchemaId(value, out _))
		{
			return ConfluentWireFormat.GetPayload(value).ToArray();
		}

		return value;
	}

	/// <inheritdoc />
	public string Source { get; }

	/// <inheritdoc />
	public async Task SubscribeAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(handler);
		using var localOperation = _lifetime.Enter();
		var initialized = false;
		try
		{
			using var sharedOperation = _session.EnterOperation();
			_session.EnsureSubscribed();
			initialized = true;
			await SubscribeCoreAsync(handler, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// Only a directly constructed subscriber owns its private consumer session.
			// Release the shared operation before asking that session to drain.
			if (_ownsSession && initialized)
			{
				await _session.CloseAsync().ConfigureAwait(false);
			}
		}
	}

	private async Task SubscribeCoreAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		CancellationToken cancellationToken)
	{
		using var loop = CancellationTokenSource.CreateLinkedTokenSource(
			cancellationToken, _lifetime.StoppingToken, _session.StoppingToken);
		cancellationToken = loop.Token;

		// Loop cancellation stops polling gracefully. Explicit disposal also reaches entered work.
		using var messageProcessingCts = CancellationTokenSource.CreateLinkedTokenSource(
			_lifetime.StoppingToken, _session.StoppingToken);

		// One budget source per subscription, re-armed per handler and replaced only once it has fired.
		CancellationTokenSource? budgetCts = null;
		global::Confluent.Kafka.ConsumeResult<string, byte[]>? unfinished = null;
		long unfinishedGeneration = 0;

		LogSubscriptionStarted(Source);

		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				global::Confluent.Kafka.ConsumeResult<string, byte[]>? consumeResult;
				KafkaDeliveryDecision decision;
				long generation;
				lock (_progress.OperationGate)
				{
					if (cancellationToken.IsCancellationRequested)
					{
						break;
					}
					try
					{
						consumeResult = _session.Consume(PollTimeout);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						break;
					}

					if (consumeResult?.Message == null)
					{
						continue;
					}

					// A seek-back replays every offset from the seek point, not only the one that was requeued. An
					// offset that already reached a decision must not be handed to the handler a second time.
					decision = _progress.BeginDelivery(consumeResult.TopicPartition, consumeResult.Offset.Value);
					if (decision.AbandonedOffset is { } abandoned)
					{
						LogOwedOffsetAbandoned(Source, consumeResult.Partition.Value, abandoned);
					}

					if (decision.SeekTo is { } seekTo)
					{
						// The fetch position passed an owed offset: a seek back was lost or overtaken. Seek again before
						// fetching further. A seek that throws here is asked for again by the next fetch.
						LogOwedOffsetReseek(Source, consumeResult.Partition.Value, seekTo);
						try
						{
							_session.Seek(new TopicPartitionOffset(consumeResult.TopicPartition, new Offset(seekTo)));

							// Reported only once the seek returned: the binding waits for it and throws on any failure.
							_progress.NoteSeekIssued(consumeResult.TopicPartition, seekTo);
						}
						catch (KafkaException ex)
						{
							LogRedeliverySeekFailed(consumeResult.TopicPartitionOffset.ToString(), Source, ex);
						}

						continue;
					}

					generation = decision.Generation;
					if (!decision.Deliver)
					{
						continue;
					}

					unfinished = consumeResult;
					unfinishedGeneration = generation;
				}

				TransportReceivedMessage received;
				try
				{
					received = ConvertToReceivedMessage(consumeResult);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					if (ex is PayloadTooLargeException)
					{
						LogPayloadTooLargeRejected(Source, consumeResult.Message.Value?.Length ?? 0, ex);
					}
					else
					{
						LogConversionFailed(Source, consumeResult.Partition.Value, consumeResult.Offset.Value, ex);
					}

					await RoutePoisonRecordAsync(consumeResult, generation, ex, messageProcessingCts.Token).ConfigureAwait(false);
					unfinished = null;
					continue;
				}

				LogMessageReceived(received.DeliveryId, Source);

				CancellationTokenSource? handlerStopping = null;
				try
				{
					var handlerToken = messageProcessingCts.Token;
					if (_handlerBudget is { } budget)
					{
						budgetCts ??= new CancellationTokenSource(Timeout.InfiniteTimeSpan, _timeProvider);
						// SDK 10.0.404 reports CA2000 here despite this dedicated local's unconditional finally below.
#pragma warning disable CA2000
						handlerStopping = CancellationTokenSource.CreateLinkedTokenSource(messageProcessingCts.Token, budgetCts.Token);
#pragma warning restore CA2000
						budgetCts.CancelAfter(budget);
						handlerToken = handlerStopping.Token;
					}

					MessageAction action;
					try
					{
						action = await handler(received, handlerToken).ConfigureAwait(false);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						// Only this loop's cancellation or explicit disposal ends it. A handler that cancels work on a token it
						// owns -- a per-attempt timeout, an HTTP client's own deadline -- throws an
						// OperationCanceledException carrying THAT token, which says nothing about whether the
						// subscription should stop. Testing the exception's own token instead ended the whole
						// subscription silently on a routine handler timeout, leaving the message neither settled
						// nor redelivered. Every other cancellation falls through to the handler-failure branch
						// below and is sought back, because a handler that did not finish reached no decision.
						break;
					}
					catch (Exception ex)
					{
						// A throwing handler reached no decision, so the message must go back — not forward.
						// Leaving it here would settle nothing AND redeliver nothing, and because Kafka offsets
						// are positional the next message's commit would name a position past this one and
						// subsume it. Seeking is the same mechanism the Requeue branch uses, and it is what every
						// other transport does in this position (abandon, nack, or reset the visibility timeout).
						var lost = EndBudget(ref budgetCts);
						if (lost)
						{
							RecordBudgetExceeded(received.DeliveryId);
						}
						else
						{
							LogError(received.DeliveryId, Source, ex);
						}

						await RedeliverAsync(received.DeliveryId, consumeResult, generation, pace: !lost, cancellationToken).ConfigureAwait(false);
						unfinished = null;
						continue;
					}

					// A handler that outlived its budget may have run past max.poll.interval.ms, after which the consumer
					// was evicted and the partition's records run on another member. Its decision is not trusted: the
					// record is not committed, and it goes back as a failed handler's would, where the generation check
					// refuses the seek if the partition has already moved. It goes back at once: the handler has used the
					// budget, and a backoff on the poll loop as well would carry the consumer past max.poll.interval.ms.
					if (EndBudget(ref budgetCts))
					{
						RecordBudgetExceeded(received.DeliveryId);
						await RedeliverAsync(received.DeliveryId, consumeResult, generation, pace: false, cancellationToken).ConfigureAwait(false);
						unfinished = null;
						continue;
					}

					// The handler reached a decision, so everything below is settlement, not handling. A failure
					// here must not be treated as a failed handler: the work is done, and seeking back would run it a
					// second time in this process on top of whatever the broker redelivers.
					if (action == MessageAction.Reject && !await TryDeadLetterRejectedAsync(received, consumeResult, generation, messageProcessingCts.Token).ConfigureAwait(false))
					{
						unfinished = null;
						continue;
					}

					if (action == MessageAction.Requeue)
					{
						await PaceRedeliveryAsync(cancellationToken).ConfigureAwait(false);
					}

					// A trusted terminal decision is never requeued by shutdown, even if its native commit is ambiguous.
					if (action is MessageAction.Acknowledge or MessageAction.Reject)
					{
						unfinished = null;
					}
					Settle(action, received, consumeResult, generation);
					unfinished = null;
				}
				finally
				{
					handlerStopping?.Dispose();
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// Explicit stop can cancel asynchronous poison/dead-letter work as well as a handler.
		}
		catch (Exception exception)
		{
			try
			{
				LogError("subscription", Source, exception);
			}
			catch (Exception)
			{
				// Preserve the original operational failure when reporting it also fails.
			}
			throw;
		}
		finally
		{
			budgetCts?.Dispose();
			if (unfinished is not null)
			{
				try
				{
					// The awaited work has ended. Record redelivery before the fallible native seek.
					SeekBackForRedelivery(unfinished, unfinishedGeneration);
				}
				catch (Exception exception)
				{
					try
					{
						LogRedeliverySeekFailed(unfinished.TopicPartitionOffset.ToString(), Source, exception);
					}
					catch (Exception)
					{
						// Continue cancellation cleanup without replacing the original subscription failure.
					}
				}
			}
			try
			{
				await messageProcessingCts.CancelAsync().ConfigureAwait(false);
			}
			catch (Exception exception)
			{
				try
				{
					LogError("subscription cancellation", Source, exception);
				}
				catch (Exception)
				{
					// A callback diagnostic must not replace the original subscription failure.
				}
			}
			try
			{
				LogSubscriptionStopped(Source);
			}
			catch (Exception)
			{
				// The original result remains observable after shutdown diagnostics fail.
			}
		}
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IConsumer<string, byte[]>))
		{
			return _session.GetService(serviceType);
		}

		return null;
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		await _lifetime.DisposeAsync().ConfigureAwait(false);
		if (_ownsSession)
		{
			await _session.DisposeAsync().ConfigureAwait(false);
		}
		try
		{
			LogDisposed(Source);
		}
		catch (Exception)
		{
			// Container disposal must continue to the shared session and native consumer.
		}
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Dead-letters a record that can never become a message, then settles it as terminal.
	/// </summary>
	/// <remarks>
	/// It never reaches a handler, so the dead-letter decorator never sees it; this takes the copy instead.
	/// It is settled only after the dead-letter write returns. A write that fails leaves it unsettled and
	/// seeks back, so it is redelivered and routed again rather than skipped.
	/// </remarks>
	private async Task RoutePoisonRecordAsync(
		global::Confluent.Kafka.ConsumeResult<string, byte[]> consumeResult,
		long generation,
		Exception reason,
		CancellationToken cancellationToken)
	{
		try
		{
			await _poison.RouteAsync(consumeResult, reason, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			try
			{
				SeekBackForRedelivery(consumeResult, generation);
			}
			catch (Exception seekEx)
			{
				// Still owed, so no commit can pass it; the next fetch past it asks for the seek again.
				LogRedeliverySeekFailed(consumeResult.TopicPartitionOffset.ToString(), Source, seekEx);
			}

			return;
		}

		_ = _session.SettleTerminal(consumeResult.TopicPartition, consumeResult.Offset.Value, generation);
	}

	/// <summary>
	/// The dead-letter half of a Reject: copies the record to the dead-letter destination before its offset may
	/// be settled. With no destination, or when the copy fails, the record is sought back and kept owed, because
	/// committing past it would declare it dealt with while no copy exists anywhere.
	/// </summary>
	/// <returns><see langword="true"/> when the record was copied and may now be settled as terminal.</returns>
	private async Task<bool> TryDeadLetterRejectedAsync(
		TransportReceivedMessage received,
		global::Confluent.Kafka.ConsumeResult<string, byte[]> consumeResult,
		long generation,
		CancellationToken cancellationToken)
	{
		if (DeadLetterCopyMarker.IsMarked(received))
		{
			// A dead-letter decorator composed over this subscriber already took the copy.
			return true;
		}

		try
		{
			if (!_poison.HasDeadLetterDestination)
			{
				LogRejectKept(received.DeliveryId, Source);
			}
			else
			{
				var reason = received.Properties.TryGetValue("error.message", out var error) ? error?.ToString() : null;
				await _poison.DeadLetterRejectedAsync(consumeResult, reason, cancellationToken).ConfigureAwait(false);
				return true;
			}
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			LogRejectDeadLetterFailed(received.DeliveryId, Source, ex);
		}

		try
		{
			await PaceRedeliveryAsync(cancellationToken).ConfigureAwait(false);
			SeekBackForRedelivery(consumeResult, generation);
		}
		catch (Exception seekEx) when (seekEx is not OperationCanceledException)
		{
			// Still owed, so no commit can pass it; it is redelivered when the partition moves or the consumer restarts.
			LogRedeliverySeekFailed(received.DeliveryId, Source, seekEx);
		}

		return false;
	}

	/// <summary>
	/// Waits the redelivery backoff before a record is sought back. Kafka keeps no delivery count, so this is
	/// the base delay; it stops a failing record from being replayed at poll speed. Ends early, without
	/// throwing, when the subscription is cancelled: the record stays owed either way.
	/// </summary>
	private async Task PaceRedeliveryAsync(CancellationToken cancellationToken)
	{
		try
		{
			await Task.Delay(RedeliveryBackoff.For(deliveryCount: null), _timeProvider, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
	}

	/// <summary>
	/// Carries out the decision a handler returned.
	/// </summary>
	/// <remarks>
	/// A settlement that throws after an acknowledgement or rejection leaves the outcome UNKNOWN in the sense of
	/// the transport settlement contract: the message was processed, and the broker may or may not redeliver
	/// it after a restart. The tracker keeps the position ahead of the last accepted commit, so the next
	/// settle on the partition commits it again; nothing is requeued, because the work is not owed.
	/// </remarks>
	/// <param name="action">The handler's decision.</param>
	/// <param name="received">The message the decision is about.</param>
	/// <param name="consumeResult">The consumed record the message came from.</param>
	/// <param name="generation">The assignment generation the message was delivered under.</param>
	private void Settle(
		MessageAction action,
		TransportReceivedMessage received,
		global::Confluent.Kafka.ConsumeResult<string, byte[]> consumeResult,
		long generation)
	{
		try
		{
			switch (action)
			{
				case MessageAction.Acknowledge:
					_ = _session.SettleTerminal(consumeResult.TopicPartition, consumeResult.Offset.Value, generation);
					LogMessageAcknowledged(received.DeliveryId, Source);
					break;

				case MessageAction.Reject:
					// Terminal, and reached only after the record was copied to the dead-letter destination.
					_ = _session.SettleTerminal(consumeResult.TopicPartition, consumeResult.Offset.Value, generation);
					LogMessageRejected(received.DeliveryId, Source);
					break;

				case MessageAction.Requeue:
					SeekBackForRedelivery(consumeResult, generation);
					LogMessageRequeued(received.DeliveryId, Source);
					break;
			}
		}
		catch (Exception ex) when (action is MessageAction.Requeue && ex is not OperationCanceledException)
		{
			LogRedeliverySeekFailed(received.DeliveryId, Source, ex);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// Any failure, not only a broker error: this used to sit inside the handler's catch-all, and a
			// disposed consumer or a store rejected locally must not end the subscription loop either.
			LogSettlementCommitFailed(received.DeliveryId, Source, ex);
		}
	}

	/// <summary>
	/// Disarms the handler budget and reports whether it fired. A source that cannot be reset -- it fired, or its
	/// timer is not the runtime's own (a custom <see cref="TimeProvider"/>) -- is replaced on the next record.
	/// </summary>
	private static bool EndBudget(ref CancellationTokenSource? budgetCts)
	{
		if (budgetCts is null)
		{
			return false;
		}

		var fired = budgetCts.IsCancellationRequested;
		if (!budgetCts.TryReset())
		{
			budgetCts.Dispose();
			budgetCts = null;
		}

		return fired;
	}

	private void RecordBudgetExceeded(string messageId)
	{
		LogHandlerBudgetExceeded(messageId, Source, _handlerBudget.GetValueOrDefault());
		_budgetExceeded?.Add(1, new KeyValuePair<string, object?>("source", Source));
	}

	/// <summary>
	/// Sends a record that reached no trusted decision back for redelivery, after the backoff when
	/// <paramref name="pace"/> is set.
	/// </summary>
	private async Task RedeliverAsync(
		string messageId,
		global::Confluent.Kafka.ConsumeResult<string, byte[]> consumeResult,
		long generation,
		bool pace,
		CancellationToken cancellationToken)
	{
		try
		{
			if (pace)
			{
				await PaceRedeliveryAsync(cancellationToken).ConfigureAwait(false);
			}

			SeekBackForRedelivery(consumeResult, generation);
			LogMessageRequeued(messageId, Source);
		}
		catch (Exception seekEx)
		{
			// Usually the partition was revoked while the handler ran, in which case the new owner resumes from the
			// last COMMITTED offset and redelivers this message anyway. Otherwise the offset is already recorded as
			// owed, so no commit can pass it; it is redelivered when the partition moves or the consumer restarts.
			// Logged, and it must not also kill the loop.
			LogRedeliverySeekFailed(messageId, Source, seekEx);
		}
	}

	/// <summary>
	/// Hands a message back for redelivery by seeking its partition to the earliest offset still owed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The seek goes through the progress tracker rather than straight to this message's offset. A bare
	/// seek would leave the offset recorded as in someone's hands, so the tracker would refuse the replay and
	/// the message would be dropped instead of redelivered. Requeuing it first moves it to the owed set, so
	/// the replay is admitted and the committed position still cannot pass it.
	/// </para>
	/// <para>
	/// The tracker declines in two cases, and neither seeks. When the partition's assignment has changed
	/// since this message was fetched, this consumer no longer owns it; the offset was never settled, so the
	/// partition's current owner resumes before it and the message is delivered again there. When the
	/// offset is not owed at all — already settled — there is nothing to redeliver.
	/// </para>
	/// </remarks>
	/// <param name="consumeResult">The message to redeliver.</param>
	/// <param name="generation">The assignment generation the message was delivered under.</param>
	private void SeekBackForRedelivery(global::Confluent.Kafka.ConsumeResult<string, byte[]> consumeResult, long generation)
	{
		lock (_progress.OperationGate)
		{
			if (_progress.TryRequeue(consumeResult.TopicPartition, consumeResult.Offset.Value, generation, out var seekOffset)
				== KafkaRequeueOutcome.Requeued)
			{
				_session.Seek(new TopicPartitionOffset(consumeResult.TopicPartition, new Offset(seekOffset)));
			}
		}
	}

	private TransportReceivedMessage ConvertToReceivedMessage(global::Confluent.Kafka.ConsumeResult<string, byte[]> consumeResult)
	{
		// Defense-in-depth DoS guard: reject an oversized payload BEFORE the body is materialized below.
		// Fail-closed — throws PayloadTooLargeException, which the consume loop catches to commit past
		// (skip) the poison message; it never truncates or silently drops.
		PayloadSizeGuard.EnsureWithinLimit(consumeResult.Message.Value?.Length ?? 0, _maxPayloadBytes);

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		if (consumeResult.Message.Headers is not null)
		{
			foreach (var header in consumeResult.Message.Headers)
			{
				// A Kafka header may legally carry a null value. It has nothing to convey, so it is skipped
				// rather than decoded; decoding it throws, and would make an ordinary message unreadable.
				if (header.GetValueBytes() is not { } value)
				{
					continue;
				}

				properties[header.Key] = Encoding.UTF8.GetString(value);
			}
		}

		var contentType = properties.TryGetValue("content-type", out var ct) ? ct as string : null;
		var messageType = properties.TryGetValue("message-type", out var mt) ? mt as string : null;
		var correlationId = properties.TryGetValue(OutboxHeaderNames.CorrelationId, out var ci) ? ci as string : null;
		var messageId = properties.TryGetValue("message-id", out var mi) ? mi as string : null;

		return new TransportReceivedMessage
		{
			// See the note in KafkaTransportReceiver.ConvertToReceivedMessage: the partition KEY is not a
			// fallback, because it is the entity id and is shared by every message for that entity. The
			// topic/partition/offset triple IS injective per record, so it is the honest fallback.
			DeliveryId = messageId ?? $"{consumeResult.Topic}:{consumeResult.Partition.Value}:{consumeResult.Offset.Value}",
			MessageId = messageId
				?? (properties.TryGetValue("ce_id", out var ceId) ? ceId as string : null)
				?? string.Create(CultureInfo.InvariantCulture, $"{consumeResult.Topic}:{consumeResult.Partition.Value}:{consumeResult.Offset.Value}"),
			Body = MaterializeBody(consumeResult.Message.Value),
			ContentType = contentType,
			MessageType = messageType,
			CorrelationId = correlationId,
			Source = consumeResult.Topic,
			PartitionKey = consumeResult.Message.Key,
			EnqueuedAt = consumeResult.Message.Timestamp.UtcDateTime != DateTime.MinValue
				? new DateTimeOffset(consumeResult.Message.Timestamp.UtcDateTime, TimeSpan.Zero)
				: DateTimeOffset.UtcNow,
			Properties = properties,
			ProviderData = new Dictionary<string, object>
			{
				[TransportOrderingMetadata.KafkaPartitionKey] = consumeResult.Partition.Value,
				[TransportOrderingMetadata.KafkaOffsetKey] = consumeResult.Offset.Value,
				["kafka.topic"] = consumeResult.Topic,
			},
		};
	}

	[LoggerMessage(KafkaEventId.TransportSubscriberStarted, LogLevel.Information,
		"Kafka transport subscriber: subscription started for {Source}")]
	private partial void LogSubscriptionStarted(string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberMessageReceived, LogLevel.Debug,
		"Kafka transport subscriber: message {MessageId} received from {Source}")]
	private partial void LogMessageReceived(string messageId, string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberMessageAcknowledged, LogLevel.Debug,
		"Kafka transport subscriber: message {MessageId} acknowledged from {Source}")]
	private partial void LogMessageAcknowledged(string messageId, string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberMessageRejected, LogLevel.Warning,
		"Kafka transport subscriber: message {MessageId} rejected from {Source}")]
	private partial void LogMessageRejected(string messageId, string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberMessageRequeued, LogLevel.Debug,
		"Kafka transport subscriber: message {MessageId} requeued (seek back) from {Source}")]
	private partial void LogMessageRequeued(string messageId, string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberHandlerBudgetExceeded, LogLevel.Warning,
		"Kafka transport subscriber: the handler for message {MessageId} from {Source} ran past its {Budget} budget, which is kept below max.poll.interval.ms; its record was not committed and is redelivered. Use the inbound pump for handlers that can run that long.")]
	private partial void LogHandlerBudgetExceeded(string messageId, string source, TimeSpan budget);

	[LoggerMessage(KafkaEventId.TransportSubscriberError, LogLevel.Error,
		"Kafka transport subscriber: error processing message {MessageId} from {Source}")]
	private partial void LogError(string messageId, string source, Exception exception);

	[LoggerMessage(KafkaEventId.TransportSubscriberRedeliverySeekFailed, LogLevel.Warning,
		"Kafka transport subscriber: could not seek back to redeliver message {MessageId} from {Source}; it stays owed, so no commit passes it, and it is redelivered when the partition is reassigned or the consumer restarts.")]
	private partial void LogRedeliverySeekFailed(string messageId, string source, Exception exception);

	[LoggerMessage(KafkaEventId.TransportSubscriberSettlementCommitFailed, LogLevel.Warning,
		"Kafka transport subscriber: message {MessageId} from {Source} was handled but settling its offset failed; the next settle on the partition commits the position again, and a restart before then may redeliver it.")]
	private partial void LogSettlementCommitFailed(string messageId, string source, Exception exception);

	[LoggerMessage(KafkaEventId.TransportSubscriberStopped, LogLevel.Information,
		"Kafka transport subscriber: subscription stopped for {Source}")]
	private partial void LogSubscriptionStopped(string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberDisposed, LogLevel.Debug,
		"Kafka transport subscriber disposed for {Source}")]
	private partial void LogDisposed(string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberOwedOffsetReseek, LogLevel.Warning,
		"Kafka transport subscriber: sought {Source} partition {Partition} back to offset {Offset}, which is owed a redelivery the fetch position had passed.")]
	private partial void LogOwedOffsetReseek(string source, int partition, long offset);

	[LoggerMessage(KafkaEventId.TransportSubscriberOwedOffsetAbandoned, LogLevel.Warning,
		"Kafka transport subscriber: released owed offset {Offset} on {Source} partition {Partition}; two seeks back to it each returned a later record, so it no longer exists in the log (removed by compaction) and cannot be redelivered.")]
	private partial void LogOwedOffsetAbandoned(string source, int partition, long offset);

	[LoggerMessage(KafkaEventId.TransportSubscriberConversionFailed, LogLevel.Error,
		"Kafka transport subscriber: could not convert the record at {Source} partition {Partition} offset {Offset} into a message.")]
	private partial void LogConversionFailed(string source, int partition, long offset, Exception exception);

	[LoggerMessage(KafkaEventId.TransportSubscriberPayloadTooLarge, LogLevel.Warning,
		"Kafka transport subscriber: rejected an oversized inbound payload ({PayloadBytes} bytes) from {Source} before materialization.")]
	private partial void LogPayloadTooLargeRejected(string source, int payloadBytes, Exception exception);

	[LoggerMessage(KafkaEventId.TransportSubscriberRejectKept, LogLevel.Error,
		"Kafka transport subscriber: message {MessageId} on {Source} was rejected, but no dead-letter destination is configured; it is kept and will be redelivered rather than discarded.")]
	private partial void LogRejectKept(string messageId, string source);

	[LoggerMessage(KafkaEventId.TransportSubscriberRejectDeadLetterFailed, LogLevel.Error,
		"Kafka transport subscriber: message {MessageId} on {Source} was rejected, but copying it to the dead-letter destination failed; it is kept and will be redelivered.")]
	private partial void LogRejectDeadLetterFailed(string messageId, string source, Exception exception);
}
