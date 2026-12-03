// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Erasure;
using Excalibur.EventSourcing.InMemory;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Core.Erasure;

/// <summary>
/// An erasure never reports an aggregate erased while a snapshot of it may exist that the erasure had no
/// store to delete from.
/// </summary>
/// <remarks>
/// That state is a host that writes snapshots through a snapshot manager of its own and registers no
/// <see cref="ISnapshotStore"/>. The safety arm is paired with three hosts that must keep erasing: one with
/// no snapshots at all, one with the built-in manager and no store (which writes nothing), and one whose
/// own manager writes to a store it did register.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ErasureWithSnapshotsItCannotAddressShould
{
	private const string AggregateId = "subject-1";
	private const string AggregateType = "Subject";

	[Fact]
	public async Task FailTheAggregateAndTombstoneNothing_WhenTheHostsOwnManagerWritesToAStoreErasureCannotSee()
	{
		await using var provider = BuildHost(static events => events.UseSnapshotManager<PrivateStoreManager>());

		var result = await EraseAsync(provider);

		result.Success.ShouldBeFalse("the aggregate may have a snapshot nothing deleted, and the erasure reported success");
		result.ErrorMessage.ShouldNotBeNull();
		result.ErrorMessage.ShouldContain("ISnapshotStore");
		result.ErrorMessage.ShouldContain(nameof(PrivateStoreManager));
		(await IsErasedAsync(provider)).ShouldBeFalse(
			"the events were tombstoned although the snapshot delete that must come first could not run");
	}

	[Fact]
	public async Task EraseTheAggregate_WhenTheHostHasNoSnapshotsAtAll()
	{
		await using var provider = BuildHost(static _ => { });

		var result = await EraseAsync(provider);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		(await IsErasedAsync(provider)).ShouldBeTrue();
	}

	[Fact]
	public async Task EraseTheAggregate_WhenTheBuiltInManagerHasNoStoreAndSoWritesNothing()
	{
		await using var provider = BuildHost(static events => events.UseIntervalSnapshots(2));

		var result = await EraseAsync(provider);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		(await IsErasedAsync(provider)).ShouldBeTrue();
	}

	[Fact]
	public async Task EraseTheAggregate_WhenTheHostsOwnManagerWritesToAStoreItRegistered()
	{
		var store = new RecordingStore();
		await using var provider = BuildHost(
			static events => events.UseSnapshotManager<PrivateStoreManager>(),
			services => services.AddSingleton<ISnapshotStore>(store));

		var result = await EraseAsync(provider);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		store.Deleted.ShouldBe([AggregateId]);
		(await IsErasedAsync(provider)).ShouldBeTrue();
	}

	private static ServiceProvider BuildHost(
		Action<IEventSourcingBuilder> configure, Action<IServiceCollection>? register = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(builder => builder.AddEventSourcing(events =>
		{
			_ = events.UseInMemory();
			_ = events.RegisterEventTypes<Happened>();
			_ = events.UseEventStoreErasure<OneAggregateMapping>();
			configure(events);
		}));
		register?.Invoke(services);
		return services.BuildServiceProvider();
	}

	private static async Task<ErasureContributorResult> EraseAsync(IServiceProvider provider)
	{
		var events = provider.GetRequiredKeyedService<IEventStore>("default");
		_ = await events.AppendAsync(AggregateId, AggregateType, [new Happened("personal")], -1, CancellationToken.None);

		var contributor = provider.GetServices<IErasureContributor>().OfType<EventStoreErasureContributor>().Single();
		return await contributor.EraseAsync(
			new ErasureContributorContext
			{
				RequestId = Guid.NewGuid(),
				DataSubjectIdHash = AggregateId,
				IdType = default,
				Scope = ErasureScope.User,
				TenantId = null,
				TenantPartition = KeyedTenantPartition.Untenanted,
			},
			CancellationToken.None);
	}

	private static async Task<bool> IsErasedAsync(IServiceProvider provider)
	{
		var events = provider.GetRequiredKeyedService<IEventStore>("default");
		var erasure = (IEventStoreErasure)events.GetService(typeof(IEventStoreErasure))!;
		return await erasure.IsErasedAsync(AggregateId, AggregateType, CancellationToken.None);
	}

	[MessageName("Tests.ErasureWithSnapshotsItCannotAddress.Happened")]
	internal sealed record Happened(string Value) : DomainEvent;

	private sealed class OneAggregateMapping : IAggregateDataSubjectMapping
	{
		public Task<IReadOnlyList<AggregateReference>> GetAggregatesForDataSubjectAsync(
			string dataSubjectIdHash, string? tenantId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<AggregateReference>>([new AggregateReference(AggregateId, AggregateType)]);
	}

	/// <summary>A manager that keeps snapshots somewhere of its own; where is not the framework's to know.</summary>
	private sealed class PrivateStoreManager : ISnapshotManager
	{
		public Task<ISnapshot> CreateSnapshotAsync<TAggregate>(TAggregate aggregate, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport => throw new NotSupportedException();

		public Task SaveSnapshotAsync(string streamId, ISnapshot snapshot, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task<ISnapshot?> GetLatestSnapshotAsync(string streamId, string aggregateType, CancellationToken cancellationToken) =>
			Task.FromResult<ISnapshot?>(null);

		public Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(ISnapshot snapshot, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport, new() => throw new NotSupportedException();
	}

	private sealed class RecordingStore : ISnapshotStore
	{
		public List<string> Deleted { get; } = [];

		public ValueTask<ISnapshot?> GetLatestSnapshotAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			ValueTask.FromResult<ISnapshot?>(null);

		public ValueTask SaveSnapshotAsync(ISnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;

		public ValueTask DeleteSnapshotsAsync(string aggregateId, string aggregateType, CancellationToken cancellationToken)
		{
			Deleted.Add(aggregateId);
			return ValueTask.CompletedTask;
		}

		public ValueTask DeleteSnapshotsOlderThanAsync(
			string aggregateId, string aggregateType, long olderThanVersion, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}
}
