// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc;
using Excalibur.Cdc.MongoDB;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;
using MongoDB.Driver;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.MongoDB;

/// <summary>
/// Real-MongoDB lock for a resume point that is no longer in the oplog. The saved token is a real server
/// token whose cluster time has been rewritten to 1970, so the server itself reports the lost history.
/// </summary>
[IntegrationTest]
[Collection(ContainerCollections.MongoDB)]
[Trait(TraitNames.Component, TestComponents.CDC)]
[Trait("Database", "MongoDB")]
[Trait("SubComponent", "StalePositionRecovery")]
[Trait(TraitNames.Category, TestCategories.Integration)]
public sealed class MongoDbCdcLostResumePointIntegrationShould : IntegrationTestBase
{
	private readonly MongoDbContainerFixture _fixture;

	public MongoDbCdcLostResumePointIntegrationShould(MongoDbContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task StopWithTheServersLostHistoryCodeWhenNoRecoveryIsConfigured()
	{
		await using var scope = await ArrangeAsync();

		var ex = await Should.ThrowAsync<MongoException>(
			() => scope.Processor(null).ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None));

		MongoDbStalePositionDetector.GetStalePositionErrorCode(ex).ShouldNotBeNull(
			$"the server's error must be classified as a lost resume point; got {ex.GetType().Name}: {ex.Message}");
	}

	[Fact]
	public async Task ReopenAtTheCurrentTimeAndDeliverNewChangesWhenTheStrategyIsFallbackToLatest()
	{
		await using var scope = await ArrangeAsync();
		var recovery = new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToLatest };
		var seen = new List<string>();

		for (var attempt = 0; attempt < 10 && !seen.Contains("after"); attempt++)
		{
			await using var processor = scope.Processor(recovery);
			var run = processor.ProcessBatchAsync(
				(change, _) =>
				{
					seen.Add(change.FullDocument?["tag"].AsString ?? string.Empty);
					return Task.CompletedTask;
				},
				CancellationToken.None);
			await Task.Delay(TimeSpan.FromMilliseconds(300)); // delay-ok: lets the reopened watch start before the insert
			await scope.Collection.InsertOneAsync(new BsonDocument { ["tag"] = "after" });
			_ = await run;
		}

		seen.ShouldContain("after", "after recovering, the processor must deliver changes made from now on");
	}

	[Fact]
	public async Task StopWhenTheStrategyIsFallbackToEarliestBecauseAChangeStreamCannotOpenBeforeTheOplog()
	{
		await using var scope = await ArrangeAsync();
		var recovery = new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToEarliest };

		_ = await Should.ThrowAsync<MongoException>(
			() => scope.Processor(recovery).ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None));
	}

	private async Task<Scope> ArrangeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("the lost-resume-point lock needs a real replica set and is never skipped.");

		var client = new MongoClient(_fixture.ConnectionString);
		var databaseName = $"cdc_lost_{Guid.NewGuid():N}";
		var collection = client.GetDatabase(databaseName).GetCollection<BsonDocument>("orders");

		// A real token: open a stream, write, read the event's token.
		BsonDocument token;
		using (var stream = await collection.WatchAsync())
		{
			await collection.InsertOneAsync(new BsonDocument { ["tag"] = "seed" });
			while (true)
			{
				_ = await stream.MoveNextAsync();
				var first = stream.Current.FirstOrDefault();
				if (first is not null)
				{
					token = first.ResumeToken;
					break;
				}
			}
		}

		// The key string starts with 0x82 and the 8-byte cluster time; set it to (1, 1) -- far before the oplog.
		var data = token["_data"].AsString;
		var stale = new BsonDocument("_data", data[..2] + "0000000100000001" + data[18..]);

		var store = new MongoDbCdcStateStore(
			client,
			MsOptions.Create(new MongoDbCdcStateStoreOptions { DatabaseName = databaseName, CollectionName = "cdc_state" }));
		await store.SavePositionAsync("lost", new MongoDbCdcPosition(stale), CancellationToken.None);

		return new Scope(client, databaseName, collection, store);
	}

	private sealed class Scope(MongoClient client, string databaseName, IMongoCollection<BsonDocument> collection, MongoDbCdcStateStore store)
		: IAsyncDisposable
	{
		public IMongoCollection<BsonDocument> Collection { get; } = collection;

		public MongoDbCdcProcessor Processor(CdcOptions? recovery) => new(
			client,
			MsOptions.Create(new MongoDbCdcOptions
			{
				DatabaseName = databaseName,
				CollectionNames = ["orders"],
				ProcessorId = "lost",
				BatchSize = 1,
				ChangeStream = new MongoDbChangeStreamOptions
				{
					OperationTypes = ["insert"],
					FullDocument = true,
					MaxAwaitTime = TimeSpan.FromSeconds(1),
				},
			}),
			store,
			NullLogger<MongoDbCdcProcessor>.Instance,
			cdcOptions: recovery is null ? null : MsOptions.Create(recovery));

		public async ValueTask DisposeAsync()
		{
			await store.DisposeAsync();
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await client.DropDatabaseAsync(databaseName, cts.Token);
		}
	}
}
