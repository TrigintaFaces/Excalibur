// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Snapshots;

/// <summary>
/// A host that configures both a snapshot strategy and auto-snapshot thresholds gets at most one snapshot
/// per save. Composed through the production registration path; the manager records every save it is asked
/// to make.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class OneSnapshotDecisionPerSaveShould
{
	// SAFETY: on the second save both triggers fire -- the strategy at every event and a version threshold that
	// ignores tracking state (version 1 never auto-snapshots) -- and that save still writes one snapshot.
	[Fact]
	public async Task WriteOneSnapshotWhenTheStrategyAndAThresholdBothFire()
	{
		var manager = new RecordingManager();
		await using var provider = Build(manager, strategyInterval: 1);
		var repository = provider.GetRequiredService<IEventSourcedRepository<Counter, Guid>>();
		var counter = new Counter(Guid.NewGuid());
		counter.Bump();
		_ = await repository.SaveAsync(counter, CancellationToken.None);
		manager.Saved.ShouldBe(1, "the first save is decided by the strategy alone");

		counter.Bump();
		_ = await repository.SaveAsync(counter, CancellationToken.None);

		manager.Saved.ShouldBe(2, "each save writes at most one snapshot");
	}

	// LIVENESS: when the strategy declines, the auto-snapshot threshold still decides and still writes.
	[Fact]
	public async Task StillLetTheThresholdWriteWhenTheStrategyDeclines()
	{
		var manager = new RecordingManager();
		await using var provider = Build(manager, strategyInterval: 1000);
		var repository = provider.GetRequiredService<IEventSourcedRepository<Counter, Guid>>();
		var counter = new Counter(Guid.NewGuid());
		counter.Bump();
		_ = await repository.SaveAsync(counter, CancellationToken.None);
		counter.Bump();

		_ = await repository.SaveAsync(counter, CancellationToken.None);

		manager.Saved.ShouldBe(1);
	}

	private static ServiceProvider Build(RecordingManager manager, int strategyInterval)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(Bumped));
			_ = es.UseIntervalSnapshots(strategyInterval);
			_ = es.UseAutoSnapshots(o => o.VersionThreshold = 1);
			_ = es.AddRepository<Counter, Guid>(id => new Counter(id));
		}));
		_ = services.AddSingleton<ISnapshotManager>(manager);
		return services.BuildServiceProvider();
	}

	[MessageName("Tests.OneSnapshotDecision.Bumped")]
	internal sealed record Bumped : DomainEvent;

	[MessageName("Counter")]
	internal sealed class Counter : AggregateRoot<Guid>
	{
		public Counter() { }
		public Counter(Guid id) : base(id) { }
		public void Bump() => RaiseEvent(new Bumped());
		public override ISnapshot CreateSnapshot() => Snapshot.Create(Id.ToString(), Version, [], AggregateType);
		protected override bool ApplyEventInternal(IDomainEvent @event) => @event is Bumped;
	}

	private sealed class RecordingManager : ISnapshotManager
	{
		private int _saved;
		public int Saved => _saved;

		public Task<ISnapshot> CreateSnapshotAsync<TAggregate>(TAggregate aggregate, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport => Task.FromResult(aggregate.CreateSnapshot());

		public Task SaveSnapshotAsync(string streamId, ISnapshot snapshot, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref _saved);
			return Task.CompletedTask;
		}

		public Task<ISnapshot?> GetLatestSnapshotAsync(string streamId, string aggregateType, CancellationToken cancellationToken) =>
			Task.FromResult<ISnapshot?>(null);

		public Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(ISnapshot snapshot, CancellationToken cancellationToken)
			where TAggregate : IAggregateRoot, IAggregateSnapshotSupport, new() => throw new NotSupportedException();
	}
}
