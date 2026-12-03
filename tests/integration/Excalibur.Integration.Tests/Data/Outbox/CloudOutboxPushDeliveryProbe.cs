// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Threading.Channels;

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Reads one outbox push subscription in the background and records every message id it delivers.
/// </summary>
internal sealed class OutboxFeedTap : IAsyncDisposable
{
	private readonly CancellationTokenSource _cts = new();
	private readonly Channel<string> _signal = Channel.CreateUnbounded<string>();
	private readonly ConcurrentQueue<string> _seen = new();
	private readonly Task _pump;

	public OutboxFeedTap(IChangeFeedSubscription<CloudOutboxMessage> subscription)
	{
		_pump = Task.Run(async () =>
		{
			await foreach (var change in subscription.ReadChangesAsync(_cts.Token).ConfigureAwait(false))
			{
				var id = change.Document?.MessageId ?? "(null)";
				_seen.Enqueue(id);
				_ = _signal.Writer.TryWrite(id);
			}
		});
	}

	/// <summary>The feed's own task: faulted when the enumeration threw.</summary>
	public Task Completion => _pump;

	public int Deliveries(string messageId) => _seen.Count(id => string.Equals(id, messageId, StringComparison.Ordinal));

	private int WithPrefix(string prefix) => _seen.Count(id => id.StartsWith(prefix, StringComparison.Ordinal));

	/// <summary>
	/// Waits until <paramref name="count"/> ids starting with <paramref name="prefix"/> have been delivered.
	/// The timeout only bounds a miss; the wait ends on the delivery, not on elapsed time.
	/// </summary>
	public async Task<bool> WaitForAsync(string prefix, int count, TimeSpan timeout)
	{
		using var cts = new CancellationTokenSource(timeout);
		try
		{
			while (WithPrefix(prefix) < count && await _signal.Reader.WaitToReadAsync(cts.Token).ConfigureAwait(false))
			{
				while (_signal.Reader.TryRead(out _))
				{
				}
			}
		}
		catch (OperationCanceledException)
		{
		}

		return WithPrefix(prefix) >= count;
	}

	public async ValueTask DisposeAsync()
	{
		await _cts.CancelAsync().ConfigureAwait(false);
		try
		{
			await _pump.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
		}
		catch (Exception)
		{
			// Cancellation, or a feed fault the arm has already asserted on.
		}

		_cts.Dispose();
	}
}

/// <summary>
/// The delivery measurements shared by the three push subscriptions (Cosmos DB change feed, DynamoDB Streams,
/// Firestore listener). Each returns counts; the per-engine arms state what the counts must be.
/// </summary>
/// <remarks>
/// A feed is synchronised by writing sentinel rows until one is delivered, which shows the feed is live and
/// has passed everything written before the sentinel. No arm waits on elapsed time.
/// </remarks>
internal static class CloudOutboxPushDeliveryProbe
{
	public const int Staged = 5;

	public static async Task<string> StageAsync(
		ICloudNativeOutboxStore store, string prefix, PartitionKey partitionKey, CancellationToken cancellationToken)
	{
		var message = new CloudOutboxMessage
		{
			MessageId = $"{prefix}{Guid.NewGuid():N}",
			MessageType = "TestMessageType",
			Payload = "test-payload"u8.ToArray(),
			CreatedAt = DateTimeOffset.UtcNow,
			PartitionKeyValue = partitionKey.Value
		};

		var result = await store.AddAsync(message, partitionKey, cancellationToken).ConfigureAwait(false);
		result.Success.ShouldBeTrue($"staging must succeed: {result.ErrorMessage}");
		return message.MessageId;
	}

	public static async Task SynchroniseAsync(
		ICloudNativeOutboxStore store,
		PartitionKey partitionKey,
		string sentinelPrefix,
		CancellationToken cancellationToken,
		params OutboxFeedTap[] taps)
	{
		for (var attempt = 0; attempt < 40; attempt++)
		{
			_ = await StageAsync(store, sentinelPrefix, partitionKey, cancellationToken).ConfigureAwait(false);

			var all = true;
			foreach (var tap in taps)
			{
				all &= await tap.WaitForAsync(sentinelPrefix, 1, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
			}

			if (all)
			{
				return;
			}
		}

		throw new InvalidOperationException($"No '{sentinelPrefix}' sentinel reached every feed; the feed under test is not live.");
	}

	/// <summary>
	/// Stages rows while no subscription exists, then subscribes. Returns how many of those rows were still
	/// unpublished in the store and how many the subscription delivered.
	/// </summary>
	public static async Task<(int StoredUnpublished, int Delivered)> RowsStoredBeforeSubscribingAsync(
		ICloudNativeOutboxStore store, IChangeFeedOptions? options, CancellationToken cancellationToken)
	{
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var staged = new List<string>();
		for (var i = 0; i < Staged; i++)
		{
			staged.Add(await StageAsync(store, "before-", partitionKey, cancellationToken).ConfigureAwait(false));
		}

		var subscription = await store.SubscribeToNewMessagesAsync(options, cancellationToken).ConfigureAwait(false);
		await using (subscription.ConfigureAwait(false))
		{
			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				await SynchroniseAsync(store, partitionKey, "live-", cancellationToken, tap).ConfigureAwait(false);

				var pending = await store.GetPendingAsync(partitionKey, 500, cancellationToken).ConfigureAwait(false);
				return (
					pending.Documents.Count(d => staged.Contains(d.MessageId, StringComparer.Ordinal)),
					staged.Count(id => tap.Deliveries(id) > 0));
			}
		}
	}

	/// <summary>
	/// Delivers two rows whose send then "fails". One failure is recorded with
	/// <c>IncrementRetryCountAsync</c>; the other is not. Returns the total deliveries of each.
	/// </summary>
	public static async Task<(int NotRecorded, int Recorded)> DeliveriesAfterAFailedSendAsync(
		ICloudNativeOutboxStore store, CancellationToken cancellationToken)
	{
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var subscription = await store
			.SubscribeToNewMessagesAsync(ChangeFeedOptions.FromBeginning, cancellationToken).ConfigureAwait(false);
		await using (subscription.ConfigureAwait(false))
		{
			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				var notRecorded = await StageAsync(store, "notrecorded-", partitionKey, cancellationToken).ConfigureAwait(false);
				var recorded = await StageAsync(store, "recorded-", partitionKey, cancellationToken).ConfigureAwait(false);
				await SynchroniseAsync(store, partitionKey, "first-", cancellationToken, tap).ConfigureAwait(false);
				tap.Deliveries(notRecorded).ShouldBe(1, "the row must be delivered once before its send fails");
				tap.Deliveries(recorded).ShouldBe(1, "the row must be delivered once before its send fails");

				var increment = await store
					.IncrementRetryCountAsync(recorded, partitionKey, "send failed", cancellationToken).ConfigureAwait(false);
				increment.Success.ShouldBeTrue($"recording the failure must succeed: {increment.ErrorMessage}");

				await SynchroniseAsync(store, partitionKey, "second-", cancellationToken, tap).ConfigureAwait(false);
				return (tap.Deliveries(notRecorded), tap.Deliveries(recorded));
			}
		}
	}

	/// <summary>
	/// Delivers a row, marks it published, and returns its total deliveries once the feed has passed the mark.
	/// </summary>
	public static async Task<int> DeliveriesOfAPublishedRowAsync(
		ICloudNativeOutboxStore store, CancellationToken cancellationToken)
	{
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var subscription = await store
			.SubscribeToNewMessagesAsync(ChangeFeedOptions.FromBeginning, cancellationToken).ConfigureAwait(false);
		await using (subscription.ConfigureAwait(false))
		{
			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				var row = await StageAsync(store, "published-", partitionKey, cancellationToken).ConfigureAwait(false);
				await SynchroniseAsync(store, partitionKey, "first-", cancellationToken, tap).ConfigureAwait(false);

				var marked = await store.MarkAsPublishedAsync(row, partitionKey, cancellationToken).ConfigureAwait(false);
				marked.Success.ShouldBeTrue($"marking published must succeed: {marked.ErrorMessage}");

				await SynchroniseAsync(store, partitionKey, "second-", cancellationToken, tap).ConfigureAwait(false);
				return tap.Deliveries(row);
			}
		}
	}

	/// <summary>
	/// Runs two subscriptions over one outbox and returns how many of the staged rows each delivered.
	/// </summary>
	public static async Task<(int First, int Second)> RowsDeliveredToTwoSubscribersAsync(
		ICloudNativeOutboxStore first, ICloudNativeOutboxStore second, CancellationToken cancellationToken)
	{
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var firstSubscription = await first
			.SubscribeToNewMessagesAsync(ChangeFeedOptions.FromBeginning, cancellationToken).ConfigureAwait(false);
		var secondSubscription = await second
			.SubscribeToNewMessagesAsync(ChangeFeedOptions.FromBeginning, cancellationToken).ConfigureAwait(false);
		await using (firstSubscription.ConfigureAwait(false))
		await using (secondSubscription.ConfigureAwait(false))
		{
			var firstTap = new OutboxFeedTap(firstSubscription);
			var secondTap = new OutboxFeedTap(secondSubscription);
			await using (firstTap.ConfigureAwait(false))
			await using (secondTap.ConfigureAwait(false))
			{
				var staged = new List<string>();
				for (var i = 0; i < Staged; i++)
				{
					staged.Add(await StageAsync(first, "row-", partitionKey, cancellationToken).ConfigureAwait(false));
				}

				await SynchroniseAsync(first, partitionKey, "live-", cancellationToken, firstTap, secondTap).ConfigureAwait(false);
				return (staged.Count(id => firstTap.Deliveries(id) > 0), staged.Count(id => secondTap.Deliveries(id) > 0));
			}
		}
	}
}
