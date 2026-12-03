// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Cdc.CosmosDb;

using Microsoft.Extensions.Logging.Abstractions;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Integration.Tests.Cdc;

/// <summary>
/// Real-Cosmos-emulator lock: <see cref="CosmosDbAllVersionsChangeFeedProcessor"/> reads the all-versions-and-deletes
/// feed, so a create arrives as an Insert carrying its id, a replace as an Update, and a delete as a Delete.
/// </summary>
/// <remarks>
/// Reading the latest-version feed and parsing it as all-versions turns every change into an id-less Update and
/// never delivers a delete, because the latest-version feed has no delete record and no metadata envelope.
/// Never skipped.
/// </remarks>
[IntegrationTest]
// This class starts a Cosmos emulator through CosmosDbCdcContainerFixture, so it must carry the
// emulator trait as well: the emulator-free shard filter excludes on this trait, and without it the
// class is admitted on a path that provides no emulator.
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Infrastructure", TestInfrastructure.CosmosDb)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class CosmosDbAllVersionsChangeFeedProcessorShould : IClassFixture<CosmosDbCdcContainerFixture>
{
	private readonly CosmosDbCdcContainerFixture _fixture;

	public CosmosDbAllVersionsChangeFeedProcessorShould(CosmosDbCdcContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task DeliverAnInsertWithItsId_AnUpdate_AndADelete()
	{
		var database = _fixture.SystemTextJsonClient.GetDatabase(CosmosDbCdcContainerFixture.DatabaseId);
		var monitoredId = $"avad-src-{Guid.NewGuid():N}";
		var leaseId = $"avad-lease-{Guid.NewGuid():N}";
		var monitored = (await database.CreateContainerIfNotExistsAsync(new Microsoft.Azure.Cosmos.ContainerProperties(monitoredId, "/pk")
		{
			// The all-versions-and-deletes feed is retained only for a container that opts in.
			ChangeFeedPolicy = new Microsoft.Azure.Cosmos.ChangeFeedPolicy { FullFidelityRetention = TimeSpan.FromMinutes(10) },
		})).Container;
		_ = await database.CreateContainerIfNotExistsAsync(leaseId, "/id");

		var seen = new ConcurrentQueue<CosmosDbDataChangeEvent>();
		var deleteSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		await using var processor = new CosmosDbAllVersionsChangeFeedProcessor(
			_fixture.SystemTextJsonClient,
			MsOptions.Create(new CosmosDbCdcOptions
			{
				ConnectionString = _fixture.ConnectionString,
				DatabaseId = CosmosDbCdcContainerFixture.DatabaseId,
				ContainerId = monitoredId,
				PartitionKeyPath = "/pk",
			}),
			MsOptions.Create(new CosmosDbAllVersionsChangeFeedOptions
			{
				LeaseContainer = leaseId,
				ProcessorName = $"avad-{Guid.NewGuid():N}",
				FeedPollInterval = TimeSpan.FromMilliseconds(250),
			}),
			NullLogger<CosmosDbAllVersionsChangeFeedProcessor>.Instance);

		await processor.StartAsync(
			(change, _) =>
			{
				seen.Enqueue(change);
				if (change.ChangeType == CosmosDbDataChangeType.Delete)
				{
					deleteSeen.TrySetResult();
				}

				return Task.CompletedTask;
			},
			CancellationToken.None);

		// The all-versions feed starts at the moment the processor initialises its leases.
		await Task.Delay(TimeSpan.FromSeconds(5)); // delay-ok: lets the processor take its lease before the writes

		_ = await monitored.CreateItemAsync(new Dictionary<string, object> { ["id"] = "doc-1", ["pk"] = "p", ["n"] = 1 });
		_ = await monitored.UpsertItemAsync(new Dictionary<string, object> { ["id"] = "doc-1", ["pk"] = "p", ["n"] = 2 });
		_ = await monitored.DeleteItemAsync<object>("doc-1", new Microsoft.Azure.Cosmos.PartitionKey("p"));

		_ = await Task.WhenAny(deleteSeen.Task, Task.Delay(TimeSpan.FromSeconds(60)));
		await processor.StopAsync(CancellationToken.None);

		var changes = seen.ToArray();
		changes.Select(c => c.ChangeType).ShouldBe(
			[CosmosDbDataChangeType.Insert, CosmosDbDataChangeType.Update, CosmosDbDataChangeType.Delete],
			$"delivered: [{string.Join(", ", changes.Select(c => $"{c.ChangeType}:{c.DocumentId}"))}]");
		changes.ShouldAllBe(c => c.DocumentId == "doc-1", "every change, the delete included, must carry the document id");
		changes.ShouldAllBe(c => c.Lsn > 0, "every change must carry its log sequence number");
		changes[2].PartitionKey.ShouldBe("p", "a delete must carry the partition key from the feed metadata");
	}
}
