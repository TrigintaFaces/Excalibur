// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly (FakeItEasy .Returns stores ValueTask)

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// Binds what a projection host does when another reader has advanced the subscription checkpoint.
/// </summary>
/// <remarks>
/// <para>
/// <b>What was wrong.</b> Losing the compare-and-set returned from the background service, which ends it
/// permanently. Standing down is only correct if the winner is guaranteed to keep running, and nothing
/// guarantees that: after a rolling deploy the surviving process is the one that quit, no reader is
/// processing the subscription, and the application still reports healthy. A permanent exit converts a
/// transient overlap into a permanent stall, which is worse precisely because nothing downstream can
/// detect it.
/// </para>
/// <para>
/// There was no test for the superseded path at all, which is why the exit shipped.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionHostStandsByWhenSupersededShould
{
	private readonly IGlobalStreamQuery _globalStreamQuery = A.Fake<IGlobalStreamQuery>();

	private readonly IGlobalStreamProjection<GlobalStreamTestState> _projection =
		A.Fake<IGlobalStreamProjection<GlobalStreamTestState>>();

	private readonly IEventSerializer _eventSerializer = A.Fake<IEventSerializer>();
	private readonly ISubscriptionCheckpointStore _checkpointStore = SubscriptionCheckpointTestSetup.CreateFake();
	private readonly IServiceProvider _serviceProvider = A.Fake<IServiceProvider>();
	private readonly IServiceScopeFactory _scopeFactory = A.Fake<IServiceScopeFactory>();

	/// <summary>
	/// SAFETY: a superseded reader keeps polling, so it can take over if the winner later stops.
	/// </summary>
	[Fact]
	public async Task Keep_polling_after_another_reader_takes_the_checkpoint()
	{
		var readsAfterSupersession = 0;
		var superseded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var polledAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		ArrangeOneEventPerPoll(() =>
		{
			if (!superseded.Task.IsCompleted)
			{
				return;
			}

			if (Interlocked.Increment(ref readsAfterSupersession) >= 2)
			{
				polledAgain.TrySetResult();
			}
		});

		// The mark is always taken by someone else.
		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				superseded.TrySetResult();
				return Task.FromResult(CheckpointAdvanceOutcome.Superseded);
			});

		var host = CreateHost();
		using var cts = new CancellationTokenSource();

		await host.StartAsync(cts.Token);
		await AwaitSignalAsync(superseded.Task);

		// The assertion: the host is STILL READING. Before the fix it returned here, so this never
		// completes, the wait times out, and the arm is RED.
		await AwaitSignalAsync(polledAgain.Task);

		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		readsAfterSupersession.ShouldBeGreaterThanOrEqualTo(
			2,
			"a reader that loses the race must keep polling, or a rolling deploy leaves the surviving "
			+ "process as the one that stood down and nothing processes the subscription.");
	}

	/// <summary>
	/// LIVENESS, and the property the arm above only NAMED: when the winner stops, the superseded reader
	/// actually takes over and advances the checkpoint itself.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The safety arm above asserts the reader keeps POLLING, and its own summary gives the reason as "so
	/// it can take over if the winner later stops" -- a property stated in a rationale and asserted
	/// nowhere. Polling is not taking over. A reader that re-reads forever and never advances again
	/// satisfies that arm completely while the subscription makes no progress, which is a LIVELOCK rather
	/// than the stall the fix removed.
	/// </para>
	/// <para>
	/// So this arm stops being superseded part-way -- the winner going away -- and asserts the reader
	/// advances its OWN mark afterwards. It is RED against a reader that exits on supersession, and also
	/// against one that keeps polling without ever re-attempting the advance.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task Take_over_and_advance_once_the_winner_stops()
	{
		var advancesAfterWinnerStopped = 0;
		var winnerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var tookOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var supersessions = 0;

		ArrangeOneEventPerPoll(onPoll: null);

		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				// The winner holds the mark for the first three attempts, then stops.
				if (Interlocked.Increment(ref supersessions) <= 3)
				{
					return Task.FromResult(CheckpointAdvanceOutcome.Superseded);
				}

				winnerStopped.TrySetResult();

				if (Interlocked.Increment(ref advancesAfterWinnerStopped) >= 2)
				{
					tookOver.TrySetResult();
				}

				return Task.FromResult(CheckpointAdvanceOutcome.Advanced);
			});

		var host = CreateHost();
		using var cts = new CancellationTokenSource();

		await host.StartAsync(cts.Token);
		await AwaitSignalAsync(winnerStopped.Task);
		await AwaitSignalAsync(tookOver.Task);

		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		advancesAfterWinnerStopped.ShouldBeGreaterThanOrEqualTo(
			2,
			"once the winner stops holding the mark, the superseded reader must ADVANCE, not merely keep "
			+ "polling. A reader that polls forever without re-attempting the advance leaves the "
			+ "subscription making no progress while every instance reports healthy -- the livelock that "
			+ "replaces the stall if re-contention is implemented without resuming the work.");
	}

	/// <summary>
	/// SAFETY: losing the race repeatedly without ever advancing surfaces through HEALTH, not just a log.
	/// </summary>
	/// <remarks>
	/// A warning line is read by whoever goes looking. A health state is read by the orchestrator deciding
	/// whether this instance is doing its job, and a reader locked in a standoff is doing none of it. The
	/// arm pairs with the liveness one below, because a bound that fires on the FIRST loss would report a
	/// rolling deploy -- two readers overlapping for a cycle or two, which is ordinary -- as a fault.
	/// </remarks>
	[Fact]
	public async Task Report_unhealthy_after_repeatedly_losing_the_race()
	{
		var health = new ProjectionHealthState();
		A.CallTo(() => _serviceProvider.GetService(typeof(ProjectionHealthState))).Returns(health);

		var enoughLosses = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var losses = 0;

		ArrangeOneEventPerPoll(onPoll: null);

		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				if (Interlocked.Increment(ref losses) >= 8)
				{
					enoughLosses.TrySetResult();
				}

				return Task.FromResult(CheckpointAdvanceOutcome.Superseded);
			});

		var host = CreateHost();
		using var cts = new CancellationTokenSource();

		await host.StartAsync(cts.Token);
		await AwaitSignalAsync(enoughLosses.Task);

		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		_ = health.LastInlineError.ShouldNotBeNull(
			"a reader that has lost the race repeatedly without once advancing is in a standoff it cannot "
			+ "win, and that must reach health state. Before this, the supersession path only logged, so a "
			+ "permanent livelock was invisible to every consumer of the health endpoint.");

		health.LastErrorProjectionType.ShouldBe(
			nameof(GlobalStreamTestState),
			"the health record must name the projection whose reader is losing, or an operator cannot tell "
			+ "which subscription is contended.");
	}

	/// <summary>
	/// LIVENESS: a single supersession -- an ordinary rolling-deploy overlap -- is NOT reported unhealthy.
	/// </summary>
	/// <remarks>
	/// This is the arm that forbids the cheap version of the fix. Recording on every supersession would
	/// satisfy the safety arm above and make a normal deploy look like a fault, which trains an operator
	/// to ignore the signal -- so the bound is load-bearing in both directions and this pins the lower one.
	/// </remarks>
	[Fact]
	public async Task Stay_healthy_through_a_single_lost_race()
	{
		var health = new ProjectionHealthState();
		A.CallTo(() => _serviceProvider.GetService(typeof(ProjectionHealthState))).Returns(health);

		var advancedAfterOneLoss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var attempts = 0;

		ArrangeOneEventPerPoll(onPoll: null);

		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				// Lose exactly once, then win every time -- the rolling-deploy shape.
				if (Interlocked.Increment(ref attempts) == 1)
				{
					return Task.FromResult(CheckpointAdvanceOutcome.Superseded);
				}

				if (attempts >= 4)
				{
					advancedAfterOneLoss.TrySetResult();
				}

				return Task.FromResult(CheckpointAdvanceOutcome.Advanced);
			});

		var host = CreateHost();
		using var cts = new CancellationTokenSource();

		await host.StartAsync(cts.Token);
		await AwaitSignalAsync(advancedAfterOneLoss.Task);

		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		health.LastInlineError.ShouldBeNull(
			"one lost race is an ordinary overlap during a rolling deploy and must NOT report unhealthy. A "
			+ "bound that fires on the first loss is worse than none: it cries wolf on every deploy, and an "
			+ "operator who learns to ignore it cannot see the real standoff when it happens.");
	}

	/// <summary>
	/// LIVENESS: it re-reads the checkpoint after losing, rather than continuing from its own stale mark.
	/// </summary>
	/// <remarks>
	/// Without this the safety arm above would be satisfied by a host that ignored the outcome entirely
	/// and kept re-reading from its own position, which is the duplicate delivery the fix exists to avoid.
	/// </remarks>
	[Fact]
	public async Task Adopt_the_mark_of_the_reader_that_won_rather_than_its_own()
	{
		var reReadAfterSupersession = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var supersededOnce = false;

		ArrangeOneEventPerPoll(null);

		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				if (supersededOnce)
				{
					reReadAfterSupersession.TrySetResult();
				}

				return Task.FromResult<long?>(500);
			});

		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				supersededOnce = true;
				return Task.FromResult(CheckpointAdvanceOutcome.Superseded);
			});

		var host = CreateHost();
		using var cts = new CancellationTokenSource();

		await host.StartAsync(cts.Token);
		await AwaitSignalAsync(reReadAfterSupersession.Task);

		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// Re-reading the checkpoint AFTER losing is what adopting the other reader's mark looks like
		// from outside the host.
		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.MustHaveHappened(2, Times.OrMore);
	}

	private void ArrangeOneEventPerPoll(Action? onPoll)
	{
		var domainEvent = A.Fake<IDomainEvent>();

		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(null));

		A.CallTo(() => _globalStreamQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				onPoll?.Invoke();

				// One new event per poll, at the position immediately after the one requested: the
				// contiguous run every IGlobalStreamQuery returns.
				var from = ((GlobalStreamPosition)call.Arguments[0]!).Position;
				var storedEvent = new StoredEvent(
					"evt-1", "agg-1", "TestAggregate", "TestEvent", "data"u8.ToArray(), null, 5, DateTimeOffset.UtcNow)
				{
					GlobalPosition = from + 1,
				};
				return new ValueTask<IReadOnlyList<PositionedEvent>>((new[] { storedEvent }).AtTheirPositions());
			});

		A.CallTo(() => _globalStreamQuery.GetHeadPositionAsync(A<CancellationToken>._))
			.Returns(new ValueTask<long>(10L));
		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);
		A.CallTo(() => _projection.ApplyAsync(domainEvent, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);
	}

	private GlobalStreamProjectionHost<GlobalStreamTestState> CreateHost()
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton(_globalStreamQuery);
		_ = services.AddSingleton(_projection);
		_ = services.AddSingleton(_checkpointStore);

		var scopedProvider = services.BuildServiceProvider();
		var scope = A.Fake<IServiceScope>();
		A.CallTo(() => scope.ServiceProvider).Returns(scopedProvider);
		A.CallTo(() => _scopeFactory.CreateScope()).Returns(scope);

		return new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				CheckpointInterval = 1,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);
	}

	private static Task AwaitSignalAsync(Task signal) =>
		global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			signal,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)),
			cancellationToken: CancellationToken.None);
}

#pragma warning restore CA2012
