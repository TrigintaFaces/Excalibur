// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Compliance;
using Excalibur.Data.InMemory.Snapshots;
using Excalibur.Data.MongoDB.Snapshots;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Erasure;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Snapshots.Compression;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Snapshots;

/// <summary>
/// The store the built-in snapshot manager writes to and the store the erasure contributor deletes from
/// are one instance, whichever side of the event sourcing registration the store was registered on and
/// whether or not a decorator wraps it.
/// </summary>
/// <remarks>
/// If they were two instances an erasure would delete from a store nobody wrote to and report completion.
/// Both are read off the resolved services themselves, never off the registrations: two registrations
/// that look alike can still resolve different objects.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class SnapshotWriterAndErasureShareOneStoreShould
{
	[Theory]
	[InlineData("inmemory", true, false)]
	[InlineData("inmemory", false, false)]
	[InlineData("inmemory", true, true)]
	[InlineData("inmemory", false, true)]
	[InlineData("mongodb", true, false)]
	[InlineData("mongodb", false, false)]
	[InlineData("mongodb", true, true)]
	[InlineData("mongodb", false, true)]
	[InlineData("consumer", true, false)]
	[InlineData("consumer", false, false)]
	[InlineData("consumer", true, true)]
	[InlineData("consumer", false, true)]
	public async Task HandTheSnapshotManagerAndTheErasureContributorTheSameStore(
		string store, bool storeRegisteredFirst, bool compressed)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (storeRegisteredFirst)
		{
			AddStore(services, store);
		}

		_ = services.AddExcalibur(builder => builder.AddEventSourcing(events =>
		{
			_ = events.UseInMemory();
			_ = events.UseIntervalSnapshots(2);
			_ = events.UseEventStoreErasure<NoAggregatesMapping>();
		}));
		if (!storeRegisteredFirst)
		{
			AddStore(services, store);
		}

		if (compressed)
		{
			_ = services.AddSnapshotCompression();
		}

		await using var provider = services.BuildServiceProvider();

		var manager = provider.GetRequiredService<ISnapshotManager>();
		var contributor = provider.GetServices<IErasureContributor>().OfType<EventStoreErasureContributor>().Single();

		var written = StoreHeldBy(manager);
		var erased = StoreHeldBy(contributor);

		// SAFETY: a store is there at all. A manager with no store writes nothing and a contributor with
		// no store deletes nothing, and each of those is silent.
		written.ShouldNotBeNull("the built-in snapshot manager has no store, so no snapshot is ever written");
		erased.ShouldNotBeNull("the erasure contributor has no store, so no snapshot is ever deleted");

		// SAFETY: it is the same one.
		erased.ShouldBeSameAs(written);

		// LIVENESS: it is the store the host registered, reached through the decorator when one was asked for.
		var expected = store switch
		{
			"inmemory" => typeof(InMemorySnapshotStore),
			"mongodb" => typeof(MongoDbSnapshotStore),
			_ => typeof(ConsumerStore),
		};
		if (compressed)
		{
			written.ShouldBeOfType<CompressingSnapshotStore>();
			((Excalibur.Dispatch.IStoreDecorator)written).InnerStore.ShouldBeOfType(expected);
		}
		else
		{
			written.ShouldBeOfType(expected);
		}
	}

	private static void AddStore(IServiceCollection services, string store) =>
		_ = store switch
		{
			"inmemory" => services.AddInMemorySnapshotStore(),
			"mongodb" => services.AddMongoDbSnapshotStore("mongodb://localhost:27017", "snapshots"),

			// A store a host wrote itself, registered the obvious way: the plain contract and nothing else.
			_ => services.AddSingleton<ISnapshotStore, ConsumerStore>(),
		};

	private static ISnapshotStore? StoreHeldBy(object holder) =>
		(ISnapshotStore?)holder.GetType()
			.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
			.Single(static f => f.FieldType == typeof(ISnapshotStore))
			.GetValue(holder);

	private sealed class ConsumerStore : ISnapshotStore
	{
		public ValueTask<Excalibur.Domain.Model.ISnapshot?> GetLatestSnapshotAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			ValueTask.FromResult<Excalibur.Domain.Model.ISnapshot?>(null);

		public ValueTask SaveSnapshotAsync(Excalibur.Domain.Model.ISnapshot snapshot, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;

		public ValueTask DeleteSnapshotsAsync(string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;

		public ValueTask DeleteSnapshotsOlderThanAsync(
			string aggregateId, string aggregateType, long olderThanVersion, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	private sealed class NoAggregatesMapping : IAggregateDataSubjectMapping
	{
		public Task<IReadOnlyList<AggregateReference>> GetAggregatesForDataSubjectAsync(
			string dataSubjectIdHash, string? tenantId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<AggregateReference>>([]);
	}
}
