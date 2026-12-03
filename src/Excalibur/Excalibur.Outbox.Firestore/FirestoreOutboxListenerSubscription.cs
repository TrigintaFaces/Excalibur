// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;

using Google.Cloud.Firestore;

using Microsoft.Extensions.Logging;

namespace Excalibur.Outbox.Firestore;

/// <summary>
/// Firestore real-time listener subscription for outbox messages.
/// </summary>
/// <remarks>
/// <para>
/// Delivers every unpublished message when the listener starts, each unpublished message added afterwards,
/// and an unpublished message again whenever its document is modified (for example when a failed send is
/// recorded with <c>IncrementRetryCountAsync</c>). A published message is not delivered.
/// </para>
/// <para>
/// This is a notification feed, not a delivery guarantee. It holds no lease, so two subscriptions over one
/// collection each deliver every message. A message whose send fails and whose document is not modified
/// afterwards is not delivered again until a subscription is started; <c>GetPendingAsync</c> finds it.
/// The subscription takes no options: there is no start position, and no partition filter.
/// </para>
/// <para>
/// If the listener stops after an error, or a document in a snapshot cannot be read,
/// <see cref="ReadChangesAsync"/> throws that exception once the changes already received have been
/// returned. Start a new subscription to continue.
/// </para>
/// </remarks>
public sealed partial class FirestoreOutboxListenerSubscription : IChangeFeedSubscription<CloudOutboxMessage>
{
	private readonly FirestoreDb _db;
	private readonly FirestoreOutboxOptions _options;
	private readonly ILogger _logger;
	private readonly CancellationTokenSource _cts = new();
	private readonly Channel<IChangeFeedEvent<CloudOutboxMessage>> _channel;
	private readonly Func<Query, Action<QuerySnapshot>, FirestoreChangeListener> _listen;

	private FirestoreChangeListener? _listener;
	private bool _isActive;
	private volatile bool _disposed;
	private string? _continuationToken;
	private long _sequenceNumber;

	/// <summary>
	/// Initializes a new instance of the <see cref="FirestoreOutboxListenerSubscription"/> class.
	/// </summary>
	/// <param name="db">The Firestore database.</param>
	/// <param name="options">The outbox options.</param>
	/// <param name="logger">The logger.</param>
	public FirestoreOutboxListenerSubscription(
		FirestoreDb db,
		FirestoreOutboxOptions options,
		ILogger logger)
		: this(db, options, logger, static (query, onSnapshot) => query.Listen(onSnapshot))
	{
	}

	// The listener is opened through a delegate so a test can deliver a snapshot at a chosen point.
	internal FirestoreOutboxListenerSubscription(
		FirestoreDb db,
		FirestoreOutboxOptions options,
		ILogger logger,
		Func<Query, Action<QuerySnapshot>, FirestoreChangeListener> listen)
	{
		_listen = listen ?? throw new ArgumentNullException(nameof(listen));
		_db = db ?? throw new ArgumentNullException(nameof(db));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		SubscriptionId = $"firestore-outbox-{Guid.NewGuid():N}";

		// Use unbounded channel to prevent silent event loss from sync callbacks
		_channel = Channel.CreateUnbounded<IChangeFeedEvent<CloudOutboxMessage>>(
			new UnboundedChannelOptions
			{
				SingleReader = true,
				SingleWriter = true
			});
	}

	/// <inheritdoc/>
	public string SubscriptionId { get; }

	/// <inheritdoc/>
	public bool IsActive => _isActive && !_disposed;

	/// <inheritdoc/>
	public string? CurrentContinuationToken => _continuationToken;

	/// <inheritdoc/>
	public Task StartAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		LogStarting(SubscriptionId);

		var collectionRef = _db.Collection(_options.CollectionName);

		// Listen to unpublished messages only
		var query = collectionRef
			.WhereEqualTo("isPublished", false)
			.OrderBy("createdAt");

		// Active BEFORE the listener is opened: the first snapshot, which carries every message stored before
		// this subscription started, can be delivered before the call below returns, and a snapshot that
		// arrives while the subscription is inactive is discarded.
		_isActive = true;

		_listener = _listen(query, snapshot =>
		{
			try
			{
				ProcessSnapshot(snapshot);
			}
			catch (Exception ex)
			{
				// The messages after the unreadable one in this snapshot were not delivered, so carrying on
				// would silently skip them. Fault the feed instead.
				_logger.LogError(ex, "Error processing Firestore snapshot for subscription {SubscriptionId}", SubscriptionId);
				_ = _channel.Writer.TryComplete(ex);
			}
		});

		_ = ObserveListenerAsync(_listener);
		return Task.CompletedTask;
	}

	// A Firestore listener that fails receives no further snapshots and reports it only through its task.
	// Unobserved, the feed would simply go quiet, which reads to the consumer as an idle outbox.
	private async Task ObserveListenerAsync(FirestoreChangeListener listener)
	{
		try
		{
			await listener.ListenerTask.ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			if (_isActive && !_disposed)
			{
				_logger.LogError(ex, "Firestore outbox listener for subscription {SubscriptionId} stopped after an error", SubscriptionId);
			}

			_ = _channel.Writer.TryComplete(ex);
		}
	}

	// Stopping a listener that has already failed rethrows its failure; that failure has been reported
	// through the feed, and stop and dispose must not throw.
	private async Task StopListenerAsync()
	{
		if (_listener is null)
		{
			return;
		}

		try
		{
			await _listener.StopAsync().ConfigureAwait(false);
		}
		catch (Exception)
		{
		}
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

		await StopListenerAsync().ConfigureAwait(false);

		await _cts.CancelAsync().ConfigureAwait(false);
		_ = _channel.Writer.TryComplete();
	}

	/// <inheritdoc/>
	public async IAsyncEnumerable<IChangeFeedEvent<CloudOutboxMessage>> ReadChangesAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
		var linkedToken = linkedCts.Token;

		while (!linkedToken.IsCancellationRequested && _isActive)
		{
			var items = new List<IChangeFeedEvent<CloudOutboxMessage>>();
			var shouldBreak = false;

			try
			{
				var hasItem = await _channel.Reader.WaitToReadAsync(linkedToken).ConfigureAwait(false);
				if (!hasItem)
				{
					shouldBreak = true;
				}
				else
				{
					while (_channel.Reader.TryRead(out var change))
					{
						items.Add(change);
					}
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				shouldBreak = true;
			}
			catch (ChannelClosedException)
			{
				shouldBreak = true;
			}

			foreach (var item in items)
			{
				yield return item;
			}

			if (shouldBreak)
			{
				yield break;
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

		await StopListenerAsync().ConfigureAwait(false);

		await _cts.CancelAsync().ConfigureAwait(false);
		_cts.Dispose();
		_ = _channel.Writer.TryComplete();
	}

	private static CloudOutboxMessage FromFirestoreDocument(DocumentSnapshot doc)
	{
		// THE LEASE FIELDS ARE DELIBERATELY NOT PROJECTED HERE, and this comment exists because their
		// absence is otherwise indistinguishable from a dropped field. A previous audit of this mapper
		// found LeasedAt/LeasedBy read by the store path and not by this one, which is exactly what a
		// silent drop looks like -- so the next auditor would find it again, file it, and "fix" it.
		//
		// A listener handler is not a claimant. The only decision a lease field could support here is
		// "should I publish this?", and the contract states that it does not support that decision: a
		// stale value is expected and harmless, and the field means "who took it last", never a live
		// ownership assertion. Projecting it would make an unsound decision AVAILABLE without making it
		// sound -- a handler that read an unleased message before a poller claimed it would still
		// publish, and so would the poller.
		//
		// Every other member of the record IS carried, including every routing field. That is audited.
		return new CloudOutboxMessage
		{
			MessageId = doc.GetValue<string>("messageId"),
			MessageType = doc.GetValue<string>("messageType"),
			Payload = Convert.FromBase64String(doc.GetValue<string>("payload")),
			Headers = doc.ContainsField("headers") && doc.GetValue<string?>("headers") != null
				? JsonSerializer.Deserialize(
					doc.GetValue<string>("headers"),
					FirestoreOutboxSerializerContext.Default.DictionaryStringString)
				: null,
			AggregateId = doc.ContainsField("aggregateId") ? doc.GetValue<string?>("aggregateId") : null,
			AggregateType = doc.ContainsField("aggregateType") ? doc.GetValue<string?>("aggregateType") : null,
			CorrelationId = doc.ContainsField("correlationId") ? doc.GetValue<string?>("correlationId") : null,
			CausationId = doc.ContainsField("causationId") ? doc.GetValue<string?>("causationId") : null,
			// Read-tolerant, matching FirestoreOutboxStore.FromFirestoreDocument: a missing field folds
			// onto the reserved sentinel through the same total conversion, never surfacing as null.
			TenantId = KeyedTenantPartition.FromStoredValue(
				doc.ContainsField("tenantId") ? doc.GetValue<string?>("tenantId") : null).TenantId,
			Destination = doc.ContainsField("destination") ? doc.GetValue<string?>("destination") : null,
			CreatedAt = DateTimeOffset.Parse(doc.GetValue<string>("createdAt"), CultureInfo.InvariantCulture),
			PublishedAt = doc.ContainsField("publishedAt") && doc.GetValue<string?>("publishedAt") != null
				? DateTimeOffset.Parse(doc.GetValue<string>("publishedAt"), CultureInfo.InvariantCulture)
				: null,
			RetryCount = doc.ContainsField("retryCount") ? doc.GetValue<int>("retryCount") : 0,
			LastError = doc.ContainsField("lastError") ? doc.GetValue<string?>("lastError") : null,
			PartitionKeyValue = doc.GetValue<string>("partitionKey")
		};
	}

	private void ProcessSnapshot(QuerySnapshot snapshot)
	{
		if (!_isActive || _disposed)
		{
			return;
		}

		var changes = snapshot.Changes.ToList();

		// The query holds unpublished messages only. Added is a message entering it; Modified is a write to a
		// message still in it, which is how a recorded failed send comes back. Removed is a message leaving
		// it (published or deleted) and is not delivered.
		var unpublishedInserts = changes
			.Where(c => c.ChangeType is DocumentChange.Type.Added or DocumentChange.Type.Modified)
			.ToList();

		if (changes.Count > 0)
		{
			LogReceivedBatch(SubscriptionId, changes.Count, unpublishedInserts.Count);
		}

		foreach (var change in unpublishedInserts)
		{
			if (!change.Document.Exists)
			{
				continue;
			}

			// Double-check the message is unpublished
			if (change.Document.ContainsField("isPublished") && change.Document.GetValue<bool>("isPublished"))
			{
				continue;
			}

			var message = FromFirestoreDocument(change.Document);
			var documentId = change.Document.Id;
			var timestamp = change.Document.UpdateTime ?? change.Document.CreateTime ?? Timestamp.GetCurrentTimestamp();
			var sequenceNum = Interlocked.Increment(ref _sequenceNumber);

			_continuationToken = $"{documentId}:{timestamp.ToDateTime().Ticks}";

			var feedEvent = new FirestoreOutboxFeedEvent(
				change.ChangeType == DocumentChange.Type.Added ? ChangeFeedEventType.Created : ChangeFeedEventType.Updated,
				message,
				documentId,
				new PartitionKey(message.PartitionKeyValue ?? string.Empty),
				timestamp.ToDateTimeOffset(),
				_continuationToken,
				sequenceNum);

			_ = _channel.Writer.TryWrite(feedEvent);
		}
	}
}

/// <summary>
/// Change feed event for Firestore outbox messages.
/// </summary>
internal sealed class FirestoreOutboxFeedEvent : IChangeFeedEvent<CloudOutboxMessage>
{
	public FirestoreOutboxFeedEvent(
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
