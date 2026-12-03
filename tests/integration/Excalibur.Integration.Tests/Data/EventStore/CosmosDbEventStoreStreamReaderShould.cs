// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.CosmosDb;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// The <see cref="IEventStoreStreamReader"/> contract on a real Cosmos DB emulator, plus the arms specific to
/// how this store observes current state: reading writes nothing, readers do not starve an appender, and a
/// replica that has not applied every version up to the observed head is refused.
/// </summary>
[Collection(CosmosDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbEventStoreStreamReaderShould : EventStoreStreamReaderShouldBase, IAsyncLifetime
{
	private readonly CosmosDbEventStoreContainerFixture _fixture;
	private readonly string _containerName = "stream_reader_" + Guid.NewGuid().ToString("N");

	public CosmosDbEventStoreStreamReaderShould(CosmosDbEventStoreContainerFixture fixture) => _fixture = fixture;

	public ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("The stream reader's guarantees are properties of the real store; never skipped.");
		return ValueTask.CompletedTask;
	}

	public async ValueTask DisposeAsync() => await _fixture.DeleteContainerAsync(_containerName);

	protected override IEventStore CreateStore(
		ITenantContext tenantContext,
		Func<IReadOnlyList<CloudStoredEvent>, IReadOnlyList<CloudStoredEvent>>? pageInterceptor = null) =>
		CreateCosmosStore(tenantContext, pageInterceptor);

	/// <summary>
	/// Observing the head writes nothing: the head document keeps its ETag across reads, so a reader can
	/// never invalidate an append's conditional admission or another reader's observation.
	/// </summary>
	[Fact]
	public async Task LeaveTheHeadEtagUnchangedWhenReading()
	{
		await SeedAsync(2);
		var container = _fixture.Client.GetContainer(_fixture.DatabaseName, _containerName);
		var partition = new Microsoft.Azure.Cosmos.PartitionKey(TenantScopedKey.Compose(Tenant, AggregateType, AggregateId));
		var before = (await container.ReadItemAsync<EventDocument>(CosmosDbEventStore.HeadDocumentId, partition)).ETag;
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));

		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(1);
		(await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None)).Count.ShouldBe(2);

		(await container.ReadItemAsync<EventDocument>(CosmosDbEventStore.HeadDocumentId, partition)).ETag.ShouldBe(before);
	}

	/// <summary>
	/// Every version up to the established head is committed, so a page missing its tail was answered by a
	/// replica that had not applied it. Returning it would present a lagging replica as current state.
	/// </summary>
	[Fact]
	public async Task RefuseAPageThatStopsShortOfTheEstablishedHead()
	{
		await SeedAsync(3);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant), rows => [.. rows.Take(2)]));

		await Should.ThrowAsync<InvalidOperationException>(
			async () => await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None));
	}

	/// <summary>
	/// A read never persists anything: probing a stream that was never written leaves the container exactly
	/// as it was, so a status poll for an unknown instance cannot accumulate documents carrying its id.
	/// </summary>
	[Fact]
	public async Task LeaveTheContainerUnchangedWhenReadingANeverWrittenStream()
	{
		await SeedAsync(1);
		var before = await CountDocumentsAsync();
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));

		(await reader.GetHeadAsync(Alpha, "never-written", AggregateType, CancellationToken.None)).ShouldBe(-1);
		(await reader.LoadPageAsync(Alpha, "never-written", AggregateType, -1, 10, CancellationToken.None)).ShouldBeEmpty();

		(await CountDocumentsAsync()).ShouldBe(before);
	}

	/// <summary>
	/// Readers polling a stream while it is appended to must not starve the appender. On the emulator this
	/// exercises the ETag race between a reader's head barrier and an append's conditional batch; replica lag
	/// is not reproducible here and only a real multi-replica account can show that half of the race.
	/// </summary>
	[Fact]
	public async Task LetAppendsCompleteWhileReadersPollTheStream()
	{
		await SeedAsync(1);
		using var stop = new CancellationTokenSource();
		var readers = Enumerable.Range(0, 6).Select(index => Task.Run(async () =>
		{
			var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));
			while (!stop.IsCancellationRequested)
			{
				var head = await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None);
				try
				{
					_ = await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, (int)head + 1, CancellationToken.None);
				}
				catch (InvalidOperationException)
				{
					// A page refused because an append landed between the two reads is a correct, retryable answer.
				}
			}
		})).ToArray();

		var appender = CreateStore(new FixedTestTenantContext(Tenant));
		var outcomes = new List<AppendOutcome>();
		try
		{
			for (var version = 0L; version < 15; version++)
			{
				var result = await appender.AppendAsync(AggregateId, AggregateType,
					[new global::Tests.Shared.Conformance.EventStore.TestDomainEvent { AggregateId = AggregateId, EventId = $"a{version}" }],
					version, CancellationToken.None);
				outcomes.Add(result.Outcome);
			}
		}
		finally
		{
			await stop.CancelAsync();
			await Task.WhenAll(readers);
		}

		outcomes.ShouldAllBe(outcome => outcome == AppendOutcome.Committed);
	}

	private async Task<long> CountDocumentsAsync()
	{
		using var iterator = _fixture.Client.GetContainer(_fixture.DatabaseName, _containerName)
			.GetItemQueryIterator<long>("SELECT VALUE COUNT(1) FROM c");
		long count = 0;
		while (iterator.HasMoreResults)
		{
			foreach (var value in await iterator.ReadNextAsync())
			{
				count += value;
			}
		}

		return count;
	}

	/// <summary>The capability is published by the store the shipped registration resolves.</summary>
	[Fact]
	public async Task PublishTheReaderThroughTheRegisteredStore()
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton<ITenantContext>(new FixedTestTenantContext(Tenant));
		_ = services.AddExcalibur(x => x.AddEventSourcing(es => es.UseCosmosDb(cosmos =>
			_ = cosmos.Client(_fixture.Client).DatabaseName(_fixture.DatabaseName).ContainerName(_containerName))));
		await using var provider = services.BuildServiceProvider();

		var reader = Reader(provider.GetRequiredService<IEventStore>());
		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(-1);
	}

	private CosmosDbEventStore CreateCosmosStore(
		ITenantContext tenantContext,
		Func<IReadOnlyList<CloudStoredEvent>, IReadOnlyList<CloudStoredEvent>>? pageInterceptor) =>
		new(_fixture.Client,
			Options.Create(new CosmosDbEventStoreOptions
			{
				DatabaseName = _fixture.DatabaseName,
				EventsContainerName = _containerName,
				CreateContainerIfNotExists = true,
			}),
			NullLogger<CosmosDbEventStore>.Instance,
			tenantContext)
		{
			StreamPageInterceptor = pageInterceptor,
		};
}
