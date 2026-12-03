// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// An in-place rebuild clears its destination, checkpoints its progress durably, resumes after an
/// interruption without folding any event twice or skipping one, and runs only while it holds its lease.
/// </summary>
/// <remarks>
/// Composed through the real registration path. The projection records the sequence number of every event it
/// folds, so a duplicate, a gap or a reordering is visible in the row rather than hidden by an assigning fold.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionRebuildDurabilityShould
{
	private static readonly Dictionary<string, int[]> Expected = new(StringComparer.Ordinal)
	{
		["item-a"] = [1, 4],
		["item-b"] = [2, 5],
		["item-c"] = [3, 6],
	};

	[Fact]
	public async Task ResumeAKilledRebuildFromItsCheckpointAndProduceTheRowsOfAnUninterruptedRun()
	{
		var harness = await Harness.CreateAsync().ConfigureAwait(false);
		await using var lifetime = harness;
		harness.CrashAt = 5;

		_ = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBe(
			4, "the two pages before the crash are checkpointed; the page that crashed is not");

		harness.CrashAt = null;
		harness.Folded.Clear();
		await harness.RebuildAsync().ConfigureAwait(false);

		// RESUMED, not restarted: only the events after the checkpoint were folded the second time.
		harness.Folded.ShouldBe([5, 6]);
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBeNull(
			"a completed rebuild releases its progress, so the next call starts a new rebuild");
	}

	[Fact]
	public async Task SkipWhatAKilledRunWroteAfterItsLastCheckpoint()
	{
		var harness = await Harness.CreateAsync().ConfigureAwait(false);
		await using var lifetime = harness;

		// The second page is written and the process dies before its checkpoint lands.
		harness.Checkpoints.FailRebuildAdvance = 2;
		_ = await Should.ThrowAsync<TimeoutException>(() => harness.RebuildAsync()).ConfigureAwait(false);
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBe(2);

		harness.Checkpoints.FailRebuildAdvance = null;
		harness.Folded.Clear();
		await harness.RebuildAsync().ConfigureAwait(false);

		// Events 3 and 4 are re-read but their rows already hold them, so they are not folded again.
		harness.Folded.ShouldBe([5, 6]);
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
	}

	[Fact]
	public async Task StartANewRebuildAfterACompletedOneAndClearRowsTheStreamNoLongerProduces()
	{
		var harness = await Harness.CreateAsync().ConfigureAwait(false);
		await using var lifetime = harness;
		_ = await harness.Positioned.UpsertAtPositionAsync("ghost", new Item { Seen = [99] }, null, 1, CancellationToken.None)
			.ConfigureAwait(false);
		await harness.Store.DeleteAsync("item-c", CancellationToken.None).ConfigureAwait(false);

		await harness.RebuildAsync().ConfigureAwait(false);
		await harness.RebuildAsync().ConfigureAwait(false);

		(await harness.Store.GetByIdAsync("ghost", CancellationToken.None).ConfigureAwait(false)).ShouldBeNull(
			"a rebuild clears its destination, so a row the stream no longer produces is gone");
		(await harness.Positioned.GetWithPositionAsync("item-c", CancellationToken.None).ConfigureAwait(false))
			.Position.Kind.ShouldBe(ProjectionPositionKind.Retired, "a retired key stays retired through a clear");
		(await harness.Store.GetByIdAsync("item-a", CancellationToken.None).ConfigureAwait(false))!.Seen.ShouldBe([1, 4]);
		(await harness.Store.GetByIdAsync("item-b", CancellationToken.None).ConfigureAwait(false))!.Seen.ShouldBe([2, 5]);
	}

	[Fact]
	public async Task RefuseToStartWhileAnotherProcessHoldsTheLease()
	{
		var leases = new ControllableLeaseFactory { GrantNext = false };
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		_ = await harness.Positioned.UpsertAtPositionAsync("ghost", new Item { Seen = [99] }, null, 1, CancellationToken.None)
			.ConfigureAwait(false);

		var refused = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		refused.Message.ShouldContain("another process");
		harness.Folded.ShouldBeEmpty();
		(await harness.Store.GetByIdAsync("ghost", CancellationToken.None).ConfigureAwait(false)).ShouldNotBeNull(
			"a refused rebuild must not clear the destination another process is rebuilding");
		leases.Created.Single().Disposed.ShouldBeTrue("a refused election is released");

		// LIVENESS: once the holder releases, the same rebuild proceeds.
		leases.GrantNext = true;
		await harness.RebuildAsync().ConfigureAwait(false);
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		leases.Created[1].Disposed.ShouldBeTrue("the rebuild releases its lease when it finishes");
	}

	[Fact]
	public async Task StopWithoutCheckpointingWhenTheLeaseIsLost()
	{
		var leases = new ControllableLeaseFactory();
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		harness.OnFold = n =>
		{
			if (n == 3) { leases.Created.Single().Lose(); }
		};

		var stopped = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		stopped.Message.ShouldContain("lost its rebuild lease");
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBe(
			2, "the page the lease was lost on is not checkpointed");
		harness.Folded.ShouldNotContain(5, "no page after the loss is folded");
	}

	[Fact]
	public async Task CompleteWhileItHoldsTheLease()
	{
		var leases = new ControllableLeaseFactory();
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;

		await harness.RebuildAsync().ConfigureAwait(false);

		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		leases.Created.Single().Disposed.ShouldBeTrue();
	}

	// SAFETY: a second run that also found no progress, and recorded its own while this one was clearing, is not
	// joined. Joining would fold on top of rows this run's clear had just removed.
	[Fact]
	public async Task RefuseToJoinARunThatRecordedProgressWhileThisOneCleared()
	{
		var harness = await Harness.CreateAsync().ConfigureAwait(false);
		await using var lifetime = harness;
		harness.Checkpoints.BeforeBind = async (name, member) =>
		{
			// The competitor is a run of the same build: same destination, same scope.
			var competitor = member with
			{
				DefinitionHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
					System.Text.Encoding.UTF8.GetBytes(member.Destination + "\n" + member.DestinationScope))),
			};
			_ = await harness.Checkpoints.Inner.BindSubscriptionAsync(name, [competitor], CancellationToken.None)
				.ConfigureAwait(false);
		};

		_ = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		harness.Folded.ShouldBeEmpty("a refused run folds nothing");
	}

	// LIVENESS across tenants: an unfinished rebuild recorded for another destination scope does not block this one.
	[Fact]
	public async Task IgnoreAnUnfinishedRebuildOfAnotherScope()
	{
		var harness = await Harness.CreateAsync().ConfigureAwait(false);
		await using var lifetime = harness;
		_ = await harness.Checkpoints.BindSubscriptionAsync(harness.ProgressName,
			[new SubscriptionMember(SubscriptionKeys.ProjectionKey(typeof(Item)), new string('A', 64), "other/destination")
			{ DestinationScope = "other-tenant" }], CancellationToken.None).ConfigureAwait(false);

		await harness.RebuildAsync().ConfigureAwait(false);

		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
	}

	// SAFETY: a holder whose tenure is older than the one that last cleared the destination is refused at its clear,
	// and the newer rebuild's rows survive. This is the holder that stalled past its lease and woke up after a newer
	// rebuild finished; through the in-memory store the fence is checked under the store's write gate.
	[Fact]
	public async Task RefuseTheClearOfAHolderWithAnOlderTenure()
	{
		var leases = new ControllableLeaseFactory { NextToken = 8 };
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		await harness.RebuildAsync().ConfigureAwait(false);

		leases.NextToken = 5;
		harness.Folded.Clear();
		var refused = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		refused.Message.ShouldContain("refused at its clear");
		harness.Folded.ShouldBeEmpty();
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBeNull("a refused run records no progress");

		// LIVENESS: a holder with a newer tenure clears and rebuilds.
		leases.NextToken = 9;
		await harness.RebuildAsync().ConfigureAwait(false);
		harness.Folded.Count.ShouldBe(6);
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
	}

	// SAFETY: a lease that carries no fencing token cannot order clears at the destination, so the rebuild refuses
	// to start rather than clearing unfenced; nothing is folded and the destination is untouched.
	[Fact]
	public async Task RefuseToStartUnderALeaseThatCarriesNoFencingToken()
	{
		var leases = new ControllableLeaseFactory();
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		await harness.RebuildAsync().ConfigureAwait(false);

		leases.NextToken = null;
		harness.Folded.Clear();
		var refused = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		refused.Message.ShouldContain("carries no fencing token");
		harness.Folded.ShouldBeEmpty();
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);

		// LIVENESS: the same rebuild runs once the lease carries a token.
		leases.NextToken = 8;
		await harness.RebuildAsync().ConfigureAwait(false);
		harness.Folded.Count.ShouldBe(6);
	}

	// SAFETY: progress recorded on a clear that a newer clear has undone is not resumed over the missing rows. Its
	// writes are refused by the fence, the progress is retired, and the destination is cleared again under this run's
	// token. LIVENESS: the rebuild then completes with exactly the rows of an uninterrupted run.
	[Fact]
	public async Task RetireProgressWhoseClearWasUndoneAndRebuildFromTheStart()
	{
		var leases = new ControllableLeaseFactory { NextToken = 7 };
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		harness.CrashAt = 5;
		_ = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBe(4);

		// Another rebuild cleared the destination under a newer token and died before recording progress.
		(await harness.Positioned.ClearAsync(8, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();

		harness.CrashAt = null;
		harness.Folded.Clear();
		leases.NextToken = 9;
		await harness.RebuildAsync().ConfigureAwait(false);

		// The first page of the resumed progress is folded and refused at its write; the rebuild then starts over.
		harness.Folded.ShouldBe([5, 6, 1, 2, 3, 4, 5, 6], "the undone progress is retired and the stream folded from the start");
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBeNull();
	}

	// SAFETY: progress another run recorded on an OLDER clear, while this run was clearing, is replaced rather than left
	// for a later run to resume over the rows this clear removed. LIVENESS: this run then completes.
	[Fact]
	public async Task ReplaceProgressRecordedOnAnOlderClearWhileThisRunCleared()
	{
		var leases = new ControllableLeaseFactory { NextToken = 8 };
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		harness.Checkpoints.BeforeBind = (name, member) =>
		{
			harness.Checkpoints.BeforeBind = null;
			var older = member with { DefinitionHash = ProjectionRebuildProgress.RunFingerprint(member.Destination, member.DestinationScope!, 7) };
			return harness.Checkpoints.Inner.BindSubscriptionAsync(name, [older], CancellationToken.None);
		};

		await harness.RebuildAsync().ConfigureAwait(false);

		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBeNull();
	}

	// SAFETY: progress recorded on a NEWER clear is never displaced by a run holding an older token.
	[Fact]
	public async Task RefuseToReplaceProgressRecordedOnANewerClear()
	{
		var leases = new ControllableLeaseFactory { NextToken = 8 };
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		harness.Checkpoints.BeforeBind = (name, member) =>
		{
			harness.Checkpoints.BeforeBind = null;
			var newer = member with { DefinitionHash = ProjectionRebuildProgress.RunFingerprint(member.Destination, member.DestinationScope!, 9) };
			return harness.Checkpoints.Inner.BindSubscriptionAsync(name, [newer], CancellationToken.None);
		};

		_ = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		harness.Folded.ShouldBeEmpty();
		(await harness.ProgressPositionAsync().ConfigureAwait(false)).ShouldBeNull("the newer progress is untouched and holds no position yet");
	}

	// SAFETY: a rebuild whose destination a newer clear emptied between its last write and its completion is not
	// reported complete. LIVENESS: re-running it under a newer lease completes it.
	[Fact]
	public async Task RefuseToReportCompleteADestinationANewerClearEmptied()
	{
		var leases = new ControllableLeaseFactory { NextToken = 7 };
		var harness = await Harness.CreateAsync(leases).ConfigureAwait(false);
		await using var lifetime = harness;
		harness.Checkpoints.AfterRebuildRelease = async () =>
			(await harness.Positioned.ClearAsync(8, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();

		var refused = await Should.ThrowAsync<InvalidOperationException>(() => harness.RebuildAsync()).ConfigureAwait(false);

		refused.Message.ShouldContain("not reported complete");
		(await harness.Service.GetStatusAsync<Item>(CancellationToken.None).ConfigureAwait(false)).State
			.ShouldNotBe(ProjectionRebuildState.Completed);

		leases.NextToken = 9;
		await harness.RebuildAsync().ConfigureAwait(false);
		await harness.ShouldHoldExactlyAsync(Expected).ConfigureAwait(false);
		(await harness.Service.GetStatusAsync<Item>(CancellationToken.None).ConfigureAwait(false)).State
			.ShouldBe(ProjectionRebuildState.Completed);
	}

	// SAFETY: progress recorded without an epoch never reads as carrying one, so it is retired rather than resumed
	// under an invented epoch. The marker is four hex digits, so a plain fingerprint would carry it about once in
	// 65,536 runs; this draws enough to see it several times. LIVENESS: an epoch that is recorded is read back.
	[Fact]
	public void NeverReadAnEpochFromProgressRecordedWithoutOne()
	{
		for (var n = 0; n < 400_000; n++)
		{
			ProjectionRebuildProgress.Epoch(ProjectionRebuildProgress.RunFingerprint("destination", "scope", null)).ShouldBeNull();
		}

		ProjectionRebuildProgress.Epoch(ProjectionRebuildProgress.RunFingerprint("destination", "scope", 42)).ShouldBe(42);
	}

	[MessageName("Tests.RebuildDurability.ItemAdded")]
	internal sealed record ItemAdded(int Sequence) : DomainEvent;

	internal sealed class Item
	{
		public List<int> Seen { get; set; } = [];
	}

	private sealed class Harness : IAsyncDisposable
	{
		private readonly ServiceProvider _provider;

		private Harness(ServiceProvider provider, FailingCheckpointStore checkpoints)
		{
			_provider = provider;
			Checkpoints = checkpoints;
		}

		internal List<int> Folded { get; } = [];

		internal int? CrashAt { get; set; }

		internal Action<int>? OnFold { get; set; }

		internal FailingCheckpointStore Checkpoints { get; }

		internal IProjectionStore<Item> Store => _provider.GetRequiredService<IProjectionStore<Item>>();

		internal IPositionedProjectionStore<Item> Positioned =>
			(IPositionedProjectionStore<Item>)Store.GetService(typeof(IPositionedProjectionStore<Item>))!;

		internal static async Task<Harness> CreateAsync(ILeaderElectionFactory? leases = null)
		{
			Harness? harness = null;
			var checkpoints = new FailingCheckpointStore(new InMemorySubscriptionCheckpointStore());
			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddInMemoryProjectionStore<Item>();
			_ = services.AddProjectionRebuild();
			_ = services.Configure<ProjectionRebuildOptions>(o =>
			{
				o.OfflineRebuildAcknowledged = true;
				o.SingleHost = leases is null;
				o.BatchSize = 2;
				o.BatchDelay = TimeSpan.Zero;
			});
			_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
			{
				_ = es.UseInMemory();
				_ = es.RegisterEventTypes(typeof(ItemAdded));
				_ = es.AddProjection<Item>(p => p.Async().When<ItemAdded>((item, e) =>
				{
					if (harness!.CrashAt == e.Sequence) { throw new InvalidOperationException("simulated crash"); }
					harness.Folded.Add(e.Sequence);
					harness.OnFold?.Invoke(e.Sequence);
					item.Seen.Add(e.Sequence);
				}));
				_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "rebuild-durability/events/views");
			}));
			_ = services.AddSingleton<ISubscriptionCheckpointStore>(checkpoints);
			if (leases is not null) { _ = services.AddSingleton(leases); }

			harness = new Harness(services.BuildServiceProvider(), checkpoints);
			var events = harness._provider.GetRequiredService<IEventStore>();
			for (var n = 1; n <= 6; n++)
			{
				var id = "item-" + (char)('a' + ((n - 1) % 3));
				_ = await events.AppendAsync(id, "Item", [new ItemAdded(n)], n <= 3 ? -1 : 0, CancellationToken.None)
					.ConfigureAwait(false);
			}

			return harness;
		}

		internal IProjectionRebuildService Service => _provider.GetRequiredService<IProjectionRebuildService>();

		internal Task RebuildAsync() => Service.RebuildAsync<Item>(CancellationToken.None);

		internal string ProgressName => ProjectionRebuildService.ProgressSubscriptionName(
			_provider.GetRequiredService<IOptions<GlobalStreamProjectionOptions>>().Value.ProjectionName);

		internal async Task<long?> ProgressPositionAsync()
		{
			var roster = await Checkpoints.ReadSubscriptionAsync(ProgressName, CancellationToken.None).ConfigureAwait(false);
			return roster.Members.SingleOrDefault()?.Position;
		}

		internal async Task ShouldHoldExactlyAsync(Dictionary<string, int[]> expected)
		{
			(await Store.CountAsync(null, CancellationToken.None).ConfigureAwait(false)).ShouldBe(expected.Count);
			foreach (var (id, seen) in expected)
			{
				(await Store.GetByIdAsync(id, CancellationToken.None).ConfigureAwait(false))!.Seen.ToArray().ShouldBe(seen, $"row '{id}'");
			}
		}

		public ValueTask DisposeAsync() => _provider.DisposeAsync();
	}

	/// <summary>Forwards to a real checkpoint store, failing one rebuild-progress advance on request.</summary>
	private sealed class FailingCheckpointStore(ISubscriptionCheckpointStore inner) : ISubscriptionCheckpointStore
	{
		private int _rebuildAdvances;

		internal int? FailRebuildAdvance { get; set; }

		internal Func<string, SubscriptionMember, Task>? BeforeBind { get; set; }

		internal ISubscriptionCheckpointStore Inner => inner;

		public async Task<SubscriptionRoster> BindSubscriptionAsync(string subscriptionName, IReadOnlyList<SubscriptionMember> members,
			CancellationToken cancellationToken)
		{
			if (BeforeBind is { } before && subscriptionName.StartsWith("rebuild:", StringComparison.Ordinal))
			{
				await before(subscriptionName, members[0]).ConfigureAwait(false);
			}

			return await inner.BindSubscriptionAsync(subscriptionName, members, cancellationToken).ConfigureAwait(false);
		}

		public Task<SubscriptionRoster> ReadSubscriptionAsync(string subscriptionName, CancellationToken cancellationToken) =>
			inner.ReadSubscriptionAsync(subscriptionName, cancellationToken);

		internal Func<Task>? AfterRebuildRelease { get; set; }

		public async Task<bool> ReleaseSubscriptionMemberAsync(string subscriptionName, string projectionKey, Guid bindingId,
			CancellationToken cancellationToken)
		{
			var released = await inner.ReleaseSubscriptionMemberAsync(subscriptionName, projectionKey, bindingId, cancellationToken)
				.ConfigureAwait(false);
			if (AfterRebuildRelease is { } after && subscriptionName.StartsWith("rebuild:", StringComparison.Ordinal))
			{
				AfterRebuildRelease = null;
				await after().ConfigureAwait(false);
			}

			return released;
		}

		public Task<long?> GetCheckpointAsync(string subscriptionName, string projectionKey, CancellationToken cancellationToken) =>
			inner.GetCheckpointAsync(subscriptionName, projectionKey, cancellationToken);

		public Task<CheckpointAdvanceOutcome> AdvanceCheckpointAsync(string subscriptionName, string projectionKey, Guid bindingId,
			long? expectedPosition, long newPosition, CancellationToken cancellationToken)
		{
			if (subscriptionName.StartsWith("rebuild:", StringComparison.Ordinal)
				&& ++_rebuildAdvances == FailRebuildAdvance)
			{
				throw new TimeoutException("simulated crash before the checkpoint landed");
			}

			return inner.AdvanceCheckpointAsync(subscriptionName, projectionKey, bindingId, expectedPosition, newPosition,
				cancellationToken);
		}

		public Task<IReadOnlyList<SubscriptionCheckpoint>> EnumerateCheckpointsAsync(CancellationToken cancellationToken) =>
			inner.EnumerateCheckpointsAsync(cancellationToken);
	}

	private sealed class ControllableLeaseFactory : ILeaderElectionFactory
	{
		internal bool GrantNext { get; set; } = true;

		internal long? NextToken { get; set; } = 7;

		internal List<ControllableLease> Created { get; } = [];

		public ILeaderElection CreateElection(string resourceName, string? candidateId)
		{
			var lease = new ControllableLease(candidateId ?? "candidate", GrantNext, NextToken);
			Created.Add(lease);
			return lease;
		}

		public IHealthBasedLeaderElection CreateHealthBasedElection(string resourceName, string? candidateId) =>
			throw new NotSupportedException();
	}

	private sealed class ControllableLease(string candidateId, bool grant, long? token) : ILeaderElection
	{
		private Leadership? _tenure;

		public event EventHandler<LeaderElectionEventArgs>? BecameLeader { add { } remove { } }

		public event EventHandler<LeaderElectionEventArgs>? LostLeadership { add { } remove { } }

		public event EventHandler<LeaderChangedEventArgs>? LeaderChanged { add { } remove { } }

		public event EventHandler<LeaderElectionAcquisitionFailedEventArgs>? AcquisitionFailed { add { } remove { } }

		internal bool Disposed { get; private set; }

		public Task NotificationsCompleted => Task.CompletedTask;

		public string CandidateId => candidateId;

		public bool IsLeader => _tenure is not null;

		public Leadership? CurrentLeadership => _tenure;

		public string? CurrentLeaderId => _tenure is null ? null : candidateId;

		internal void Lose() => _tenure = null;

		public Task StartAsync(CancellationToken cancellationToken)
		{
			_tenure = grant ? new Leadership(token, DateTimeOffset.UtcNow) : null;
			return Task.CompletedTask;
		}

		public Task StopAsync(CancellationToken cancellationToken)
		{
			_tenure = null;
			return Task.CompletedTask;
		}

		public ValueTask DisposeAsync()
		{
			Disposed = true;
			return ValueTask.CompletedTask;
		}
	}
}
