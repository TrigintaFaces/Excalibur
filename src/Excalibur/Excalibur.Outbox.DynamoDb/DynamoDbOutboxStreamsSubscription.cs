// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;
using Amazon.DynamoDBv2;

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;

namespace Excalibur.Outbox.DynamoDb;

/// <summary>
/// DynamoDB Streams subscription specialized for outbox messages.
/// </summary>
/// <remarks>
/// <para>
/// Delivers each unpublished message when it is inserted, and again whenever its item is modified while
/// still unpublished (for example when a failed send is recorded with <c>IncrementRetryCountAsync</c>).
/// A published message is not delivered.
/// </para>
/// <para>
/// This is a notification feed, not a delivery guarantee. On the default options each shard is read from
/// its start, so a message stored before the subscription started is delivered while the stream still
/// retains its record — DynamoDB Streams limits that to 24 hours, and a record older than the window is
/// gone. Because nothing is persisted between runs, every start replays the retained window, so an
/// already-published message is handed to the caller again and the caller must tolerate that;
/// <see cref="ChangeFeedPosition.Now"/> reads each shard from its latest record instead, which
/// replays nothing and delivers nothing stored before the subscription started. A timestamp position and a
/// continuation position are both refused by name — DynamoDB Streams has no instant-based iterator, and
/// this subscription persists no per-shard position to resume from. The subscription holds no lease, so
/// two subscriptions over one table each deliver every message. A message whose send fails and whose item
/// is not modified afterwards is not delivered again; <c>GetPendingAsync</c> finds it.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
	"Maintainability",
	"CA1506:Avoid excessive class coupling",
	Justification = "Change feed implementations inherently couple with many SDK and abstraction types.")]
public sealed partial class DynamoDbOutboxStreamsSubscription : IChangeFeedSubscription<CloudOutboxMessage>
{
	private readonly IAmazonDynamoDB _client;
	private readonly IAmazonDynamoDBStreams _streamsClient;
	private readonly DynamoDbOutboxOptions _storeOptions;
	private readonly IChangeFeedOptions _options;
	private readonly ILogger _logger;
	private readonly CancellationTokenSource _cts = new();

	private string? _streamArn;
	private bool _isActive;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbOutboxStreamsSubscription"/> class.
	/// </summary>
	/// <param name="client">The DynamoDB client.</param>
	/// <param name="streamsClient">The DynamoDB Streams client.</param>
	/// <param name="storeOptions">
	/// The outbox store options. The table name and the key attribute names are read from here, so a
	/// table whose key attributes are named anything other than the defaults is read back correctly.
	/// </param>
	/// <param name="options">The change feed options.</param>
	/// <param name="logger">The logger.</param>
	public DynamoDbOutboxStreamsSubscription(
		IAmazonDynamoDB client,
		IAmazonDynamoDBStreams streamsClient,
		DynamoDbOutboxOptions storeOptions,
		IChangeFeedOptions options,
		ILogger logger)
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		_streamsClient = streamsClient ?? throw new ArgumentNullException(nameof(streamsClient));
		_storeOptions = storeOptions ?? throw new ArgumentNullException(nameof(storeOptions));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		SubscriptionId = $"outbox-streams-{storeOptions.TableName}-{Guid.NewGuid():N}";
	}

	/// <inheritdoc/>
	public string SubscriptionId { get; }

	/// <inheritdoc/>
	public bool IsActive => _isActive && !_disposed;

	/// <inheritdoc/>
	public string? CurrentContinuationToken { get; private set; }

	/// <inheritdoc/>
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		LogStarting(SubscriptionId);

		// Get stream ARN from table
		var describeResponse = await _client.DescribeTableAsync(_storeOptions.TableName, cancellationToken)
			.ConfigureAwait(false);
		_streamArn = describeResponse.Table.LatestStreamArn;

		if (string.IsNullOrEmpty(_streamArn))
		{
			throw new InvalidOperationException(
				$"Table '{_storeOptions.TableName}' does not have streams enabled.");
		}

		_isActive = true;
	}

	/// <inheritdoc/>
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		if (_disposed)
		{
			return;
		}

		LogStopping(SubscriptionId);
		_isActive = false;
		await _cts.CancelAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async IAsyncEnumerable<IChangeFeedEvent<CloudOutboxMessage>> ReadChangesAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		if (string.IsNullOrEmpty(_streamArn))
		{
			throw new InvalidOperationException("Subscription not started. Call StartAsync first.");
		}

		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
		var linkedToken = linkedCts.Token;

		var shardIterators = new Dictionary<string, string>(StringComparer.Ordinal);
		var retiredShards = new HashSet<string>(StringComparer.Ordinal);

		// Per shard: the sequence number of the last record read, and the position it was first opened at.
		// Together they are where to reopen the shard when its iterator expires.
		var lastRead = new Dictionary<string, string>(StringComparer.Ordinal);
		var openedAt = new Dictionary<string, ShardIteratorType>(StringComparer.Ordinal);
		var firstDiscovery = true;

		long sequenceNumber = 0;

		// NOT bounded by the shards that existed when it began. Shards close, that is how DynamoDB retires a
		// shard and opens its successors, so a set read once drains to empty in the ordinary course of
		// events. Ending there completes the consumer's await-foreach normally: no exception, no log, and a
		// push path that has silently stopped.
		while (_isActive && !linkedToken.IsCancellationRequested)
		{
			try
			{
				await DiscoverShardsAsync(shardIterators, retiredShards, lastRead, openedAt, firstDiscovery, linkedToken)
					.ConfigureAwait(false);
			}
			catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
			{
				yield break;
			}

			firstDiscovery = false;

			foreach (var shardId in shardIterators.Keys.ToList())
			{
				var iterator = shardIterators[shardId];
				if (string.IsNullOrEmpty(iterator))
				{
					_ = shardIterators.Remove(shardId);
					continue;
				}

				GetRecordsResponse? recordsResponse = null;
				try
				{
					var recordsRequest = new GetRecordsRequest { ShardIterator = iterator, Limit = _options.MaxBatchSize };

					recordsResponse = await _streamsClient.GetRecordsAsync(recordsRequest, linkedToken)
						.ConfigureAwait(false);
				}
				catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
				{
					yield break;
				}
				catch (ExpiredIteratorException)
				{
					// An iterator lapses after fifteen minutes unused; the shard is still open. Dropping it
					// here dropped the shard for good. The next discovery reopens it after the last record
					// read, or where it was first opened when nothing has been read from it.
					_ = shardIterators.Remove(shardId);
					continue;
				}

				// Update iterator for next call
				if (!string.IsNullOrEmpty(recordsResponse.NextShardIterator))
				{
					shardIterators[shardId] = recordsResponse.NextShardIterator;
				}
				else
				{
					// A null next-iterator is how DynamoDB reports a shard CLOSED and fully read. Remembered,
					// so discovery does not reopen it every poll and redeliver it; its successors carry on.
					_ = shardIterators.Remove(shardId);
					_ = retiredShards.Add(shardId);
				}

				if (recordsResponse.Records.Count == 0)
				{
					continue;
				}

				if (recordsResponse.Records[^1].Dynamodb?.SequenceNumber is { Length: > 0 } last)
				{
					lastRead[shardId] = last;
				}

				// Filter for unpublished messages only
				var unpublishedRecords = recordsResponse.Records
					.Where(IsUnpublishedWrite)
					.ToList();

				LogReceivedBatch(SubscriptionId, recordsResponse.Records.Count, unpublishedRecords.Count);

				if (unpublishedRecords.Count > 0)
				{
					CurrentContinuationToken = unpublishedRecords.Last().Dynamodb?.SequenceNumber;
				}

				foreach (var record in unpublishedRecords)
				{
					var image = record.Dynamodb?.NewImage;
					if (image == null)
					{
						continue;
					}

					var message = FromAttributeMap(image);
					var partitionKey = GetPartitionKeyFromRecord(record);
					var documentId = message.MessageId;

					yield return new DynamoDbOutboxStreamEvent(
						record.EventName.Value == "INSERT" ? ChangeFeedEventType.Created : ChangeFeedEventType.Updated,
						message,
						documentId,
						partitionKey,
						record.Dynamodb?.ApproximateCreationDateTime ?? DateTimeOffset.UtcNow,
						record.Dynamodb?.SequenceNumber ?? string.Empty,
						sequenceNumber++);
				}
			}

			// Wait before polling again
			if (_isActive && !linkedToken.IsCancellationRequested)
			{
				try
				{
					await Task.Delay(_options.PollingInterval, linkedToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
				{
					yield break;
				}
			}
		}
	}

	// Opens every shard the stream reports that is neither open nor read to its end. Run before every poll.
	private async Task DiscoverShardsAsync(
		Dictionary<string, string> shardIterators,
		HashSet<string> retiredShards,
		Dictionary<string, string> lastRead,
		Dictionary<string, ShardIteratorType> openedAt,
		bool first,
		CancellationToken cancellationToken)
	{
		var shards = new List<Shard>();
		string? startAfter = null;
		try
		{
			// DescribeStream pages; reading only the first page would never see the later shards.
			do
			{
				var response = await _streamsClient.DescribeStreamAsync(
					new DescribeStreamRequest { StreamArn = _streamArn, ExclusiveStartShardId = startAfter },
					cancellationToken).ConfigureAwait(false);

				// DISABLED is terminal: no shard will produce another record. Completing quietly would read
				// to the consumer exactly like an idle outbox.
				if (response.StreamDescription.StreamStatus == StreamStatus.DISABLED)
				{
					throw new InvalidOperationException(
						$"The DynamoDB stream for table '{_storeOptions.TableName}' is DISABLED; this subscription "
						+ "cannot deliver further messages. Re-enable streams on the table and start a new subscription.");
				}

				if (response.StreamDescription.Shards is { } page)
				{
					shards.AddRange(page);
				}

				var next = response.StreamDescription.LastEvaluatedShardId;
				startAfter = string.Equals(next, startAfter, StringComparison.Ordinal) ? null : next;
			}
			while (!string.IsNullOrEmpty(startAfter));
		}
		catch (AmazonDynamoDBStreamsException ex) when (!first)
		{
			// A refresh that fails keeps the shards already open and is retried on the next poll.
			LogShardRefreshFailed(SubscriptionId, shardIterators.Count, ex);
			return;
		}

		// A shard that has aged out of the description cannot come back; forgetting it keeps these bounded.
		var live = shards.Select(static shard => shard.ShardId).ToHashSet(StringComparer.Ordinal);
		retiredShards.IntersectWith(live);
		foreach (var gone in lastRead.Keys.Where(id => !live.Contains(id)).ToList())
		{
			_ = lastRead.Remove(gone);
			_ = openedAt.Remove(gone);
		}

		foreach (var shard in shards)
		{
			if (retiredShards.Contains(shard.ShardId) || shardIterators.ContainsKey(shard.ShardId))
			{
				continue;
			}

			var request = new GetShardIteratorRequest { StreamArn = _streamArn, ShardId = shard.ShardId };
			if (lastRead.TryGetValue(shard.ShardId, out var position))
			{
				request.ShardIteratorType = ShardIteratorType.AFTER_SEQUENCE_NUMBER;
				request.SequenceNumber = position;
			}
			else if (openedAt.TryGetValue(shard.ShardId, out var original))
			{
				// Expired before anything was read from it. Reopened where it was first opened; for LATEST
				// that can miss inserts made in between. Nothing delivers those on a host that delivers by push:
				// the claim-based drain cannot be registered alongside this subscription.
				request.ShardIteratorType = original;
			}
			else
			{
				// A shard that appears after the subscription began is a successor and carries every write
				// since its parent closed, so it is read from its start whatever the configured position.
				request.ShardIteratorType = first ? GetShardIteratorType() : ShardIteratorType.TRIM_HORIZON;
				openedAt[shard.ShardId] = request.ShardIteratorType;
			}

			var iterator = await _streamsClient.GetShardIteratorAsync(request, cancellationToken).ConfigureAwait(false);
			if (!string.IsNullOrEmpty(iterator.ShardIterator))
			{
				shardIterators[shard.ShardId] = iterator.ShardIterator;
			}
		}
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_isActive = false;
		await _cts.CancelAsync().ConfigureAwait(false);
		_cts.Dispose();
	}

	private static bool IsUnpublishedWrite(Record record)
	{
		// INSERT is a new message. MODIFY is a write to an existing one, which is how a failed send recorded
		// with IncrementRetryCountAsync comes back; the published check below drops the MODIFY written by
		// MarkAsPublishedAsync. REMOVE carries no new image.
		if (record.EventName.Value is not ("INSERT" or "MODIFY"))
		{
			return false;
		}

		// Check if message is unpublished
		var newImage = record.Dynamodb?.NewImage;
		if (newImage == null)
		{
			return false;
		}

		// Message must have isPublished = false
		if (newImage.TryGetValue("isPublished", out var isPublished))
		{
			return isPublished.BOOL != true;
		}

		// Default to unpublished if field not present
		return true;
	}

	private IPartitionKey GetPartitionKeyFromRecord(Record record)
	{
		var keys = record.Dynamodb?.Keys;
		var attribute = _storeOptions.PartitionKeyAttribute;

		// No guess, and no empty fallback. The partition key value is what MarkAsPublishedAsync later
		// addresses the item by, so an empty or wrongly-guessed one targets a different item: the message
		// is never marked published and is redelivered forever, with nothing in the caller's code to see.
		// Taking the first key attribute in map order was worse still -- on a hash+range table that can
		// hand back the SORT key as the partition key.
		if (keys is not null && keys.TryGetValue(attribute, out var pkValue))
		{
			var value = pkValue.S ?? pkValue.N;
			if (!string.IsNullOrEmpty(value))
			{
				return new PartitionKey(value);
			}
		}

		throw new InvalidOperationException(
			$"A stream record from table '{_storeOptions.TableName}' carries no usable value for the "
			+ $"configured partition key attribute '{attribute}'. Present key attributes: "
			+ $"{DescribeAttributes(keys?.Keys)}. Set PartitionKeyAttribute to the table's actual "
			+ "partition key name.");
	}

	private CloudOutboxMessage FromAttributeMap(Dictionary<string, AttributeValue> item)
	{
		// The sort key IS the message id (DynamoDbOutboxStore writes MessageId there). Synthesising one
		// when the attribute is missing produced a fresh, unique, meaningless id on every read, which
		// defeats every downstream deduplication and inbox-idempotency check by construction: the same
		// message redelivered arrives under a different id and is processed again, with no exception, no
		// log, and a payload that deserializes perfectly. A record without the configured sort key is a
		// misconfiguration or a foreign table, and has to say so.
		if (!item.TryGetValue(_storeOptions.SortKeyAttribute, out var sk) || string.IsNullOrEmpty(sk.S))
		{
			throw new InvalidOperationException(
				$"A stream record from table '{_storeOptions.TableName}' carries no value for the "
				+ $"configured sort key attribute '{_storeOptions.SortKeyAttribute}', which holds the "
				+ $"message id. Present attributes: {DescribeAttributes(item.Keys)}. Set "
				+ "SortKeyAttribute to the table's actual sort key name.");
		}

		// THE LEASE FIELDS ARE DELIBERATELY NOT PROJECTED HERE, and this comment exists because their
		// absence is otherwise indistinguishable from a dropped field. A previous audit of this mapper
		// found LeasedAt/LeasedBy read by the store path and not by this one, which is exactly what a
		// silent drop looks like -- so the next auditor would find it again, file it, and "fix" it.
		//
		// A change-feed handler is not a claimant. The only decision a lease field could support here is
		// "should I publish this?", and the contract states that it does not support that decision: a
		// stale value is expected and harmless, and the field means "who took it last", never a live
		// ownership assertion. Projecting it would make an unsound decision AVAILABLE without making it
		// sound -- a handler that read an unleased message before a poller claimed it would still
		// publish, and so would the poller.
		//
		// Every other member of the record IS carried, including every routing field. That is audited.
		return new CloudOutboxMessage
		{
			MessageId = sk.S,
			MessageType = item.TryGetValue("messageType", out var msgType) ? msgType.S : string.Empty,
			Payload = item.TryGetValue("payload", out var payload) && !string.IsNullOrEmpty(payload.S)
				? Convert.FromBase64String(payload.S)
				: [],
			Headers = item.TryGetValue("headers", out var headers) && !string.IsNullOrEmpty(headers.S)
				? JsonSerializer.Deserialize(
					headers.S,
					DynamoDbOutboxSerializerContext.Default.DictionaryStringString)
				: null,
			AggregateId = item.TryGetValue("aggregateId", out var aggId) ? aggId.S : null,
			AggregateType = item.TryGetValue("aggregateType", out var aggType) ? aggType.S : null,
			CorrelationId = item.TryGetValue("correlationId", out var corrId) ? corrId.S : null,
			CausationId = item.TryGetValue("causationId", out var causId) ? causId.S : null,
			// Read-tolerant, matching DynamoDbOutboxStore.FromAttributeMap: a missing attribute folds
			// onto the reserved sentinel through the same total conversion, never surfacing as null.
			TenantId = KeyedTenantPartition.FromStoredValue(
				item.TryGetValue("tenantId", out var tenId) ? tenId.S : null).TenantId,
			Destination = item.TryGetValue("destination", out var dest) ? dest.S : null,
			CreatedAt = item.TryGetValue("createdAt", out var created) && !string.IsNullOrEmpty(created.S)
				? DateTimeOffset.Parse(created.S, CultureInfo.InvariantCulture)
				: DateTimeOffset.UtcNow,
			PublishedAt = item.TryGetValue("publishedAt", out var pubAt) && !string.IsNullOrEmpty(pubAt.S)
				? DateTimeOffset.Parse(pubAt.S, CultureInfo.InvariantCulture)
				: null,
			RetryCount = item.TryGetValue("retryCount", out var retry) && !string.IsNullOrEmpty(retry.N)
				? int.Parse(retry.N)
				: 0,
			LastError = item.TryGetValue("lastError", out var err) ? err.S : null,
			PartitionKeyValue = item.TryGetValue(_storeOptions.PartitionKeyAttribute, out var pk)
				? pk.S
				: string.Empty
		};
	}

	/// <summary>
	/// Renders the attribute names present on a record, so a key-name mismatch names both what was
	/// expected and what the table actually has.
	/// </summary>
	private static string DescribeAttributes(IEnumerable<string>? names)
	{
		if (names is null)
		{
			return "(none)";
		}

		var rendered = string.Join(", ", names.Order(StringComparer.Ordinal));
		return string.IsNullOrEmpty(rendered) ? "(none)" : rendered;
	}

	/// <summary>
	/// Translates the configured position into a shard-iterator type, refusing a position this subscription
	/// cannot honour.
	/// </summary>
	/// <returns>The iterator type to open the first shard at.</returns>
	/// <exception cref="NotSupportedException">
	/// The position names a start this subscription does not honour.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Two kinds are refused, both because the alternative is a silent or obscure loss rather than a
	/// limitation worth absorbing. <see cref="ChangeFeedPositionKind.Timestamp"/> has no DynamoDB Streams
	/// equivalent — the service offers no instant-based iterator — and
	/// <see cref="ChangeFeedPositionKind.Continuation"/> is not implemented here: this subscription persists
	/// nothing between runs and keeps no per-shard sequence numbers, so it has nothing to resume from.
	/// Previously the continuation case produced an <c>AFTER_SEQUENCE_NUMBER</c> request with no sequence
	/// number and failed on the first read; refusing by name says the same thing where the consumer can act
	/// on it.
	/// </para>
	/// <para>
	/// Refusing rather than substituting matters most for an outbox: a start picked silently skips messages
	/// that were already staged, and nothing downstream learns they were never delivered.
	/// </para>
	/// <para>Cost is per shard open, not per message.</para>
	/// </remarks>
	private ShardIteratorType GetShardIteratorType()
	{
		var position = _options.Position;
		return position.Kind switch
		{
			ChangeFeedPositionKind.Beginning => ShardIteratorType.TRIM_HORIZON,
			ChangeFeedPositionKind.Now => ShardIteratorType.LATEST,
			_ => throw new NotSupportedException(
				$"{nameof(DynamoDbOutboxStreamsSubscription)} cannot open the outbox stream at position "
				+ $"'{position}'. It honours {nameof(ChangeFeedPositionKind.Beginning)} (the start of the "
				+ $"stream's retained window, about 24 hours) and {nameof(ChangeFeedPositionKind.Now)} (the "
				+ "stream's latest record). It has no instant-based iterator, and it persists no per-shard "
				+ "position, so it cannot resume from a continuation token. Choose one of the two it "
				+ "honours, or drain with GetPendingAsync; this subscription will not open the stream "
				+ "somewhere else instead."),
		};
	}
}

/// <summary>
/// DynamoDB Stream event for outbox messages.
/// </summary>
public sealed class DynamoDbOutboxStreamEvent : IChangeFeedEvent<CloudOutboxMessage>
{
	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbOutboxStreamEvent"/> class.
	/// </summary>
	public DynamoDbOutboxStreamEvent(
		ChangeFeedEventType eventType,
		CloudOutboxMessage? document,
		string documentId,
		IPartitionKey partitionKey,
		DateTimeOffset timestamp,
		string continuationToken,
		long sequenceNumber)
	{
		EventType = eventType;
		Document = document;
		DocumentId = documentId;
		PartitionKey = partitionKey;
		Timestamp = timestamp;
		ContinuationToken = continuationToken;
		SequenceNumber = sequenceNumber;
	}

	/// <inheritdoc/>
	public ChangeFeedEventType EventType { get; }

	/// <inheritdoc/>
	public CloudOutboxMessage? Document { get; }

	/// <inheritdoc/>
	public string DocumentId { get; }

	/// <inheritdoc/>
	public IPartitionKey PartitionKey { get; }

	/// <inheritdoc/>
	public DateTimeOffset Timestamp { get; }

	/// <inheritdoc/>
	public string ContinuationToken { get; }

	/// <inheritdoc/>
	public long SequenceNumber { get; }
}
