// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.CloudNative;

/// <summary>
/// Defines the types of changes that can occur in a change feed.
/// </summary>
public enum ChangeFeedEventType
{
	/// <summary>
	/// A new document was created.
	/// </summary>
	Created = 0,

	/// <summary>
	/// An existing document was updated.
	/// </summary>
	Updated = 1,

	/// <summary>
	/// A document was deleted.
	/// </summary>
	/// <remarks>
	/// Not all providers support delete detection. Check provider documentation.
	/// </remarks>
	Deleted = 2,

	/// <summary>
	/// A document was replaced (full document update).
	/// </summary>
	Replaced = 3
}

/// <summary>
/// Names which kind of start a <see cref="ChangeFeedPosition"/> represents.
/// </summary>
/// <remarks>
/// A kind alone is not a position. Two of these kinds need a companion value, and the only way to pair a
/// kind with its companion is <see cref="ChangeFeedPosition.FromTimestamp"/> or
/// <see cref="ChangeFeedPosition.FromContinuation"/>, so a kind without its companion cannot be built.
/// </remarks>
public enum ChangeFeedPositionKind
{
	/// <summary>
	/// Start from the beginning of the change feed history. The default.
	/// </summary>
	Beginning = 0,

	/// <summary>
	/// Start from now, processing only changes committed after the subscription starts.
	/// </summary>
	Now = 1,

	/// <summary>
	/// Start from the instant carried by <see cref="ChangeFeedPosition.Timestamp"/>.
	/// </summary>
	Timestamp = 2,

	/// <summary>
	/// Resume after the position named by <see cref="ChangeFeedPosition.ContinuationToken"/>.
	/// </summary>
	Continuation = 3,
}

/// <summary>
/// Where a change feed subscription begins reading: one value that carries whatever the start it names
/// requires.
/// </summary>
/// <remarks>
/// <para>
/// A position is reached only through <see cref="Beginning"/>, <see cref="Now"/>,
/// <see cref="FromTimestamp"/> or <see cref="FromContinuation"/>. The kind and the value it needs are one
/// unit, so a timestamp start with no timestamp — or a continuation start with no token — is not a state
/// this type can hold. That is the difference from a kind plus two independently-assignable companions,
/// where the invalid pairing is constructible and every reader has to guard against it; the guard is what
/// gets forgotten, and the cost of forgetting it is a start position silently read as
/// <see cref="Now"/>, which skips history unrecoverably.
/// </para>
/// <para>
/// <c>default</c> is <see cref="Beginning"/>. The laziest path is therefore the one that cannot lose data:
/// a position nobody set delivers history rather than skipping it.
/// </para>
/// <para>
/// A position is provider-agnostic, and a position this type accepts is legal to pass to any provider. Not
/// every provider can honour every kind — DynamoDB Streams offers no timestamp iterator, for instance — and
/// a provider that cannot honour the kind it is given says so by throwing
/// <see cref="NotSupportedException"/> naming itself and the kind, before it yields its first change. It
/// never starts somewhere else instead.
/// </para>
/// </remarks>
public readonly record struct ChangeFeedPosition
{
	private ChangeFeedPosition(ChangeFeedPositionKind kind, DateTimeOffset? timestamp, string? continuationToken)
	{
		Kind = kind;
		Timestamp = timestamp;
		ContinuationToken = continuationToken;
	}

	/// <summary>
	/// Gets which kind of start this position represents.
	/// </summary>
	public ChangeFeedPositionKind Kind { get; }

	/// <summary>
	/// Gets the instant to start from.
	/// </summary>
	/// <value>
	/// Non-<see langword="null"/> exactly when <see cref="Kind"/> is
	/// <see cref="ChangeFeedPositionKind.Timestamp"/>.
	/// </value>
	public DateTimeOffset? Timestamp { get; }

	/// <summary>
	/// Gets the continuation token to resume after.
	/// </summary>
	/// <value>
	/// Non-<see langword="null"/> and non-empty exactly when <see cref="Kind"/> is
	/// <see cref="ChangeFeedPositionKind.Continuation"/>.
	/// </value>
	public string? ContinuationToken { get; }

	/// <summary>
	/// Gets the position that starts at the beginning of the feed's retained history.
	/// </summary>
	/// <remarks>
	/// Equal to <c>default</c>. What "retained" means is the store's: a Cosmos DB container keeps the latest
	/// version of every document it still holds, while a DynamoDB stream keeps roughly 24 hours, so this
	/// delivers everything the store retains rather than everything ever written.
	/// </remarks>
	public static ChangeFeedPosition Beginning => default;

	/// <summary>
	/// Gets the position that starts now, delivering only changes committed after the subscription starts.
	/// </summary>
	/// <remarks>
	/// This skips whatever was written while nothing was listening, and the feed cannot be rewound to find
	/// it afterwards. Choose it for a tail-follower, not for draining a store.
	/// </remarks>
	public static ChangeFeedPosition Now { get; } = new(ChangeFeedPositionKind.Now, timestamp: null, continuationToken: null);

	/// <summary>
	/// Creates a position that starts at <paramref name="timestamp"/>.
	/// </summary>
	/// <param name="timestamp">The instant to start from. No change committed before it is delivered.</param>
	/// <returns>A position carrying <paramref name="timestamp"/>.</returns>
	public static ChangeFeedPosition FromTimestamp(DateTimeOffset timestamp) =>
		new(ChangeFeedPositionKind.Timestamp, timestamp, continuationToken: null);

	/// <summary>
	/// Creates a position that resumes after <paramref name="continuationToken"/>.
	/// </summary>
	/// <param name="continuationToken">
	/// A token this provider family minted, read from <see cref="IChangeFeedEvent{TDocument}.ContinuationToken"/>.
	/// </param>
	/// <returns>A position carrying <paramref name="continuationToken"/>.</returns>
	/// <exception cref="ArgumentException">
	/// <paramref name="continuationToken"/> is <see langword="null"/>, empty or white space. This throws on
	/// the caller's own line rather than being carried into a provider, because a resume whose token went
	/// missing is the case that used to be read as <see cref="Now"/> and lose everything written since.
	/// </exception>
	public static ChangeFeedPosition FromContinuation(string continuationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(continuationToken);
		return new(ChangeFeedPositionKind.Continuation, timestamp: null, continuationToken);
	}

	/// <summary>
	/// Returns a diagnostic rendering of this position, safe to log.
	/// </summary>
	/// <returns>The kind, with the timestamp for a timestamp start. The continuation token is not included.</returns>
	public override string ToString() => Kind switch
	{
		ChangeFeedPositionKind.Timestamp => $"Timestamp({Timestamp:O})",
		ChangeFeedPositionKind.Continuation => "Continuation(token omitted)",
		_ => Kind.ToString(),
	};
}

/// <summary>
/// Represents a change in a cloud-native document database.
/// </summary>
/// <typeparam name="TDocument">The type of the document that changed.</typeparam>
public interface IChangeFeedEvent<out TDocument>
{
	/// <summary>
	/// Gets the type of change that occurred.
	/// </summary>
	ChangeFeedEventType EventType { get; }

	/// <summary>
	/// Gets the document after the change (null for deletes).
	/// </summary>
	TDocument? Document { get; }

	/// <summary>
	/// Gets the document ID.
	/// </summary>
	string DocumentId { get; }

	/// <summary>
	/// Gets the partition key of the document.
	/// </summary>
	IPartitionKey PartitionKey { get; }

	/// <summary>
	/// Gets the timestamp when the change occurred.
	/// </summary>
	DateTimeOffset Timestamp { get; }

	/// <summary>
	/// Gets the continuation token for resuming the feed from this point.
	/// </summary>
	string ContinuationToken { get; }

	/// <summary>
	/// Gets the sequence number or version of this change.
	/// </summary>
	long SequenceNumber { get; }
}

/// <summary>
/// Represents a subscription to a cloud-native database change feed.
/// </summary>
/// <remarks>
/// <para>
/// Change feeds provide real-time streaming of document changes for:
/// <list type="bullet">
/// <item>Cosmos DB: Change Feed</item>
/// <item>DynamoDB: DynamoDB Streams</item>
/// <item>Firestore: Real-time listeners / Cloud Functions triggers</item>
/// </list>
/// </para>
/// <para>
/// This abstraction enables event-driven architectures including:
/// <list type="bullet">
/// <item>Event sourcing subscriptions</item>
/// <item>Materialized view updates</item>
/// <item>Outbox pattern processing</item>
/// <item>Real-time notifications</item>
/// </list>
/// </para>
/// </remarks>
/// <typeparam name="TDocument">The type of documents in the feed.</typeparam>
public interface IChangeFeedSubscription<TDocument> : IAsyncDisposable
{
	/// <summary>
	/// Gets the subscription identifier.
	/// </summary>
	string SubscriptionId { get; }

	/// <summary>
	/// Gets a value indicating whether the subscription is active.
	/// </summary>
	bool IsActive { get; }

	/// <summary>
	/// Starts the subscription and begins receiving changes.
	/// </summary>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task representing the subscription startup.</returns>
	Task StartAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Stops the subscription gracefully.
	/// </summary>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task representing the graceful shutdown.</returns>
	Task StopAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Gets the async enumerable of change events.
	/// </summary>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>An async enumerable of change feed events.</returns>
	/// <exception cref="ChangeFeedCheckpointSupersededException">
	/// Thrown by implementations that checkpoint with a compare-and-set, when another reader of the same
	/// subscription has advanced its checkpoint. The subscription has stopped; the page it had just
	/// delivered was probably also delivered by the other reader, so handlers must be idempotent.
	/// Implementations that do not checkpoint this way never throw it.
	/// </exception>
	IAsyncEnumerable<IChangeFeedEvent<TDocument>> ReadChangesAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Gets a value indicating whether checkpoint persistence has degraded: event delivery continues, but
	/// the redelivery window on a future restart can grow while this is <see langword="true"/>.
	/// </summary>
	/// <value>
	/// <see langword="true"/> when checkpoint saves have failed enough consecutive times to cross the
	/// configured bound; otherwise <see langword="false"/>. Defaults to <see langword="false"/> for a
	/// subscription that does not track checkpoint health.
	/// </value>
	bool IsCheckpointDegraded => false;

	/// <summary>
	/// Gets how long checkpoint persistence has been degraded, or <see langword="null"/> when it is not.
	/// </summary>
	/// <value>The elapsed time since <see cref="IsCheckpointDegraded"/> became <see langword="true"/>, or
	/// <see langword="null"/> when it is <see langword="false"/> or not tracked.</value>
	TimeSpan? CheckpointLag => null;
}

/// <summary>
/// Defines options for configuring a change feed subscription.
/// </summary>
public interface IChangeFeedOptions
{
	/// <summary>
	/// Gets where the subscription begins reading when it has no checkpoint to resume from.
	/// </summary>
	/// <value>
	/// A position and whatever that position requires, as one value. <c>default</c> is
	/// <see cref="ChangeFeedPosition.Beginning"/>, so an implementation that does not set it delivers
	/// history rather than skipping it.
	/// </value>
	/// <remarks>
	/// This governs only a start with no durable checkpoint. A provider that persists one resumes from the
	/// checkpoint instead, on every start after the first, so a position supplied here can never rewind a
	/// resuming subscription.
	/// </remarks>
	ChangeFeedPosition Position { get; }

	/// <summary>
	/// Gets the maximum number of items to process in a batch.
	/// </summary>
	/// <value>Positive. It bounds cost only, and never changes which changes are delivered.</value>
	int MaxBatchSize { get; }

	/// <summary>
	/// Gets the polling interval for providers that use polling.
	/// </summary>
	/// <value>Greater than <see cref="TimeSpan.Zero"/>. Ignored by a provider whose feed pushes.</value>
	TimeSpan PollingInterval { get; }

	/// <summary>
	/// Gets the partition key to filter changes (null for all partitions).
	/// </summary>
	IPartitionKey? PartitionKeyFilter { get; }

	/// <summary>
	/// Gets the number of consecutive checkpoint-save failures after which a subscription reports
	/// itself degraded rather than continuing silently. Must be positive.
	/// </summary>
	/// <value>Defaults to 10.</value>
	int MaxConsecutiveCheckpointFailures => 10;
}

/// <summary>
/// Default implementation of <see cref="IChangeFeedOptions"/>.
/// </summary>
public sealed class ChangeFeedOptions : IChangeFeedOptions
{
	/// <summary>
	/// Gets the default change feed options (start from the beginning of the feed, batch size 100).
	/// </summary>
	/// <remarks>
	/// The default does not skip history. A subscription created on these options reads the feed from its
	/// start, so a document written before the subscription existed is still delivered. Set
	/// <see cref="Position"/> to <see cref="ChangeFeedPosition.Now"/> to follow only new changes — that is
	/// faster to catch up and it does not deliver what was written while nothing was listening.
	/// </remarks>
	public static readonly ChangeFeedOptions Default = new();

	/// <summary>
	/// Gets options to start from the beginning of the feed.
	/// </summary>
	/// <remarks>Equal to <see cref="Default"/>; kept because it says at the call site which start was meant.</remarks>
	public static readonly ChangeFeedOptions FromBeginning = new() { Position = ChangeFeedPosition.Beginning };

	/// <inheritdoc/>
	/// <remarks>
	/// Defaults to <see cref="ChangeFeedPosition.Beginning"/>: a default that skipped history would drop
	/// whatever was written before the subscription started, and a dropped change is not recoverable from
	/// the feed.
	/// </remarks>
	public ChangeFeedPosition Position { get; init; } = ChangeFeedPosition.Beginning;

	/// <inheritdoc/>
	/// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
	public int MaxBatchSize
	{
		get => _maxBatchSize;
		init
		{
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
			_maxBatchSize = value;
		}
	}

	/// <inheritdoc/>
	/// <exception cref="ArgumentOutOfRangeException">The value is not greater than <see cref="TimeSpan.Zero"/>.</exception>
	public TimeSpan PollingInterval
	{
		get => _pollingInterval;
		init
		{
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
			_pollingInterval = value;
		}
	}

	/// <inheritdoc/>
	public IPartitionKey? PartitionKeyFilter { get; init; }

	/// <inheritdoc/>
	/// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
	public int MaxConsecutiveCheckpointFailures
	{
		get => _maxConsecutiveCheckpointFailures;
		init
		{
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
			_maxConsecutiveCheckpointFailures = value;
		}
	}

	private readonly int _maxBatchSize = 100;
	private readonly TimeSpan _pollingInterval = TimeSpan.FromSeconds(1);
	private readonly int _maxConsecutiveCheckpointFailures = 10;

	/// <summary>
	/// Creates options that resume after a continuation token.
	/// </summary>
	/// <param name="continuationToken">The continuation token to resume after.</param>
	/// <returns>Change feed options configured to resume after the token.</returns>
	/// <exception cref="ArgumentException">
	/// <paramref name="continuationToken"/> is <see langword="null"/>, empty or white space.
	/// </exception>
	public static ChangeFeedOptions FromContinuation(string continuationToken) =>
		new() { Position = ChangeFeedPosition.FromContinuation(continuationToken) };

	/// <summary>
	/// Creates options that start at a specific instant.
	/// </summary>
	/// <param name="timestamp">The instant to start from.</param>
	/// <returns>Change feed options configured to start at the instant.</returns>
	public static ChangeFeedOptions FromTimestamp(DateTimeOffset timestamp) =>
		new() { Position = ChangeFeedPosition.FromTimestamp(timestamp) };
}
