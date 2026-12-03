// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.MongoDB;

using MongoDB.Bson;
using MongoDB.Driver;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Integration.Tests.Cdc;

/// <summary>
/// Real-MongoDB lock for the monotonic checkpoint write. A change-stream resume token's <c>_data</c> is a
/// hex-encoded key string that sorts in event order, so the store refuses a save whose token sorts before
/// the stored one, and the refusal is decided by the server's own filter rather than a read-then-write.
/// </summary>
/// <remarks>
/// RED against the unconditional upsert: the refusal arms observed <c>Advanced</c> and a regressed
/// read-back. Docker is a hard requirement; a missing container fails rather than skips.
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.MongoDB)]
[Trait("Infrastructure", TestInfrastructure.MongoDB)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class MongoDbCdcStateStoreMonotonicCheckpointShould
{
	private readonly MongoDbContainerFixture _fixture;

	public MongoDbCdcStateStoreMonotonicCheckpointShould(MongoDbContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task RefuseAnEarlierResumeTokenAndKeepTheStoredOne()
	{
		var (store, consumer) = CreateStore();

		(await SaveAsync(store, consumer, "82000002")).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await SaveAsync(store, consumer, "82000001")).ShouldBe(CdcPositionSaveOutcome.RefusedAsStale);

		(await ReadAsync(store, consumer)).ShouldBe("82000002");
	}

	[Fact]
	public async Task AdmitALaterResumeTokenAndTheSameToken()
	{
		var (store, consumer) = CreateStore();

		(await SaveAsync(store, consumer, "82000001")).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await SaveAsync(store, consumer, "82000001")).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await SaveAsync(store, consumer, "82000003")).ShouldBe(CdcPositionSaveOutcome.Advanced);

		(await ReadAsync(store, consumer)).ShouldBe("82000003");
	}

	[Fact]
	public async Task NotThrowAndNotRegressThroughTheTypedOverload()
	{
		var (store, consumer) = CreateStore();

		await store.SavePositionAsync(consumer, Position("82000002"), CancellationToken.None);
		await store.SavePositionAsync(consumer, Position("82000001"), CancellationToken.None);

		(await ReadAsync(store, consumer)).ShouldBe("82000002");
	}

	[Fact]
	public async Task NotRegressANamespaceStateEntryAndNotCountTheRefusedEvents()
	{
		var (store, consumer) = CreateStore();

		await store.SaveStateAsync(Entry(consumer, "db.orders", "82000002", 5), CancellationToken.None);
		await store.SaveStateAsync(Entry(consumer, "db.orders", "82000001", 7), CancellationToken.None);

		var entry = (await store.GetAllStatesAsync(consumer, CancellationToken.None)).ShouldHaveSingleItem();
		MongoDbCdcPosition.FromString(entry.ResumeToken).ResumeToken!["_data"].AsString.ShouldBe("82000002");
		entry.EventCount.ShouldBe(5);

		// Liveness: a later token is written and counted.
		await store.SaveStateAsync(Entry(consumer, "db.orders", "82000003", 1), CancellationToken.None);
		entry = (await store.GetAllStatesAsync(consumer, CancellationToken.None)).ShouldHaveSingleItem();
		MongoDbCdcPosition.FromString(entry.ResumeToken).ResumeToken!["_data"].AsString.ShouldBe("82000003");
		entry.EventCount.ShouldBe(6);
	}

	[Fact]
	public async Task GuardTheCheckpointAgainstAStateEntryWithoutANamespace()
	{
		var (store, consumer) = CreateStore();

		(await SaveAsync(store, consumer, "82000002")).ShouldBe(CdcPositionSaveOutcome.Advanced);
		await store.SaveStateAsync(Entry(consumer, null, "82000001", 1), CancellationToken.None);

		(await ReadAsync(store, consumer)).ShouldBe("82000002");
	}

	private static MongoDbCdcStateEntry Entry(string consumer, string? ns, string data, long count) => new()
	{
		ProcessorId = consumer,
		Namespace = ns,
		ResumeToken = Position(data).TokenString!,
		EventCount = count,
	};

	private static MongoDbCdcPosition Position(string data) => new(new BsonDocument("_data", data));

	private static Task<CdcPositionSaveOutcome> SaveAsync(MongoDbCdcStateStore store, string consumer, string data) =>
		((ICdcStateStore)store).SavePositionAsync(consumer, Position(data).ToChangePosition(), CancellationToken.None);

	private static async Task<string?> ReadAsync(MongoDbCdcStateStore store, string consumer)
	{
		var stored = await store.GetLastPositionAsync(consumer, CancellationToken.None);
		stored.IsValid.ShouldBeTrue();
		return stored.ResumeToken!["_data"].AsString;
	}

	private (MongoDbCdcStateStore Store, string Consumer) CreateStore()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"a MongoDB container must be available - the monotonic checkpoint lock is never skipped.");

		var store = new MongoDbCdcStateStore(
			new MongoClient(_fixture.ConnectionString),
			MsOptions.Create(new MongoDbCdcStateStoreOptions
			{
				DatabaseName = "excalibur_cdc_monotonic",
				CollectionName = $"cdc_state_{Guid.NewGuid():N}",
			}));

		return (store, $"proc-{Guid.NewGuid():N}");
	}
}
