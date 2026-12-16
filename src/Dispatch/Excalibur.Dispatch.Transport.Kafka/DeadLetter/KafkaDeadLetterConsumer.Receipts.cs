// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Runtime.ExceptionServices;

using Confluent.Kafka;

using Microsoft.Extensions.Options;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Kafka;

internal sealed partial class KafkaDeadLetterConsumer
{
	private const string ReceiptMetadataKey = "kafka_dlq_receipt";
	private const long RecordCharge = 512;
	private const long HeaderCharge = 64;
	private readonly KafkaPartitionProgress _progress = new();
	private readonly Dictionary<(TopicPartition Partition, long Offset), StoredRecord> _records = [];
	private readonly Dictionary<string, Receipt> _receipts = new(StringComparer.Ordinal);
	private readonly LinkedList<StoredRecord> _order = [];
	private readonly HashSet<TopicPartition> _assigned = [];
	private readonly Dictionary<TopicPartition, CommitRequest> _pending = [];
	private readonly ReplayLimits _limits;
	private long _retainedBytes;
	private bool _retryOnly;
	private bool _retryInvalidated;
	private bool _retiring;
	private bool _unsubscribeRequested;
	private bool _commitInProgress;

	// A captured outcome owns no raw snapshot. Confirmed outcomes survive map pruning without retaining
	// an uncharged payload. This evidence is internal; mutable DTO coordinates alone never authorize it.
	internal sealed class Receipt(TopicPartition partition, long offset, long generation, string token)
	{
		internal TopicPartition Partition { get; } = partition;
		internal long Offset { get; } = offset;
		internal long Generation { get; } = generation;
		internal string Token { get; } = token;
		internal bool Terminal { get; set; }
		internal bool Confirmed { get; set; }
		internal bool Invalidated { get; set; }
	}

	private sealed class StoredRecord(Receipt receipt, long charge)
	{
		internal Receipt Receipt { get; } = receipt;
		internal long Charge { get; set; } = charge;
		internal KafkaConsumeResult? Snapshot { get; set; }
		internal ReplayFault Fault { get; set; } = ReplayFault.Unavailable;
	}

	private sealed class ReplayLimits(KafkaDeadLetterOptions options)
	{
		internal int Records { get; } = options.MaxTrackedRecords;
		internal long Bytes { get; } = options.MaxRetainedBytes;
		internal int RecordBytes { get; } = options.MaxRetainedRecordBytes;
		internal TimeSpan Timeout { get; } = options.ConsumeTimeout;
	}

	private readonly record struct CommitRequest(long Position, long Generation);
	private enum ReplayFault { None, Unavailable, Oversized, Malformed, Overflow, NativeDecode }

	private static KafkaDeadLetterOptions GetValidatedOptions(IOptions<KafkaDeadLetterOptions> options)
	{
		ArgumentNullException.ThrowIfNull(options);
		var value = options.Value;
		var validation = new KafkaDeadLetterOptionsValidator().Validate(Microsoft.Extensions.Options.Options.DefaultName, value);
		if (validation.Failed)
		{
			throw new OptionsValidationException(Microsoft.Extensions.Options.Options.DefaultName, typeof(KafkaDeadLetterOptions), validation.Failures);
		}
		return value;
	}

	internal Receipt? CaptureReceipt(DeadLetterMessage message)
	{
		lock (_progress.OperationGate)
		{
			if (_disposed || message is null || message.Metadata is null
				|| !message.Metadata.TryGetValue(ReceiptMetadataKey, out var token)
				|| !_receipts.TryGetValue(token, out var receipt)
				|| receipt.Invalidated
				|| !TryGetPosition(message, out var partition, out var offset)
				|| !receipt.Partition.Equals(partition) || receipt.Offset != offset)
			{
				return null;
			}
			return receipt;
		}
	}

	internal void MarkTerminal(Receipt? receipt)
	{
		lock (_progress.OperationGate)
		{
			if (receipt is null || _disposed || _retryOnly || _retiring || _commitInProgress
				|| receipt.Invalidated || receipt.Confirmed || !_assigned.Contains(receipt.Partition)
				|| !_progress.IsCurrentGeneration(receipt.Partition, receipt.Generation))
			{
				return;
			}
			receipt.Terminal = true;
			if (_progress.SettleTerminal(receipt.Partition, receipt.Offset, receipt.Generation, out var position)
				== KafkaTerminalSettlementOutcome.CommitRequired)
			{
				_pending[receipt.Partition] = new CommitRequest(position, receipt.Generation);
			}
		}
	}

	internal Exception? CommitPending()
	{
		lock (_progress.OperationGate)
		{
			if (_disposed || _retiring || _retryOnly || _commitInProgress)
			{
				return null;
			}
			return CommitRequests(new Dictionary<TopicPartition, CommitRequest>(_pending));
		}
	}

	private Exception? CommitRequests(Dictionary<TopicPartition, CommitRequest> requests)
	{
		if (requests.Count == 0)
		{
			return null;
		}
		if (requests.Any(pair => !_assigned.Contains(pair.Key)
			|| !_progress.IsCurrentGeneration(pair.Key, pair.Value.Generation)))
		{
			_retryOnly = true;
			_retryInvalidated = true;
			return new InvalidOperationException("The DLQ assignment changed before its prefix could be confirmed.");
		}

		_commitInProgress = true;
		try
		{
			_consumer.Commit(requests.Select(static pair =>
				new TopicPartitionOffset(pair.Key, new Offset(pair.Value.Position))).ToArray());
			Confirm(requests);
			if (_retryInvalidated)
			{
				_retryOnly = true;
				return new InvalidOperationException("The DLQ assignment changed during prefix confirmation.");
			}
			return null;
		}
		catch (TopicPartitionOffsetException exception)
		{
			// Aggregate failure can contain positively confirmed partitions. Only exact requested
			// constituents are evidence; unknown or mismatched results do not authorize pruning.
			var confirmed = new Dictionary<TopicPartition, CommitRequest>();
			foreach (var outcome in exception.Results)
			{
				if (!outcome.Error.IsError && requests.TryGetValue(outcome.TopicPartition, out var request)
					&& outcome.Offset.Value == request.Position)
				{
					confirmed[outcome.TopicPartition] = request;
				}
			}
			Confirm(confirmed);
			_retryOnly = true;
			return exception;
		}
		catch (Exception exception)
		{
			_retryOnly = true;
			return exception;
		}
		finally
		{
			_commitInProgress = false;
		}
	}

	private void Confirm(Dictionary<TopicPartition, CommitRequest> confirmed)
	{
		foreach (var pair in confirmed)
		{
			if (!_progress.IsCurrentGeneration(pair.Key, pair.Value.Generation) || _retiring)
			{
				_retryOnly = true;
				_retryInvalidated = true;
				continue;
			}
			_progress.OnCommitted(pair.Key, pair.Value.Position, pair.Value.Generation);
			if (_pending.TryGetValue(pair.Key, out var pending) && pending == pair.Value)
			{
				_ = _pending.Remove(pair.Key);
			}
		}

		// One ledger pass per batch confirmation, not one scan per candidate (O(n + partitions)).
		for (var node = _order.First; node is not null;)
		{
			var next = node.Next;
			var receipt = node.Value.Receipt;
			if (receipt.Terminal && !receipt.Invalidated
				&& confirmed.TryGetValue(receipt.Partition, out var request)
				&& receipt.Generation == request.Generation && receipt.Offset < request.Position
				&& _progress.IsCurrentGeneration(receipt.Partition, receipt.Generation) && !_retiring)
			{
				receipt.Confirmed = true;
				RemoveRecord(node);
			}
			node = next;
		}
	}

	internal void OnPartitionsAssigned(IReadOnlyList<TopicPartition> partitions)
	{
		lock (_progress.OperationGate)
		{
			// The SDK applies its new assignment AFTER this callback. Do not inspect Assignment here.
			InvalidateRecords(partitions, retainSnapshots: _retiring);
			_progress.OnPartitionsAssigned(partitions);
			foreach (var partition in partitions)
			{
				_ = _assigned.Add(partition);
			}
		}
	}

	internal void OnPartitionsRevoked(IReadOnlyList<TopicPartition> partitions, bool lost)
	{
		lock (_progress.OperationGate)
		{
			if (!lost && !_retiring && !_retryOnly && !_commitInProgress)
			{
				var requested = new Dictionary<TopicPartition, CommitRequest>();
				foreach (var partition in partitions)
				{
					if (_pending.TryGetValue(partition, out var request))
					{
						requested[partition] = request;
					}
				}
				_ = CommitRequests(requested);
			}
			InvalidateRecords(partitions, retainSnapshots: _retiring);
			_progress.OnPartitionsRevoked(partitions);
			foreach (var partition in partitions)
			{
				_ = _assigned.Remove(partition);
			}
		}
	}

	private void InvalidateRecords(IEnumerable<TopicPartition> partitions, bool retainSnapshots)
	{
		var affected = partitions.ToHashSet();
		foreach (var partition in affected)
		{
			if ((_retryOnly || _commitInProgress) && _pending.ContainsKey(partition))
			{
				_retryInvalidated = true;
			}
			_ = _pending.Remove(partition);
		}
		for (var node = _order.First; node is not null;)
		{
			var next = node.Next;
			if (affected.Contains(node.Value.Receipt.Partition))
			{
				node.Value.Receipt.Invalidated = true;
				if (!retainSnapshots)
				{
					RemoveRecord(node);
				}
			}
			node = next;
		}
	}

	private void RemoveRecord(LinkedListNode<StoredRecord> node)
	{
		var record = node.Value;
		_ = _records.Remove((record.Receipt.Partition, record.Receipt.Offset));
		_ = _receipts.Remove(record.Receipt.Token);
		_retainedBytes -= record.Charge;
		_order.Remove(node);
	}

	private void RecoverIfNeeded(CancellationToken cancellationToken)
	{
		if (_retryOnly && !_retiring)
		{
			// Retry ONLY the already-earned immutable requests. No new terminal decision is admitted.
			var error = _retryInvalidated ? new InvalidOperationException("The DLQ assignment was invalidated.")
				: CommitRequests(new Dictionary<TopicPartition, CommitRequest>(_pending));
			if (error is null && !_retryInvalidated && _pending.Count == 0)
			{
				_retryOnly = false;
			}
			else
			{
				_retiring = true;
			}
		}
		if (!_retiring)
		{
			return;
		}
		if (!_unsubscribeRequested)
		{
			_consumer.Unsubscribe();
			_unsubscribeRequested = true;
		}

		// Unsubscribe requests revocation; it does not prove that the SDK has applied it. A resume
		// poll may first throw max-poll-exceeded, leaving this state/cache for the next public call.
		var started = Stopwatch.GetTimestamp();
		while (_consumer.Assignment.Count != 0)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var remaining = _limits.Timeout - Stopwatch.GetElapsedTime(started);
			if (remaining <= TimeSpan.Zero)
			{
				throw new TimeoutException("The DLQ consumer is still retiring its previous assignment; retry the operation.");
			}
			// No offset store/commit, no delivery and no publication are possible in this phase.
			// Discarding a returned old-tenure buffer cannot remove the broker's retained record.
			_ = _consumer.Consume(remaining);
		}

		InvalidateRecords(_order.Select(static record => record.Receipt.Partition).Distinct().ToArray(), retainSnapshots: false);
		_progress.OnPartitionsRevoked(_assigned);
		_assigned.Clear();
		_pending.Clear();
		_subscribedTopic = null;
		_retiring = false;
		_retryOnly = false;
		_retryInvalidated = false;
		_unsubscribeRequested = false;
		// The next Subscribe uses the SDK's documented assigned-callback Unset -> committed/Earliest
		// rule. It cannot resume the retired local fetch cursor. No extra callback RPC is needed.
	}

	private bool PrepareRead(string topic, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		cancellationToken.ThrowIfCancellationRequested();
		if (_subscribedTopic is not null && !string.Equals(_subscribedTopic, topic, StringComparison.Ordinal))
		{
			_retiring = true;
		}
		RecoverIfNeeded(cancellationToken);
		return EnsureSubscribed(topic);
	}

	private IReadOnlyList<DeadLetterMessage> ReadSnapshots(string topic, int maximum, CancellationToken cancellationToken)
	{
		var subscribed = false;
		var completed = false;
		try
		{
			lock (_progress.OperationGate)
			{
				subscribed = PrepareRead(topic, cancellationToken);
				var messages = new List<DeadLetterMessage>();
				var included = new HashSet<string>(StringComparer.Ordinal);
				foreach (var record in _order)
				{
					if (messages.Count >= maximum)
					{
						break;
					}
					cancellationToken.ThrowIfCancellationRequested();
					messages.Add(CreateMessage(record));
					_ = included.Add(record.Receipt.Token);
				}
				while (messages.Count < maximum && HasRecordCapacity())
				{
					cancellationToken.ThrowIfCancellationRequested();
					var raw = ConsumeNative(purge: false);
					if (raw is null || raw.IsPartitionEOF)
					{
						break;
					}
					var record = TrackPosition(raw.TopicPartition, raw.Offset.Value);
					if (record is null)
					{
						continue;
					}
					if (record.Fault == ReplayFault.Unavailable)
					{
						RetainSnapshot(record, raw);
					}
					cancellationToken.ThrowIfCancellationRequested();
					if (_retryOnly || _retiring)
					{
						throw new InvalidOperationException("The DLQ assignment requires recovery before another delivery.");
					}
					if (included.Add(record.Receipt.Token))
					{
						messages.Add(CreateMessage(record));
					}
				}
				completed = true;
				return messages;
			}
		}
		finally
		{
			// ILogger is user code: emit only after the native-operation gate has been released.
			if (subscribed)
			{
				LogObservedSubscription(topic, completed);
			}
		}
	}

	private bool HasRecordCapacity() =>
		_records.Count < _limits.Records && _retainedBytes <= _limits.Bytes - _limits.RecordBytes;

	private KafkaConsumeResult? ConsumeNative(bool purge)
	{
		try
		{
			return _consumer.Consume(_limits.Timeout);
		}
		catch (ConsumeException exception)
		{
			var raw = exception.ConsumerRecord;
			if (raw is not null && !raw.IsPartitionEOF && raw.Offset.Value >= 0)
			{
				var record = TrackPosition(raw.TopicPartition, raw.Offset.Value);
				if (record is not null)
				{
					record.Fault = ReplayFault.NativeDecode;
				}
				if (purge)
				{
					return new KafkaConsumeResult { Topic = raw.Topic, Partition = raw.Partition, Offset = raw.Offset };
				}
			}
			else if (exception.Error.Code is ErrorCode.Local_KeyDeserialization or ErrorCode.Local_ValueDeserialization)
			{
				// An unpositioned decoding failure cannot authorize any later cursor. Close the tenure.
				_retryOnly = true;
				_retryInvalidated = true;
			}
			throw;
		}
	}

	private StoredRecord? TrackPosition(TopicPartition partition, long offset)
	{
		if (offset < 0 || offset == long.MaxValue || !_assigned.Contains(partition))
		{
			_retryOnly = true;
			_retryInvalidated = true;
			throw new InvalidOperationException("The DLQ record has no usable current-assignment position.");
		}
		if (_records.TryGetValue((partition, offset), out var existing))
		{
			return existing;
		}
		var charge = checked(RecordCharge + (2L * partition.Topic.Length));
		if (charge > _limits.RecordBytes)
		{
			_retryOnly = true;
			_retryInvalidated = true;
			throw new InvalidOperationException("The DLQ position exceeds its retained-record budget.");
		}
		var decision = _progress.BeginDelivery(partition, offset);
		if (!decision.Deliver)
		{
			return null;
		}
		var receipt = new Receipt(partition, offset, decision.Generation, Guid.NewGuid().ToString("N"));
		var record = new StoredRecord(receipt, charge);
		_records.Add((partition, offset), record);
		_receipts.Add(receipt.Token, receipt);
		_ = _order.AddLast(record);
		_retainedBytes = checked(_retainedBytes + charge);
		return record;
	}

	private void RetainSnapshot(StoredRecord record, KafkaConsumeResult raw)
	{
		if (raw.Message is null)
		{
			return;
		}
		long charge;
		try
		{
			charge = checked(RecordCharge + (2L * raw.Topic.Length) + (2L * (raw.Message.Key?.Length ?? 0))
				+ (raw.Message.Value?.LongLength ?? 0));
			if (raw.Message.Headers is not null)
			{
				foreach (var header in raw.Message.Headers)
				{
					charge = checked(charge + HeaderCharge + (2L * header.Key.Length) + (header.GetValueBytes()?.LongLength ?? 0));
				}
			}
		}
		catch (OverflowException)
		{
			record.Fault = ReplayFault.Oversized;
			return;
		}
		if (charge > _limits.RecordBytes)
		{
			record.Fault = ReplayFault.Oversized;
			return;
		}
		// Reservation happened before Consume. All mutable bytes are copied only after size admission.
		record.Snapshot = CloneRecord(raw);
		_retainedBytes = checked(_retainedBytes + charge - record.Charge);
		record.Charge = charge;
		record.Fault = ReplayFault.None;
	}

	private static KafkaConsumeResult CloneRecord(KafkaConsumeResult raw)
	{
		var headers = new Headers();
		if (raw.Message.Headers is not null)
		{
			foreach (var header in raw.Message.Headers)
			{
				headers.Add(header.Key, header.GetValueBytes()?.ToArray()!);
			}
		}
		return new KafkaConsumeResult
		{
			Topic = raw.Topic,
			Partition = raw.Partition,
			Offset = raw.Offset,
			Message = new Message<string, byte[]>
			{
				Key = raw.Message.Key,
				Value = raw.Message.Value?.ToArray()!,
				Headers = headers,
				Timestamp = raw.Message.Timestamp,
			},
		};
	}

	private DeadLetterMessage CreateMessage(StoredRecord record)
	{
		switch (record.Fault)
		{
			case ReplayFault.Oversized:
				throw new InvalidOperationException("The DLQ record exceeds MaxRetainedRecordBytes. Raise the configured limit or explicitly purge it.");
			case ReplayFault.Malformed:
				throw new FormatException("The retained DLQ record has malformed metadata.");
			case ReplayFault.Overflow:
				throw new OverflowException("The retained DLQ record has out-of-range metadata.");
			case ReplayFault.NativeDecode:
			case ReplayFault.Unavailable:
				throw new InvalidOperationException("The DLQ record could not be decoded and remains owed until explicit purge.");
			case ReplayFault.None:
				break;
			default:
				throw new InvalidOperationException("Unknown DLQ replay state.");
		}
		try
		{
			var message = ConvertToDeadLetterMessage(CloneRecord(record.Snapshot!));
			message.Metadata[ReceiptMetadataKey] = record.Receipt.Token;
			return message;
		}
		catch (FormatException)
		{
			RetainFault(record, ReplayFault.Malformed);
			throw;
		}
		catch (OverflowException)
		{
			RetainFault(record, ReplayFault.Overflow);
			throw;
		}
	}

	private void RetainFault(StoredRecord record, ReplayFault fault)
	{
		record.Snapshot = null;
		record.Fault = fault;
		var charge = checked(RecordCharge + (2L * record.Receipt.Partition.Topic.Length));
		_retainedBytes -= record.Charge - charge;
		record.Charge = charge;
	}

	internal int Purge(string topic, CancellationToken cancellationToken)
	{
		var subscribed = false;
		var completed = false;
		try
		{
			lock (_progress.OperationGate)
			{
				subscribed = PrepareRead(topic, cancellationToken);
				var total = 0;
				while (true)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var batch = _order.Select(static record => record.Receipt).ToList();
					foreach (var receipt in batch)
					{
						MarkTerminal(receipt);
					}
					var exhausted = false;
					while (batch.Count < 500 && HasRecordCapacity())
					{
						cancellationToken.ThrowIfCancellationRequested();
						var raw = ConsumeNative(purge: true);
						if (raw is null || raw.IsPartitionEOF)
						{
							exhausted = true;
							break;
						}
						var record = TrackPosition(raw.TopicPartition, raw.Offset.Value);
						if (record is null)
						{
							continue;
						}
						if (!record.Receipt.Terminal)
						{
							MarkTerminal(record.Receipt);
							batch.Add(record.Receipt);
						}
					}
					if (CommitPending() is { } error)
					{
						ExceptionDispatchInfo.Throw(error);
					}
					if (batch.Any(static receipt => !receipt.Confirmed))
					{
						throw new InvalidOperationException("DLQ purge could not confirm removal of every selected record.");
					}
					total = checked(total + batch.Count);
					if (exhausted || batch.Count == 0)
					{
						completed = true;
						return total;
					}
				}
			}
		}
		finally
		{
			// ILogger is user code: emit only after the native-operation gate has been released.
			if (subscribed)
			{
				LogObservedSubscription(topic, completed);
			}
		}
	}
}
