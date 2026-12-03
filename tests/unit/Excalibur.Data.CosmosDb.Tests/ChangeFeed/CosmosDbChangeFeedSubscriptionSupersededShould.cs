// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.Data.CosmosDb;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.CosmosDb.Tests.ChangeFeed;

/// <summary>
/// A subscription whose checkpoint another reader has moved must stop and leave the stored token alone;
/// one whose checkpoint nobody else touched must keep advancing it. Which subscriptions are "the same
/// reader" is decided by the checkpoint key: database, container and document type.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "ChangeFeed")]
public sealed class CosmosDbChangeFeedSubscriptionSupersededShould
{
	private static readonly string OrderKey = $"cf|db|orders|{typeof(SupersededFeedOrder)}";

	[Fact]
	public async Task StopAndLeaveTheStoredTokenUnchanged_WhenAnotherWriterMovedTheCheckpoint()
	{
		var store = new InMemoryChangeFeedCheckpointStore();
		await using var sut = CreateSubscription<SupersededFeedOrder>(store);
		await sut.StartAsync(CancellationToken.None);

		await using var changes = sut.ReadChangesAsync(CancellationToken.None).GetAsyncEnumerator();
		(await changes.MoveNextAsync()).ShouldBeTrue();

		// The subscription loaded "no checkpoint"; a second instance checkpoints before this one does.
		(await store.AdvanceAsync(OrderKey, null, "other-instance", CancellationToken.None))
			.ShouldBe(CheckpointAdvanceOutcome.Advanced);

		var exception = await Should.ThrowAsync<ChangeFeedCheckpointSupersededException>(
			async () => await changes.MoveNextAsync());

		exception.CheckpointKey.ShouldBe(OrderKey);
		sut.IsActive.ShouldBeFalse();
		(await store.LoadAsync(OrderKey, CancellationToken.None)).ShouldBe("other-instance");
	}

	[Fact]
	public async Task KeepAdvancing_WhenNoOtherWriterMovedTheCheckpoint()
	{
		var store = new InMemoryChangeFeedCheckpointStore();
		await using var sut = CreateSubscription<SupersededFeedOrder>(store);

		await ReadAsync(sut, pages: 3);

		sut.IsActive.ShouldBeTrue();
		(await store.LoadAsync(OrderKey, CancellationToken.None)).ShouldBe("page-2");
	}

	[Fact]
	public async Task KeepSeparateCheckpoints_ForTwoDocumentTypesOverOneContainer()
	{
		var store = new InMemoryChangeFeedCheckpointStore();
		await using var orders = CreateSubscription<SupersededFeedOrder>(store);
		await using var invoices = CreateSubscription<SupersededFeedInvoice>(store);

		// Interleaved: each loads "no checkpoint" before the other has advanced.
		await using var orderChanges = await StartReadingAsync(orders);
		await using var invoiceChanges = await StartReadingAsync(invoices);
		(await orderChanges.MoveNextAsync()).ShouldBeTrue();
		(await invoiceChanges.MoveNextAsync()).ShouldBeTrue();
		(await orderChanges.MoveNextAsync()).ShouldBeTrue();
		(await invoiceChanges.MoveNextAsync()).ShouldBeTrue();

		orders.IsActive.ShouldBeTrue();
		invoices.IsActive.ShouldBeTrue();
		(await store.LoadAsync(OrderKey, CancellationToken.None)).ShouldBe("page-2");
		(await store.LoadAsync($"cf|db|orders|{typeof(SupersededFeedInvoice)}", CancellationToken.None)).ShouldBe("page-2");
	}

	[Fact]
	public async Task KeepSeparateCheckpoints_ForSameNamedContainersInTwoDatabases()
	{
		var store = new InMemoryChangeFeedCheckpointStore();
		await using var first = CreateSubscription<SupersededFeedOrder>(store, database: "db");
		await using var second = CreateSubscription<SupersededFeedOrder>(store, database: "db-2");

		await using var firstChanges = await StartReadingAsync(first);
		await using var secondChanges = await StartReadingAsync(second);
		(await firstChanges.MoveNextAsync()).ShouldBeTrue();
		(await secondChanges.MoveNextAsync()).ShouldBeTrue();

		first.IsActive.ShouldBeTrue();
		second.IsActive.ShouldBeTrue();
	}

	[Fact]
	public async Task StopTheSecond_WhenTwoSubscriptionsHaveTheSameIdentity()
	{
		var store = new InMemoryChangeFeedCheckpointStore();
		await using var first = CreateSubscription<SupersededFeedOrder>(store);
		await using var second = CreateSubscription<SupersededFeedOrder>(store);

		await using var firstChanges = await StartReadingAsync(first);
		await using var secondChanges = await StartReadingAsync(second);
		(await firstChanges.MoveNextAsync()).ShouldBeTrue();

		_ = await Should.ThrowAsync<ChangeFeedCheckpointSupersededException>(
			async () => await secondChanges.MoveNextAsync());

		first.IsActive.ShouldBeTrue();
		second.IsActive.ShouldBeFalse();
		(await store.LoadAsync(OrderKey, CancellationToken.None)).ShouldBe("page-1");
	}

	private static async Task ReadAsync<TDocument>(CosmosDbChangeFeedSubscription<TDocument> subscription, int pages)
		where TDocument : class, new()
	{
		await using var changes = await StartReadingAsync(subscription);
		for (var i = 1; i < pages; i++)
		{
			(await changes.MoveNextAsync()).ShouldBeTrue();
		}
	}

	// Starts the subscription and reads its first page, which loads the checkpoint.
	private static async Task<IAsyncEnumerator<IChangeFeedEvent<TDocument>>> StartReadingAsync<TDocument>(
		CosmosDbChangeFeedSubscription<TDocument> subscription)
		where TDocument : class, new()
	{
		await subscription.StartAsync(CancellationToken.None);
		var changes = subscription.ReadChangesAsync(CancellationToken.None).GetAsyncEnumerator();
		(await changes.MoveNextAsync()).ShouldBeTrue();
		return changes;
	}

	// A feed that serves one document per page, with continuation tokens page-1, page-2, ...
	private static CosmosDbChangeFeedSubscription<TDocument> CreateSubscription<TDocument>(
		IChangeFeedCheckpointStore store, string database = "db")
		where TDocument : class, new()
	{
		var page = 0;
		var iterator = A.Fake<FeedIterator<TDocument>>();
		_ = A.CallTo(() => iterator.HasMoreResults).Returns(true);
		_ = A.CallTo(() => iterator.ReadNextAsync(A<CancellationToken>._)).ReturnsLazily(() =>
		{
			var response = A.Fake<FeedResponse<TDocument>>();
			_ = A.CallTo(() => response.Count).Returns(1);
			_ = A.CallTo(() => response.ContinuationToken).Returns($"page-{++page}");
			_ = A.CallTo(() => response.GetEnumerator())
				.ReturnsLazily(() => new List<TDocument> { new() }.GetEnumerator());
			return Task.FromResult(response);
		});

		var container = A.Fake<Container>();
		_ = A.CallTo(() => container.Id).Returns("orders");
		_ = A.CallTo(() => container.Database.Id).Returns(database);
		_ = A.CallTo(() => container.GetChangeFeedIterator<TDocument>(
				A<ChangeFeedStartFrom>._, A<ChangeFeedMode>._, A<ChangeFeedRequestOptions>._))
			.Returns(iterator);

		return new CosmosDbChangeFeedSubscription<TDocument>(
			container, new ChangeFeedOptions(), NullLogger.Instance, store);
	}
}

/// <summary>Document type served by the faked feed.</summary>
public sealed class SupersededFeedOrder
{
	public string Id { get; set; } = "o";
}

/// <summary>A second document type read from the same container.</summary>
public sealed class SupersededFeedInvoice
{
	public string Id { get; set; } = "i";
}
