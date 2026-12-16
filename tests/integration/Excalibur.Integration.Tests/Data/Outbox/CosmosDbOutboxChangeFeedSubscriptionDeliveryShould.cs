// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.Outbox.CosmosDb;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// What the Cosmos DB outbox change-feed subscription delivers and what it does not, against the emulator.
/// The arms named <c>KnownGap_</c> pin a loss the package documents; they are expected to change when
/// delivery is rebuilt on the claim.
/// </summary>
/// <remarks>NOT skip-gated. A Docker-unavailable run fails rather than passing vacuously.</remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbOutboxChangeFeedSubscriptionDeliveryShould
	: IClassFixture<CosmosDbOutboxStoreContainerFixture>, IAsyncLifetime
{
	private readonly CosmosDbOutboxStoreContainerFixture _fixture;
	private readonly List<(CosmosDbOutboxStore Store, string ContainerName)> _created = [];

	public CosmosDbOutboxChangeFeedSubscriptionDeliveryShould(CosmosDbOutboxStoreContainerFixture fixture) => _fixture = fixture;

	public ValueTask InitializeAsync() => ValueTask.CompletedTask;

	public async ValueTask DisposeAsync()
	{
		var containers = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (store, container) in _created)
		{
			await store.DisposeAsync().ConfigureAwait(false);
			_ = containers.Add(container);
		}

		foreach (var container in containers)
		{
			await _fixture.CleanupContainerAsync(container).ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task DeliverRowsStoredBeforeASubscription_OnDefaultOptions()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var (stored, delivered) = await CloudOutboxPushDeliveryProbe
			.RowsStoredBeforeSubscribingAsync(store, options: null, TestContext.Current.CancellationToken).ConfigureAwait(false);

		stored.ShouldBe(CloudOutboxPushDeliveryProbe.Staged, "every staged row must still be unpublished in the container");
		delivered.ShouldBe(
			CloudOutboxPushDeliveryProbe.Staged,
			"the default start position reads the container from its start, so rows written before the "
			+ "subscription are delivered. A default that skipped them would lose them with no way to "
			+ "recover from the feed. RED-detects ChangeFeedOptions.StartPosition reverting to Now.");
	}

	[Fact]
	public async Task NotDeliverRowsStoredBeforeASubscription_WhenStartedFromNow()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var (stored, delivered) = await CloudOutboxPushDeliveryProbe.RowsStoredBeforeSubscribingAsync(
			store,
			new ChangeFeedOptions { Position = ChangeFeedPosition.Now },
			TestContext.Current.CancellationToken).ConfigureAwait(false);

		stored.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
		delivered.ShouldBe(
			0,
			"Now is the opt-in that skips the container's history; this is the other side of the default "
			+ "arm above, and without it a subscription ignoring StartPosition entirely would pass both.");
	}

	[Fact]
	public async Task RedeliverARow_WhenItsFailedSendIsRecorded_AndNotOtherwise()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var (notRecorded, recorded) = await CloudOutboxPushDeliveryProbe
			.DeliveriesAfterAFailedSendAsync(store, TestContext.Current.CancellationToken).ConfigureAwait(false);

		recorded.ShouldBe(2, "recording a failure with IncrementRetryCountAsync rewrites the document, which puts it back on the feed");
		notRecorded.ShouldBe(
			1,
			"a failed send that is never recorded writes nothing, so the feed has nothing to deliver again. "
			+ "This is the documented gap; GetPendingAsync is how such a row is found.");
	}

	[Fact]
	public async Task NotDeliverARowAgain_WhenItIsMarkedPublished()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var deliveries = await CloudOutboxPushDeliveryProbe
			.DeliveriesOfAPublishedRowAsync(store, TestContext.Current.CancellationToken).ConfigureAwait(false);

		deliveries.ShouldBe(1, "the update written by MarkAsPublishedAsync carries a published document and must not be delivered");
	}

	[Fact]
	public async Task KnownGap_DeliverEveryRowToBothOfTwoSubscribers()
	{
		var container = $"outbox_{Guid.NewGuid():N}";
		var first = await CreateStoreAsync(container).ConfigureAwait(false);
		var second = await CreateStoreAsync(container).ConfigureAwait(false);

		var (toFirst, toSecond) = await CloudOutboxPushDeliveryProbe
			.RowsDeliveredToTwoSubscribersAsync(first, second, TestContext.Current.CancellationToken).ConfigureAwait(false);

		toFirst.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
		toSecond.ShouldBe(
			CloudOutboxPushDeliveryProbe.Staged,
			"with no checkpoint store configured the subscription holds nothing that excludes a second reader");
	}

	/// <summary>
	/// The query the documentation gives a consumer for finding stored-but-unpublished rows.
	/// </summary>
	[Fact]
	public async Task FindStoredButUnpublishedRows_WithTheDocumentedCrossPartitionQuery()
	{
		var ct = TestContext.Current.CancellationToken;
		var store = await CreateStoreAsync(null).ConfigureAwait(false);
		var containerName = _created[^1].ContainerName;
		var firstPartition = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var secondPartition = new PartitionKey($"pk-{Guid.NewGuid():N}");

		var unpublished = new List<string>
		{
			await CloudOutboxPushDeliveryProbe.StageAsync(store, "row-", firstPartition, ct).ConfigureAwait(false),
			await CloudOutboxPushDeliveryProbe.StageAsync(store, "row-", secondPartition, ct).ConfigureAwait(false)
		};
		var published = await CloudOutboxPushDeliveryProbe.StageAsync(store, "row-", firstPartition, ct).ConfigureAwait(false);
		(await store.MarkAsPublishedAsync(published, firstPartition, ct).ConfigureAwait(false)).Success.ShouldBeTrue();

		using var client = new Microsoft.Azure.Cosmos.CosmosClient(
			_fixture.ConnectionString,
			new Microsoft.Azure.Cosmos.CosmosClientOptions { ConnectionMode = Microsoft.Azure.Cosmos.ConnectionMode.Gateway, HttpClientFactory = () => _fixture.EmulatorHttpClient });
		var container = client.GetContainer(_fixture.DatabaseName, containerName);

		var found = new List<string>();
		using var iterator = container.GetItemQueryIterator<string>(
			new Microsoft.Azure.Cosmos.QueryDefinition("SELECT VALUE c.id FROM c WHERE c.isPublished = false"));
		while (iterator.HasMoreResults)
		{
			found.AddRange(await iterator.ReadNextAsync(ct).ConfigureAwait(false));
		}

		found.Order(StringComparer.Ordinal).ShouldBe(unpublished.Order(StringComparer.Ordinal));
	}

	private async Task<CosmosDbOutboxStore> CreateStoreAsync(string? container)
	{
		_fixture.DockerAvailable.ShouldBeTrue("The Cosmos DB emulator must be available -- never skipped.");

		container ??= $"outbox_{Guid.NewGuid():N}";
		var options = new CosmosDbOutboxOptions
		{
			DatabaseName = _fixture.DatabaseName,
			ContainerName = container,
			CreateContainerIfNotExists = true,
			UseDirectMode = false,
			HttpClientFactory = () => _fixture.EmulatorHttpClient,
			Connection = new CosmosDbOutboxConnectionOptions { ConnectionString = _fixture.ConnectionString }
		};

		var store = new CosmosDbOutboxStore(Options.Create(options), NullLogger<CosmosDbOutboxStore>.Instance);
		await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
		_created.Add((store, container));
		return store;
	}
}
