// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Data.InMemory.Snapshots;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Snapshots;

/// <summary>
/// A host that registers a snapshot store and configures a snapshot trigger gets snapshots written and
/// read back, with no snapshot manager of its own. Every arm builds a real container through the
/// production registration path and resolves the repository from it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class DefaultSnapshotManagerWiringShould
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task WriteASnapshotToTheRegisteredStoreAndLoadFromIt(bool useAutoSnapshots)
	{
		await using var provider = BuildProvider(events =>
			_ = useAutoSnapshots
				? events.UseAutoSnapshots(o => o.EventCountThreshold = 2)
				: events.UseIntervalSnapshots(2));
		var repository = provider.GetRequiredService<IEventSourcedRepository<CountedAggregate, Guid>>();
		var store = provider.GetRequiredKeyedService<ISnapshotStore>("default");

		var aggregate = new CountedAggregate(Guid.NewGuid());
		aggregate.Change("one");
		_ = await repository.SaveAsync(aggregate, CancellationToken.None);
		aggregate.Change("two");
		_ = await repository.SaveAsync(aggregate, CancellationToken.None);

		var snapshot = await store.GetLatestSnapshotAsync(
			aggregate.Id.ToString(), aggregate.AggregateType, CancellationToken.None);
		snapshot.ShouldNotBeNull();
		snapshot.Version.ShouldBe(2);

		var loaded = await repository.GetByIdAsync(aggregate.Id, CancellationToken.None);
		loaded.ShouldNotBeNull();
		loaded.SnapshotApplied.ShouldBeTrue();
		loaded.Value.ShouldBe("two");
		loaded.Version.ShouldBe(2);
	}

	// Liveness partner: the default must never displace a manager the consumer supplied, whichever
	// side of the snapshot trigger they registered it on.
	[Theory]
	[InlineData("builder-before")]
	[InlineData("builder-after")]
	[InlineData("services-before")]
	[InlineData("services-after")]
	public async Task LetAConsumerRegisteredManagerWin(string order)
	{
		var services = new ServiceCollection();
		if (order == "services-before")
		{
			_ = services.AddSingleton<ISnapshotManager, ConsumerManager>();
		}

		await using var provider = BuildProvider(
			events =>
			{
				if (order == "builder-before")
				{
					_ = events.UseSnapshotManager<ConsumerManager>();
				}

				_ = events.UseIntervalSnapshots(2);

				if (order == "builder-after")
				{
					_ = events.UseSnapshotManager<ConsumerManager>();
				}
			},
			services,
			order == "services-after" ? s => s.AddSingleton<ISnapshotManager, ConsumerManager>() : null);

		provider.GetRequiredService<ISnapshotManager>().ShouldBeOfType<ConsumerManager>();
	}

	// A host that configured no snapshot trigger keeps resolving no manager, so its loads never start
	// reading a snapshot store it did not ask to use.
	[Fact]
	public async Task RegisterNoManagerWhenNoSnapshotTriggerIsConfigured()
	{
		await using var plain = BuildProvider(_ => { });
		plain.GetService<ISnapshotManager>().ShouldBeNull();

		await using var optedOut = BuildProvider(events => _ = events.UseNoSnapshots());
		optedOut.GetService<ISnapshotManager>().ShouldBeNull();
	}

	// A trigger with no store behind it must say so when it fires, not report a snapshot it never wrote.
	[Fact]
	public async Task RefuseToSaveWhenNoSnapshotStoreIsRegistered()
	{
		await using var provider = BuildProvider(events => _ = events.UseIntervalSnapshots(2), registerStore: false);
		var manager = provider.GetRequiredService<ISnapshotManager>();
		var aggregate = new CountedAggregate(Guid.NewGuid());

		var snapshot = await manager.CreateSnapshotAsync(aggregate, CancellationToken.None);
		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => manager.SaveSnapshotAsync(aggregate.Id.ToString(), snapshot, CancellationToken.None));
		ex.Message.ShouldContain("snapshot store");
	}

	private static ServiceProvider BuildProvider(
		Action<IEventSourcingBuilder> configureSnapshots,
		ServiceCollection? services = null,
		Action<IServiceCollection>? after = null,
		bool registerStore = true)
	{
		services ??= new ServiceCollection();
		_ = services.AddLogging();
		if (registerStore)
		{
			_ = services.AddInMemorySnapshotStore();
		}

		_ = services.AddExcalibur(builder => builder.AddEventSourcing(events =>
		{
			_ = events.UseInMemory();
			_ = events.RegisterEventTypesFromAssembly(typeof(DefaultSnapshotManagerWiringShould).Assembly);
			configureSnapshots(events);
			_ = events.AddRepository<CountedAggregate, Guid>(id => new CountedAggregate(id));
		}));
		after?.Invoke(services);
		return services.BuildServiceProvider();
	}

	[MessageName("Tests.DefaultSnapshotManagerValueChanged")]
	internal sealed record CountedValueChanged(string Value) : DomainEvent;

	[MessageName("CountedAggregate")]
	internal sealed class CountedAggregate : AggregateRoot<Guid>
	{
		public CountedAggregate() { }
		public CountedAggregate(Guid id) : base(id) { }
		public string Value { get; private set; } = string.Empty;
		public bool SnapshotApplied { get; private set; }
		public void Change(string value) => RaiseEvent(new CountedValueChanged(value));

		public override ISnapshot CreateSnapshot() =>
			Snapshot.Create(Id.ToString(), Version, Encoding.UTF8.GetBytes(Value), AggregateType);

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			if (@event is not CountedValueChanged changed) { return false; }
			Value = changed.Value;
			return true;
		}

		protected override void ApplySnapshot(ISnapshot snapshot)
		{
			SnapshotApplied = true;
			Value = Encoding.UTF8.GetString(snapshot.Data.Span);
		}
	}

	internal sealed class ConsumerManager : ISnapshotManager
	{
		public Task<ISnapshot> CreateSnapshotAsync<TAggregate>(TAggregate aggregate, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport => throw new NotSupportedException();

		public Task SaveSnapshotAsync(string streamId, ISnapshot snapshot, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<ISnapshot?> GetLatestSnapshotAsync(string streamId, string aggregateType, CancellationToken cancellationToken) =>
			Task.FromResult<ISnapshot?>(null);

		public Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(ISnapshot snapshot, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport, new() => throw new NotSupportedException();
	}
}
