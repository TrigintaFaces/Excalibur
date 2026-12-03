// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Firestore;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// The <see cref="IEventStoreStreamReader"/> contract on a real Firestore emulator.
/// </summary>
/// <remarks>
/// The emulator is a single process, so the cross-instance read-after-write arm cannot observe a stale
/// replica here; currency on Firestore rests on its reads being standalone strongly consistent queries,
/// which is stated in the reader's remarks rather than demonstrated by this suite.
/// </remarks>
[Collection(FirestoreEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "Firestore")]
public sealed class FirestoreEventStoreStreamReaderShould : EventStoreStreamReaderShouldBase, IAsyncLifetime
{
	private readonly FirestoreEventStoreContainerFixture _fixture;
	private readonly string _collectionName = $"stream_reader_{Guid.NewGuid():N}";

	public FirestoreEventStoreStreamReaderShould(FirestoreEventStoreContainerFixture fixture) => _fixture = fixture;

	public ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("The stream reader's guarantees are properties of the real store; never skipped.");
		return ValueTask.CompletedTask;
	}

	public async ValueTask DisposeAsync()
	{
		var snapshot = await _fixture.Db.Collection(_collectionName).GetSnapshotAsync();
		foreach (var document in snapshot.Documents)
		{
			_ = await document.Reference.DeleteAsync();
		}
	}

	protected override IEventStore CreateStore(
		ITenantContext tenantContext,
		Func<IReadOnlyList<CloudStoredEvent>, IReadOnlyList<CloudStoredEvent>>? pageInterceptor = null) =>
		new FirestoreEventStore(_fixture.Db,
			Options.Create(new FirestoreEventStoreOptions
			{
				ProjectId = _fixture.ProjectId,
				EventsCollectionName = _collectionName,
				EmulatorHost = _fixture.EmulatorEndpoint,
			}),
			NullLogger<FirestoreEventStore>.Instance,
			tenantContext)
		{
			StreamPageInterceptor = pageInterceptor,
		};

	/// <summary>The capability is published by the store the shipped registration resolves.</summary>
	[Fact]
	public async Task PublishTheReaderThroughTheRegisteredStore()
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton<ITenantContext>(new FixedTestTenantContext(Tenant));
		_ = services.AddExcalibur(x => x.AddEventSourcing(es => es.UseFirestore(firestore =>
			_ = firestore.Client(_fixture.Db).ProjectId(_fixture.ProjectId).CollectionName(_collectionName))));
		await using var provider = services.BuildServiceProvider();

		var reader = Reader(provider.GetRequiredService<IEventStore>());
		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(-1);
	}
}
