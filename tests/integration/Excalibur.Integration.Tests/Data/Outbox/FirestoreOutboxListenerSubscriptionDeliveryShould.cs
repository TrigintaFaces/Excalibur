// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.Outbox.Firestore;

using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;

using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// What the Firestore outbox listener subscription delivers and what it does not, against the emulator.
/// The arms named <c>KnownGap_</c> pin a loss the package documents; they are expected to change when
/// delivery is rebuilt on the claim.
/// </summary>
/// <remarks>NOT skip-gated. A Docker-unavailable run fails rather than passing vacuously.</remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Database", "Firestore")]
[Collection(FirestoreOutboxTestCollection.CollectionName)]
public sealed class FirestoreOutboxListenerSubscriptionDeliveryShould : IAsyncLifetime
{
	private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

	private readonly FirestoreOutboxStoreContainerFixture _fixture;
	private readonly List<(FirestoreOutboxStore Store, string CollectionName)> _created = [];

	public FirestoreOutboxListenerSubscriptionDeliveryShould(FirestoreOutboxStoreContainerFixture fixture) => _fixture = fixture;

	public ValueTask InitializeAsync() => ValueTask.CompletedTask;

	public async ValueTask DisposeAsync()
	{
		var collections = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (store, collection) in _created)
		{
			await store.DisposeAsync().ConfigureAwait(false);
			_ = collections.Add(collection);
		}

		foreach (var collection in collections)
		{
			await _fixture.CleanupCollectionAsync(collection).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// The listener's first snapshot carries every unpublished row, so rows stored while no subscriber ran
	/// are delivered when one starts. No start position is involved.
	/// </summary>
	[Fact]
	public async Task DeliverRowsStoredBeforeASubscription()
	{
		var (store, _) = await CreateStoreAsync(null).ConfigureAwait(false);

		var (stored, delivered) = await CloudOutboxPushDeliveryProbe
			.RowsStoredBeforeSubscribingAsync(store, options: null, TestContext.Current.CancellationToken).ConfigureAwait(false);

		stored.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
		delivered.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
	}

	/// <summary>
	/// The first snapshot can be delivered before the call that opens the listener returns. A subscription
	/// that only becomes active after that call drops it, and with it every row stored before it started.
	/// </summary>
	[Fact]
	public async Task DeliverTheFirstSnapshot_WhenItArrivesBeforeTheListenerCallReturns()
	{
		var ct = TestContext.Current.CancellationToken;
		var (store, options) = await CreateStoreAsync(null).ConfigureAwait(false);
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");

		for (var i = 0; i < CloudOutboxPushDeliveryProbe.Staged; i++)
		{
			_ = await CloudOutboxPushDeliveryProbe.StageAsync(store, "before-", partitionKey, ct).ConfigureAwait(false);
		}

		// A real snapshot of the rows, read from the emulator, handed to the subscription's own callback
		// from inside the call that opens the listener. The listener returned is real and delivers nothing.
		var snapshot = await _fixture.Db.Collection(options.CollectionName)
			.WhereEqualTo("isPublished", false)
			.OrderBy("createdAt")
			.GetSnapshotAsync(ct).ConfigureAwait(false);
		snapshot.Count.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);

		var subscription = new FirestoreOutboxListenerSubscription(
			_fixture.Db,
			options,
			NullLogger.Instance,
			(query, onSnapshot) =>
			{
				onSnapshot(snapshot);
				return query.Listen(static _ => { });
			});

		await using (subscription.ConfigureAwait(false))
		{
			await subscription.StartAsync(ct).ConfigureAwait(false);

			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				var delivered = await tap
					.WaitForAsync("before-", CloudOutboxPushDeliveryProbe.Staged, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

				delivered.ShouldBeTrue(
					"the snapshot was handed to the subscription while it was starting and must be delivered. "
					+ "A subscription that marks itself active only after opening the listener discards it.");
			}
		}
	}

	/// <summary>
	/// A listener that stops after an error receives no further snapshots. The enumeration must throw the
	/// listener's exception; ending silently, or waiting forever, reads to the consumer as an idle outbox.
	/// </summary>
	[Fact]
	public async Task FaultTheEnumeration_WhenTheListenerStopsAfterAnError()
	{
		var ct = TestContext.Current.CancellationToken;
		var (_, options) = await CreateStoreAsync(null).ConfigureAwait(false);

		// A client over a channel to the same emulator whose Listen stream is refused with a status the
		// SDK does not retry.
		var emulator = _fixture.EmulatorHost;
		var address = emulator.Contains("://", StringComparison.Ordinal) ? emulator : $"http://{emulator}";
		using var channel = GrpcChannel.ForAddress(address);
		var client = await new FirestoreClientBuilder
		{
			CallInvoker = channel.CreateCallInvoker().Intercept(new RefuseListenInterceptor())
		}.BuildAsync(ct).ConfigureAwait(false);
		var refusingDb = FirestoreDb.Create(_fixture.ProjectId, client);

		var subscription = new FirestoreOutboxListenerSubscription(refusingDb, options, NullLogger.Instance);
		await using (subscription.ConfigureAwait(false))
		{
			await subscription.StartAsync(ct).ConfigureAwait(false);

			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				var fault = await Should.ThrowAsync<RpcException>(() => tap.Completion.WaitAsync(Bound, ct)).ConfigureAwait(false);
				fault.StatusCode.ShouldBe(StatusCode.PermissionDenied);
			}
		}
	}

	/// <summary>
	/// A document the subscription cannot read aborts the snapshot it arrived in. The rows after it in that
	/// snapshot are not delivered, so the enumeration must throw rather than carry on short.
	/// </summary>
	[Fact]
	public async Task FaultTheEnumeration_WhenADocumentInTheSnapshotCannotBeRead()
	{
		var ct = TestContext.Current.CancellationToken;
		var (store, options) = await CreateStoreAsync(null).ConfigureAwait(false);

		// Unpublished, ordered ahead of everything else, and carrying no message id.
		_ = await _fixture.Db.Collection(options.CollectionName).Document($"unreadable-{Guid.NewGuid():N}").SetAsync(
			new Dictionary<string, object>
			{
				["isPublished"] = false,
				["createdAt"] = "2000-01-01T00:00:00.0000000+00:00",
				["partitionKey"] = "pk"
			},
			cancellationToken: ct).ConfigureAwait(false);

		var subscription = await store.SubscribeToNewMessagesAsync(null, ct).ConfigureAwait(false);
		await using (subscription.ConfigureAwait(false))
		{
			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				_ = await Should.ThrowAsync<InvalidOperationException>(() => tap.Completion.WaitAsync(Bound, ct)).ConfigureAwait(false);
			}
		}
	}

	[Fact]
	public async Task RedeliverARow_WhenItsFailedSendIsRecorded_AndNotOtherwise()
	{
		var (store, _) = await CreateStoreAsync(null).ConfigureAwait(false);

		var (notRecorded, recorded) = await CloudOutboxPushDeliveryProbe
			.DeliveriesAfterAFailedSendAsync(store, TestContext.Current.CancellationToken).ConfigureAwait(false);

		recorded.ShouldBe(
			2,
			"recording a failure with IncrementRetryCountAsync rewrites the document, and that modification "
			+ "must put the still-unpublished row back on the feed. A listener that admits added documents "
			+ "only delivers it once.");
		notRecorded.ShouldBe(
			1,
			"a failed send that is never recorded writes nothing, so a running listener has nothing to "
			+ "deliver again. This is the documented gap; a restart, or GetPendingAsync, finds such a row.");
	}

	[Fact]
	public async Task NotDeliverARowAgain_WhenItIsMarkedPublished()
	{
		var (store, _) = await CreateStoreAsync(null).ConfigureAwait(false);

		var deliveries = await CloudOutboxPushDeliveryProbe
			.DeliveriesOfAPublishedRowAsync(store, TestContext.Current.CancellationToken).ConfigureAwait(false);

		deliveries.ShouldBe(1, "a published row leaves the listener's query and must not be delivered again");
	}

	[Fact]
	public async Task KnownGap_DeliverEveryRowToBothOfTwoSubscribers()
	{
		var collection = $"outbox_{Guid.NewGuid():N}";
		var (first, _) = await CreateStoreAsync(collection).ConfigureAwait(false);
		var (second, _) = await CreateStoreAsync(collection).ConfigureAwait(false);

		var (toFirst, toSecond) = await CloudOutboxPushDeliveryProbe
			.RowsDeliveredToTwoSubscribersAsync(first, second, TestContext.Current.CancellationToken).ConfigureAwait(false);

		toFirst.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
		toSecond.ShouldBe(
			CloudOutboxPushDeliveryProbe.Staged,
			"the listener holds no lease, so two subscribers on one collection each deliver every row");
	}

	private async Task<(FirestoreOutboxStore Store, FirestoreOutboxOptions Options)> CreateStoreAsync(string? collection)
	{
		_fixture.DockerAvailable.ShouldBeTrue("The Firestore emulator must be available -- never skipped.");

		var options = new FirestoreOutboxOptions
		{
			ProjectId = _fixture.ProjectId,
			EmulatorHost = _fixture.EmulatorHost,
			CollectionName = collection ?? $"outbox_{Guid.NewGuid():N}",
			CreateCollectionIfNotExists = false
		};

		var store = new FirestoreOutboxStore(Options.Create(options), NullLogger<FirestoreOutboxStore>.Instance);
		await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
		_created.Add((store, options.CollectionName));
		return (store, options);
	}

	/// <summary>Refuses the Listen stream with a status the SDK treats as permanent.</summary>
	private sealed class RefuseListenInterceptor : Interceptor
	{
		public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
			ClientInterceptorContext<TRequest, TResponse> context,
			AsyncDuplexStreamingCallContinuation<TRequest, TResponse> continuation) =>
			throw new RpcException(new Status(StatusCode.PermissionDenied, "listen refused by the test"));
	}
}
