// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly -- fakes store ValueTask in setup
#pragma warning disable CA1506 // Avoid excessive class coupling -- host tests require many DI types

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

// The global-stream host's checkpoint is a prefix claim, exactly as the async host's is. These arms
// hand it a RAW query (the contiguity decorator displaced, as a consumer's earlier TryAdd registration
// does) and assert the checkpoint write itself refuses to pass a missing position.
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class GlobalStreamProjectionHostContiguityShould
{
	// SAFETY: page [1, 3] -- position 2 is missing. The checkpoint may reach 1 and must never pass it,
	// and the event above the gap must not be applied.
	[Fact]
	public async Task NotCheckpointPastAGapInAnUndecoratedRead()
	{
		var (written, applied) = await RunAsync([1, 3]).ConfigureAwait(false);

		written.ShouldAllBe(p => p <= 1);
		applied.ShouldBe(1);
	}

	// LIVENESS: the same host over a contiguous page advances through it.
	[Fact]
	public async Task CheckpointThroughAContiguousRead()
	{
		var (written, applied) = await RunAsync([1, 2]).ConfigureAwait(false);

		written.ShouldContain(2);
		applied.ShouldBe(2);
	}

	// A query that keeps returning a position the host has already applied is a provider fault. The
	// host must refuse the page without rolling back to its last checkpoint, or every retry re-applies
	// the events folded since then into the in-memory state.
	[Fact]
	public async Task NotReapplyEventsWhenTheQueryRepeatsAnAppliedPosition()
	{
		var (_, applied) = await RunAsync([1], exclusive: false, checkpointInterval: 100, minimumReads: 5).ConfigureAwait(false);

		applied.ShouldBe(1);
	}

	// A gap that persists reaches projection health, not only the log: a stall nobody can see is the
	// silent failure the hold exists to prevent.
	[Fact]
	public async Task ReportAPersistingGapToHealth()
	{
		var health = new ProjectionHealthState();

		_ = await RunAsync([1, 3], minimumReads: 8, health: health).ConfigureAwait(false);

		health.LastInlineError.ShouldNotBeNull();
	}

	// LIVENESS: a contiguous stream read repeatedly reports nothing to health.
	[Fact]
	public async Task ReportNothingToHealthForAContiguousStream()
	{
		var health = new ProjectionHealthState();

		_ = await RunAsync([1, 2], minimumReads: 8, health: health).ConfigureAwait(false);

		health.LastInlineError.ShouldBeNull();
	}

	private static async Task<(IReadOnlyList<long> Written, int Applied)> RunAsync(
		long[] positions, bool exclusive = true, int checkpointInterval = 1, int minimumReads = 2,
		ProjectionHealthState? health = null)
	{
		var page = positions.Select(p => new StoredEvent(
			$"evt-{p}", "agg-1", "TestAggregate", "TestEvent", "data"u8.ToArray(), null, p - 1, DateTimeOffset.UtcNow)
		{
			GlobalPosition = p,
		}).ToArray();

		var query = A.Fake<IGlobalStreamQuery>();
		var reads = 0;
		var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				var from = ((GlobalStreamPosition)call.Arguments[0]!).Position;
				if (Interlocked.Increment(ref reads) >= minimumReads)
				{
					secondRead.TrySetResult();
				}

				return new ValueTask<IReadOnlyList<PositionedEvent>>((page.Where(e => !exclusive || e.GlobalPosition > from).ToArray()).AtTheirPositions());
			});

		var projection = A.Fake<IGlobalStreamProjection<GlobalStreamTestState>>();
		var applied = 0;
		A.CallTo(() => projection.ApplyAsync(A<IDomainEvent>._, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				Interlocked.Increment(ref applied);
				return Task.CompletedTask;
			});

		var serializer = A.Fake<IEventSerializer>();
		A.CallTo(() => serializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(A.Fake<IDomainEvent>());

		var written = new List<long>();
		var checkpoints = SubscriptionCheckpointTestSetup.CreateFake();
		A.CallTo(() => checkpoints.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				lock (written)
				{
					written.Add((long)call.Arguments[4]!);
				}

				return Task.FromResult(CheckpointAdvanceOutcome.Advanced);
			});

		var services = new ServiceCollection()
			.AddSingleton(query)
			.AddSingleton(projection)
			.AddSingleton(checkpoints);
		if (health is not null)
		{
			_ = services.AddSingleton(health);
		}

		await using var provider = services.BuildServiceProvider();

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			provider.GetRequiredService<IServiceScopeFactory>(),
			serializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				CheckpointInterval = checkpointInterval,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			provider);

		using var cts = new CancellationTokenSource();
		await host.StartAsync(cts.Token).ConfigureAwait(false);
		try
		{
			await secondRead.Task.WaitAsync(
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
		}
		finally
		{
			await cts.CancelAsync().ConfigureAwait(false);
			await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
		}

		lock (written)
		{
			return ([.. written], Volatile.Read(ref applied));
		}
	}
}
