// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc;
using Excalibur.Cdc.CosmosDb;

using Microsoft.Extensions.Logging.Abstractions;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Integration.Tests.Cdc;

/// <summary>
/// Real-Cosmos-emulator lock for the processor lease that fences CDC checkpoints. Two store instances stand
/// for two processor instances under one name: only the lease holder's checkpoint is written, the other's is
/// refused, and the lease passes to the waiting instance only after the holder stops renewing it.
/// </summary>
/// <remarks>
/// RED against the former unconditional upsert: the second instance's save reported <c>Advanced</c> and moved
/// the checkpoint backwards, and a superseded instance's save still applied.
/// </remarks>
[IntegrationTest]
// Starts a Cosmos emulator via CosmosDbCdcContainerFixture; the emulator-free shard filter
// excludes on this trait, so without it the class is admitted where no emulator exists.
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Infrastructure", TestInfrastructure.CosmosDb)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class CosmosDbCdcProcessorLeaseShould : IClassFixture<CosmosDbCdcContainerFixture>
{
	private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(2);

	private readonly CosmosDbCdcContainerFixture _fixture;

	public CosmosDbCdcProcessorLeaseShould(CosmosDbCdcContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task RefuseTheSecondInstancesCheckpointAndKeepTheHoldersPosition()
	{
		var containerId = NewContainerId();
		var name = $"proc-{Guid.NewGuid():N}";
		await using var holder = CreateStore(containerId);
		await using var other = CreateStore(containerId);

		(await Save(holder, name, "ct-2")).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await Save(other, name, "ct-1")).ShouldBe(CdcPositionSaveOutcome.Contended);

		(await holder.GetPositionAsync(name, CancellationToken.None))!.ContinuationToken.ShouldBe("ct-2");

		// Liveness: the holder keeps checkpointing.
		(await Save(holder, name, "ct-3")).ShouldBe(CdcPositionSaveOutcome.Advanced);
	}

	[Fact]
	public async Task NotHandTheLeaseOverWhileTheHolderKeepsRenewingIt()
	{
		var containerId = NewContainerId();
		var name = $"proc-{Guid.NewGuid():N}";
		await using var holder = CreateStore(containerId);
		await using var other = CreateStore(containerId);

		_ = await Save(holder, name, "ct-1");
		(await Save(other, name, "ct-0")).ShouldBe(CdcPositionSaveOutcome.Contended);

		for (var i = 2; i <= 4; i++)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(900)); // delay-ok: renewals spaced inside the lease duration
			(await Save(holder, name, $"ct-{i}")).ShouldBe(CdcPositionSaveOutcome.Advanced);
		}

		(await Save(other, name, "ct-0")).ShouldBe(CdcPositionSaveOutcome.Contended);
		(await holder.GetPositionAsync(name, CancellationToken.None))!.ContinuationToken.ShouldBe("ct-4");
	}

	[Fact]
	public async Task HandTheLeaseOverAfterTheHolderStopsAndFenceTheFormerHolderOut()
	{
		var containerId = NewContainerId();
		var name = $"proc-{Guid.NewGuid():N}";
		await using var former = CreateStore(containerId);
		await using var successor = CreateStore(containerId);

		_ = await Save(former, name, "ct-5");
		(await Save(successor, name, "ct-5")).ShouldBe(CdcPositionSaveOutcome.Contended);

		await Task.Delay(LeaseDuration + TimeSpan.FromSeconds(1)); // delay-ok: the former holder stops renewing

		(await Save(successor, name, "ct-6")).ShouldBe(CdcPositionSaveOutcome.Advanced);

		_ = await Should.ThrowAsync<CdcLeadershipSupersededException>(
			() => former.SavePositionAsync(name, CosmosDbCdcPosition.FromContinuationToken("ct-1"), CancellationToken.None));

		(await successor.GetPositionAsync(name, CancellationToken.None))!.ContinuationToken.ShouldBe("ct-6");
	}

	[Fact]
	public async Task LetOnlyTheLeaseHoldingProcessorReadTheFeed()
	{
		var stateContainerId = NewContainerId();
		var monitoredId = $"cdc-source-{Guid.NewGuid():N}";
		var name = $"proc-{Guid.NewGuid():N}";
		var database = _fixture.SystemTextJsonClient.GetDatabase(CosmosDbCdcContainerFixture.DatabaseId);
		var monitored = (await database.CreateContainerIfNotExistsAsync(monitoredId, "/pk")).Container;
		for (var i = 0; i < 3; i++)
		{
			_ = await monitored.CreateItemAsync(new Dictionary<string, object> { ["id"] = $"doc-{i}", ["pk"] = "p" });
		}

		await using var holderStore = CreateStore(stateContainerId);
		await using var otherStore = CreateStore(stateContainerId);
		await using var holder = CreateProcessor(holderStore, monitoredId, name);
		await using var other = CreateProcessor(otherStore, monitoredId, name);

		var holderSeen = 0;
		var otherSeen = 0;

		(await holder.ProcessBatchAsync((_, _) => { holderSeen++; return Task.CompletedTask; }, CancellationToken.None))
			.ShouldBe(3);
		// A batch saves nothing; the holder confirms what it handled, or its next batch re-reads it.
		await holder.ConfirmPositionAsync(
			await holder.GetCurrentPositionAsync(CancellationToken.None), CancellationToken.None);

		// A change arrives that neither has read. Only the holder may take it.
		_ = await monitored.CreateItemAsync(new Dictionary<string, object> { ["id"] = "doc-3", ["pk"] = "p" });

		(await other.ProcessBatchAsync((_, _) => { otherSeen++; return Task.CompletedTask; }, CancellationToken.None))
			.ShouldBe(0, "a second processor under the same name must stand by while the first holds the lease");
		otherSeen.ShouldBe(0);

		// Liveness: the holder keeps reading new changes.
		(await holder.ProcessBatchAsync((_, _) => { holderSeen++; return Task.CompletedTask; }, CancellationToken.None))
			.ShouldBe(1);
		holderSeen.ShouldBe(4);
	}

	private CosmosDbCdcProcessor CreateProcessor(CosmosDbCdcStateStore store, string monitoredId, string name) =>
		new(
			_fixture.SystemTextJsonClient,
			store,
			MsOptions.Create(new CosmosDbCdcOptions
			{
				ConnectionString = _fixture.ConnectionString,
				DatabaseId = CosmosDbCdcContainerFixture.DatabaseId,
				ContainerId = monitoredId,
				ProcessorName = name,
			}),
			NullLogger<CosmosDbCdcProcessor>.Instance);

	private static Task<CdcPositionSaveOutcome> Save(CosmosDbCdcStateStore store, string name, string token) =>
		((ICdcStateStore)store).SavePositionAsync(name, CosmosDbCdcPosition.FromContinuationToken(token), CancellationToken.None);

	private static string NewContainerId() => $"cdc-lease-{Guid.NewGuid():N}";

	private CosmosDbCdcStateStore CreateStore(string containerId)
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"a CosmosDb emulator container must be available - the processor lease lock is never skipped.");

		return new CosmosDbCdcStateStore(
			_fixture.Client,
			MsOptions.Create(new CosmosDbCdcStateStoreOptions
			{
				DatabaseId = CosmosDbCdcContainerFixture.DatabaseId,
				ContainerId = containerId,
				CreateContainerIfNotExists = true,
				LeaseDuration = LeaseDuration,
			}),
			NullLogger<CosmosDbCdcStateStore>.Instance);
	}
}
