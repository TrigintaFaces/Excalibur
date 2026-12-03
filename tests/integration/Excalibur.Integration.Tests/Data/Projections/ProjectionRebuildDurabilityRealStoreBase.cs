// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Projections;

/// <summary>
/// The in-place rebuild against a real relational provider: its projection store, its checkpoint store and its
/// leader election, each composed through the provider's own registration.
/// </summary>
/// <remarks>
/// <para>
/// Each "process" is a separate <see cref="ServiceProvider"/> with its own connections, elections and rebuild
/// service, so two of them share nothing but the database, which is all two processes share.
/// </para>
/// <para>
/// The projection records the sequence number of every event it folds, so a duplicate, a gap or a
/// reordering after a resume is visible in the row.
/// </para>
/// </remarks>
public abstract class ProjectionRebuildDurabilityRealStoreBase
{
	private const int EventCount = 9;

	/// <summary>Gets the subscription every host in one arm shares, so they read the same rebuild progress.</summary>
	protected string ProjectionName { get; } = "rebuild-it-" + Guid.NewGuid().ToString("N")[..12];

	[Fact]
	public async Task ResumeAKilledRebuildAndProduceExactlyTheRowsOfAnUninterruptedRun()
	{
		await PrepareAsync().ConfigureAwait(false);
		var reference = "ref_" + Guid.NewGuid().ToString("N")[..12];
		var rebuilt = "rbd_" + Guid.NewGuid().ToString("N")[..12];
		await CreateProjectionTableAsync(reference).ConfigureAwait(false);
		await CreateProjectionTableAsync(rebuilt).ConfigureAwait(false);

		var hooks = new Hooks();
		await using (var appender = BuildHost(rebuilt, hooks, ProjectionName + "-append"))
		{
			await AppendAsync(appender).ConfigureAwait(false);
		}

		await using (var uninterrupted = BuildHost(reference, hooks, ProjectionName + "-ref"))
		{
			await RebuildAsync(uninterrupted).ConfigureAwait(false);
		}

		// Process A dies part-way: the fold throws at event 6, inside the third page.
		hooks.CrashAt = 6;
		await using (var first = BuildHost(rebuilt, hooks, ProjectionName))
		{
			_ = await Should.ThrowAsync<InvalidOperationException>(() => RebuildAsync(first)).ConfigureAwait(false);
			(await ProgressAsync(first).ConfigureAwait(false)).ShouldBe(4, "two pages were checkpointed before the crash");
		}

		hooks.CrashAt = null;
		hooks.Folded.Clear();
		await using (var second = BuildHost(rebuilt, hooks, ProjectionName))
		{
			// A process that did not run the rebuild reads its durable progress: unfinished, 4 of 9 events.
			var status = await second.GetRequiredService<IProjectionRebuildService>()
				.GetStatusAsync<RebuildDurabilityRow>(CancellationToken.None).ConfigureAwait(false);
			status.State.ShouldBe(ProjectionRebuildState.Rebuilding, "another process sees the unfinished rebuild");
			status.Progress.ShouldBe(44);

			await RebuildAsync(second).ConfigureAwait(false);
			(await second.GetRequiredService<IProjectionRebuildService>().GetStatusAsync<RebuildDurabilityRow>(CancellationToken.None)
				.ConfigureAwait(false)).State.ShouldBe(ProjectionRebuildState.Completed);
			hooks.Folded.ShouldBe([5, 6, 7, 8, 9], "a restarted process resumes from the checkpoint instead of starting over");
			(await ProgressAsync(second).ConfigureAwait(false)).ShouldBeNull("a finished rebuild releases its progress");
			(await RowsAsync(second).ConfigureAwait(false)).ShouldBe(Expected(), "the resumed rebuild holds the uninterrupted rows");
		}

		await using (var check = BuildHost(reference, hooks, ProjectionName + "-ref"))
		{
			(await RowsAsync(check).ConfigureAwait(false)).ShouldBe(Expected(), "the reference run itself is the expected fold");
		}
	}

	[Fact]
	public async Task RefuseASecondProcessWhileTheFirstHoldsTheLeaseAndAdmitItAfterRelease()
	{
		await PrepareAsync().ConfigureAwait(false);
		var table = "lse_" + Guid.NewGuid().ToString("N")[..12];
		await CreateProjectionTableAsync(table).ConfigureAwait(false);
		var hooks = new Hooks { HoldAt = 3 };

		await using var first = BuildHost(table, hooks, ProjectionName);
		await AppendAsync(first).ConfigureAwait(false);
		var running = Task.Run(() => RebuildAsync(first));
		hooks.Held.Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue("the first rebuild reaches the third event");

		await using (var second = BuildHost(table, new Hooks(), ProjectionName))
		{
			var refused = await Should.ThrowAsync<InvalidOperationException>(() => RebuildAsync(second)).ConfigureAwait(false);
			refused.Message.ShouldContain("another process");
			(await RowCountAsync(second).ConfigureAwait(false)).ShouldBe(
				2, "the refused process did not clear what the first had written");
		}

		hooks.Release.Set();
		await running.ConfigureAwait(false);

		var after = new Hooks();
		await using var third = BuildHost(table, after, ProjectionName);
		await RebuildAsync(third).ConfigureAwait(false);
		after.Folded.Count.ShouldBe(EventCount, "with the lease released, a later process starts a new rebuild");
		(await RowsAsync(third).ConfigureAwait(false)).ShouldBe(Expected());
	}

	[Fact]
	public async Task StopTheFirstProcessWhenItsLeaseIsLostWithoutCheckpointingThePage()
	{
		await PrepareAsync().ConfigureAwait(false);
		var table = "lst_" + Guid.NewGuid().ToString("N")[..12];
		await CreateProjectionTableAsync(table).ConfigureAwait(false);
		var hooks = new Hooks { HoldAt = 3 };

		await using var first = BuildHost(table, hooks, ProjectionName);
		await AppendAsync(first).ConfigureAwait(false);
		var running = Task.Run(() => RebuildAsync(first));
		hooks.Held.Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue("the first rebuild reaches the third event");

		var election = hooks.Elections.Single();
		var tenure = election.CurrentLeadership;
		tenure.ShouldNotBeNull("the first rebuild holds its lease while it folds");
		await KillLeaseHolderAsync().ConfigureAwait(false);

		// The tenure the rebuild pinned ENDS. The election may then win the free lock again, which is a new tenure
		// and must not let the old run continue, so the wait is for "not the pinned tenure", not for "no leader".
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
		while (election.CurrentLeadership == tenure && DateTime.UtcNow < deadline)
		{
			await Task.Delay(50).ConfigureAwait(false);
		}

		election.CurrentLeadership.ShouldNotBe(tenure, "the election notices its session is gone");
		hooks.Release.Set();

		var stopped = await Should.ThrowAsync<InvalidOperationException>(() => running).ConfigureAwait(false);
		stopped.Message.ShouldContain("lost its rebuild lease");
		(await ProgressAsync(first).ConfigureAwait(false)).ShouldBe(2, "the page the lease was lost on is not checkpointed");

		// LIVENESS: the next holder resumes and finishes with the exact rows.
		var after = new Hooks();
		await using var second = BuildHost(table, after, ProjectionName);
		await RebuildAsync(second).ConfigureAwait(false);
		(await RowsAsync(second).ConfigureAwait(false)).ShouldBe(Expected());
		after.Folded.ShouldNotContain(1, "it resumed rather than starting over");
	}

	[Fact]
	public async Task RefuseTheClearOfAHolderThatStalledPastItsLeaseAndKeepTheNewerRebuildsRows()
	{
		await PrepareAsync().ConfigureAwait(false);
		var table = "stl_" + Guid.NewGuid().ToString("N")[..12];
		await CreateProjectionTableAsync(table).ConfigureAwait(false);
		var stalled = new Hooks { StallBeforeClear = true };

		await using var first = BuildHost(table, stalled, ProjectionName);
		await AppendAsync(first).ConfigureAwait(false);
		var running = Task.Run(() => RebuildAsync(first));
		stalled.Held.Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue("the first rebuild passes its lease check and stalls before its clear");

		// The stall outlives the tenure: the session is gone, so the lock is free for another process.
		var election = stalled.Elections.Single();
		var tenure = election.CurrentLeadership;
		tenure?.FencingToken.ShouldNotBeNull("the election carries a fencing token");
		await KillLeaseHolderAsync().ConfigureAwait(false);
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
		while (election.CurrentLeadership == tenure && DateTime.UtcNow < deadline)
		{
			await Task.Delay(50).ConfigureAwait(false);
		}

		// The stalled host stays partitioned from the lock, so the next holder is a different process.
		await election.StopAsync(CancellationToken.None).ConfigureAwait(false);

		// A newer process rebuilds the destination completely.
		await using (var second = BuildHost(table, new Hooks(), ProjectionName))
		{
			await RebuildAsync(second).ConfigureAwait(false);
			(await RowsAsync(second).ConfigureAwait(false)).ShouldBe(Expected());
		}

		// The stalled holder resumes and reaches its clear with the old token.
		stalled.Release.Set();
		var refused = await Should.ThrowAsync<InvalidOperationException>(() => running).ConfigureAwait(false);
		refused.Message.ShouldContain("refused at its clear");

		await using var check = BuildHost(table, new Hooks(), ProjectionName);
		(await RowsAsync(check).ConfigureAwait(false)).ShouldBe(
			Expected(), "the newer rebuild's rows survive the stale holder's clear");
	}

	// SAFETY: a holder that confirmed its lease, stalled before writing a page, and woke after a newer rebuild had
	// resumed its progress, finished, released it, and a third rebuild had cleared the destination, is refused at
	// its WRITE. Without the fence it inserts the rows of its tail page into the cleared destination and the third
	// rebuild then skips those rows' earlier events, completing with a row that is missing its prefix.
	// LIVENESS: the resuming rebuild's writes (a newer token than the fence) and the third rebuild's writes (the
	// recorded token) are admitted, and the destination ends with exactly the rows of an uninterrupted run.
	[Fact]
	public async Task RefuseThePageWriteOfAHolderThatStalledPastANewerClearAndCompleteTheNewerRebuild()
	{
		await PrepareAsync().ConfigureAwait(false);
		var table = "stw_" + Guid.NewGuid().ToString("N")[..12];
		await CreateProjectionTableAsync(table).ConfigureAwait(false);

		// The sixth tenure check is the one before the second page's write: acquire, before and after the clear,
		// before page one's write and its checkpoint, then before page two's write.
		var stalled = new Hooks { StallAtCheck = 6 };
		await using var first = BuildHost(table, stalled, ProjectionName);
		await AppendAsync(first).ConfigureAwait(false);
		var running = Task.Run(() => RebuildAsync(first));
		stalled.Held.Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue("the first rebuild confirms its tenure and stalls before page two");
		(await ProgressAsync(first).ConfigureAwait(false)).ShouldBe(2, "page one is written and checkpointed");

		var election = stalled.Elections.Single();
		var tenure = election.CurrentLeadership;
		await KillLeaseHolderAsync().ConfigureAwait(false);
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
		while (election.CurrentLeadership == tenure && DateTime.UtcNow < deadline)
		{
			await Task.Delay(50).ConfigureAwait(false);
		}

		await election.StopAsync(CancellationToken.None).ConfigureAwait(false);

		// A second process resumes the first one's progress, finishes the stream and releases the progress record.
		await using (var second = BuildHost(table, new Hooks(), ProjectionName))
		{
			await RebuildAsync(second).ConfigureAwait(false);
			(await ProgressAsync(second).ConfigureAwait(false)).ShouldBeNull();
		}

		// A third process finds no progress, clears the destination and stalls inside its first page, before its write.
		var third = new Hooks { HoldAt = 1 };
		await using var thirdHost = BuildHost(table, third, ProjectionName);
		var rebuilding = Task.Run(() => RebuildAsync(thirdHost));
		third.Held.Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue("the third rebuild clears and stalls before its first write");

		// The first holder wakes past its tenure check and reaches its write with the oldest token.
		stalled.Release.Set();
		var refused = await Should.ThrowAsync<InvalidOperationException>(() => running).ConfigureAwait(false);

		// The rows first: they are the consumer-visible property, and the refusal's wording only names the mechanism.
		third.Release.Set();
		await rebuilding.ConfigureAwait(false);
		(await RowsAsync(thirdHost).ConfigureAwait(false)).ShouldBe(
			Expected(), "the stale holder wrote nothing, so the third rebuild folded every row from its first event");
		refused.Message.ShouldContain("rebuild fence");
	}

	/// <summary>Ensures the container is up, the event table is empty and the checkpoint tables exist.</summary>
	protected abstract Task PrepareAsync();

	/// <summary>Creates a projection table from the provider's shipped schema.</summary>
	protected abstract Task CreateProjectionTableAsync(string table);

	/// <summary>Registers the provider's event store, projection store and checkpoint store.</summary>
	protected abstract void AddProvider(IServiceCollection services, IEventSourcingBuilder eventSourcing, string table);

	/// <summary>Creates the provider's leader-election factory, with short timings so a loss is seen quickly.</summary>
	protected abstract ILeaderElectionFactory CreateLeaderElectionFactory(IServiceProvider services);

	/// <summary>Ends the database session that holds the rebuild lease, as a network partition or a killed host would.</summary>
	protected abstract Task KillLeaseHolderAsync();

	/// <summary>
	/// The election timings every arm uses. Wide enough that renewal under test load does not churn the tenure,
	/// short enough that a killed session is noticed within seconds.
	/// </summary>
	protected static LeaderElectionOptions ShortLease() => new()
	{
		LeaseDuration = TimeSpan.FromSeconds(15),
		RenewInterval = TimeSpan.FromSeconds(2),
		RetryInterval = TimeSpan.FromSeconds(1),
		GracePeriod = TimeSpan.FromSeconds(4),
		EnableHealthChecks = false,
	};

	private static string Expected() => Render(Enumerable.Range(1, EventCount)
		.GroupBy(n => Key(n))
		.Select(g => (g.Key, g.ToArray())));

	private static string Render(IEnumerable<(string Id, int[] Seen)> rows) => string.Join("; ", rows
		.OrderBy(r => r.Id, StringComparer.Ordinal)
		.Select(r => r.Id + "=" + string.Join(",", r.Seen)));

	private static string Key(int n) => "item-" + (char)('a' + ((n - 1) % 3));

	private ServiceProvider BuildHost(string table, Hooks hooks, string projectionName)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.RegisterEventTypes(typeof(ItemAdded));
			_ = es.AddProjection<RebuildDurabilityRow>(p => p.Async().When<ItemAdded>((row, e) =>
			{
				if (hooks.CrashAt == e.Sequence) { throw new InvalidOperationException("simulated process death"); }
				if (hooks.HoldAt == e.Sequence)
				{
					hooks.Held.Set();
					hooks.Release.Wait(TimeSpan.FromSeconds(120));
				}

				lock (hooks.Folded) { hooks.Folded.Add(e.Sequence); }
				row.Id = Key(e.Sequence);
				row.Seen.Add(e.Sequence);
			}));
			_ = es.AddProjectionProcessor(o =>
			{
				o.ProjectionName = projectionName;
				o.SubscriptionScope = projectionName + "/events/views";
			});
			AddProvider(services, es, table);
		}));
		if (hooks.StallBeforeClear)
		{
			var descriptor = services.Last(d => d.ServiceType == typeof(ISubscriptionCheckpointStore));
			_ = services.Remove(descriptor);
			_ = services.AddSingleton<ISubscriptionCheckpointStore>(sp =>
				new StallingCheckpointStore((ISubscriptionCheckpointStore)descriptor.ImplementationFactory!(sp), hooks));
		}
		_ = services.AddProjectionRebuild();
		_ = services.Configure<ProjectionRebuildOptions>(o =>
		{
			o.OfflineRebuildAcknowledged = true;
			o.BatchSize = 2;
			o.BatchDelay = TimeSpan.Zero;
		});
		_ = services.AddSingleton<ILeaderElectionFactory>(sp => new RecordingFactory(CreateLeaderElectionFactory(sp), hooks));
		return services.BuildServiceProvider();
	}

	private static async Task AppendAsync(IServiceProvider host)
	{
		var events = host.GetRequiredService<IEventStore>();
		for (var n = 1; n <= EventCount; n++)
		{
			var result = await events.AppendAsync(Key(n), "Item", [new ItemAdded(n)], ((n - 1) / 3) - 1, CancellationToken.None)
				.ConfigureAwait(false);
			result.Success.ShouldBeTrue();
		}
	}

	private static Task RebuildAsync(IServiceProvider host) =>
		host.GetRequiredService<IProjectionRebuildService>().RebuildAsync<RebuildDurabilityRow>(CancellationToken.None);

	private static async Task<long?> ProgressAsync(IServiceProvider host)
	{
		var name = "rebuild:" + host.GetRequiredService<IOptions<GlobalStreamProjectionOptions>>().Value.ProjectionName;
		var roster = await host.GetRequiredService<ISubscriptionCheckpointStore>()
			.ReadSubscriptionAsync(name, CancellationToken.None).ConfigureAwait(false);
		return roster.Members.SingleOrDefault()?.Position;
	}

	private static async Task<string> RowsAsync(IServiceProvider host)
	{
		var rows = await host.GetRequiredService<IProjectionStore<RebuildDurabilityRow>>()
			.QueryAsync(null, null, CancellationToken.None).ConfigureAwait(false);
		return Render(rows.Select(r => (r.Id, r.Seen.ToArray())));
	}

	private static Task<long> RowCountAsync(IServiceProvider host) =>
		host.GetRequiredService<IProjectionStore<RebuildDurabilityRow>>().CountAsync(null, CancellationToken.None);

	[MessageName("Tests.ProjectionRebuildDurabilityIntegration.ItemAdded")]
	internal sealed record ItemAdded(int Sequence) : DomainEvent;

	private sealed class Hooks
	{
		internal bool StallBeforeClear { get; init; }

		internal int? CrashAt { get; set; }

		internal int? HoldAt { get; init; }

		internal int? StallAtCheck { get; init; }

		internal List<int> Folded { get; } = [];

		internal ManualResetEventSlim Held { get; } = new();

		internal ManualResetEventSlim Release { get; } = new();

		internal List<ILeaderElection> Elections { get; } = [];
	}

	/// <summary>
	/// The provider's real checkpoint store, stalling the rebuild's read of the LIVE subscription. That read comes
	/// after the rebuild confirms its lease and before it clears the destination.
	/// </summary>
	private sealed class StallingCheckpointStore(ISubscriptionCheckpointStore inner, Hooks hooks) : ISubscriptionCheckpointStore
	{
		public Task<SubscriptionRoster> BindSubscriptionAsync(string subscriptionName, IReadOnlyList<SubscriptionMember> members,
			CancellationToken cancellationToken) => inner.BindSubscriptionAsync(subscriptionName, members, cancellationToken);

		public async Task<SubscriptionRoster> ReadSubscriptionAsync(string subscriptionName, CancellationToken cancellationToken)
		{
			if (!subscriptionName.StartsWith("rebuild:", StringComparison.Ordinal))
			{
				hooks.Held.Set();
				_ = hooks.Release.Wait(TimeSpan.FromSeconds(180));
			}

			return await inner.ReadSubscriptionAsync(subscriptionName, cancellationToken).ConfigureAwait(false);
		}

		public Task<bool> ReleaseSubscriptionMemberAsync(string subscriptionName, string projectionKey, Guid bindingId,
			CancellationToken cancellationToken) =>
			inner.ReleaseSubscriptionMemberAsync(subscriptionName, projectionKey, bindingId, cancellationToken);

		public Task<long?> GetCheckpointAsync(string subscriptionName, string projectionKey, CancellationToken cancellationToken) =>
			inner.GetCheckpointAsync(subscriptionName, projectionKey, cancellationToken);

		public Task<CheckpointAdvanceOutcome> AdvanceCheckpointAsync(string subscriptionName, string projectionKey, Guid bindingId,
			long? expectedPosition, long newPosition, CancellationToken cancellationToken) =>
			inner.AdvanceCheckpointAsync(subscriptionName, projectionKey, bindingId, expectedPosition, newPosition, cancellationToken);

		public Task<IReadOnlyList<SubscriptionCheckpoint>> EnumerateCheckpointsAsync(CancellationToken cancellationToken) =>
			inner.EnumerateCheckpointsAsync(cancellationToken);
	}

	/// <summary>
	/// The provider's real election, pausing after its Nth tenure read: the read returns what the tenure was BEFORE the
	/// pause, which is a holder that confirmed its lease and then stalled.
	/// </summary>
	private sealed class StallingElection(ILeaderElection inner, int stallAt, Hooks hooks) : ILeaderElection
	{
		private int _reads;

		public event EventHandler<LeaderElectionEventArgs>? BecameLeader { add => inner.BecameLeader += value; remove => inner.BecameLeader -= value; }

		public event EventHandler<LeaderElectionEventArgs>? LostLeadership { add => inner.LostLeadership += value; remove => inner.LostLeadership -= value; }

		public event EventHandler<LeaderChangedEventArgs>? LeaderChanged { add => inner.LeaderChanged += value; remove => inner.LeaderChanged -= value; }

		public event EventHandler<LeaderElectionAcquisitionFailedEventArgs>? AcquisitionFailed { add => inner.AcquisitionFailed += value; remove => inner.AcquisitionFailed -= value; }

		public Task NotificationsCompleted => inner.NotificationsCompleted;

		public string CandidateId => inner.CandidateId;

		public bool IsLeader => inner.IsLeader;

		public Leadership? CurrentLeadership
		{
			get
			{
				var observed = inner.CurrentLeadership;
				if (Interlocked.Increment(ref _reads) == stallAt)
				{
					hooks.Held.Set();
					_ = hooks.Release.Wait(TimeSpan.FromSeconds(180));
				}

				return observed;
			}
		}

		public string? CurrentLeaderId => inner.CurrentLeaderId;

		public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);

		public Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);

		public ValueTask DisposeAsync() => inner.DisposeAsync();
	}

	/// <summary>The provider's real factory, recording the elections it creates so an arm can watch one.</summary>
	private sealed class RecordingFactory(ILeaderElectionFactory inner, Hooks hooks) : ILeaderElectionFactory
	{
		public ILeaderElection CreateElection(string resourceName, string? candidateId)
		{
			var election = inner.CreateElection(resourceName, candidateId);
			lock (hooks.Elections) { hooks.Elections.Add(election); }
			return hooks.StallAtCheck is { } at ? new StallingElection(election, at, hooks) : election;
		}

		public IHealthBasedLeaderElection CreateHealthBasedElection(string resourceName, string? candidateId) =>
			inner.CreateHealthBasedElection(resourceName, candidateId);
	}
}

/// <summary>The row <see cref="ProjectionRebuildDurabilityRealStoreBase"/> rebuilds.</summary>
public sealed class RebuildDurabilityRow
{
	/// <summary>Gets or sets the projection id.</summary>
	public string Id { get; set; } = string.Empty;

	/// <summary>Gets or sets every sequence number folded into the row, in fold order.</summary>
	public List<int> Seen { get; set; } = [];
}
