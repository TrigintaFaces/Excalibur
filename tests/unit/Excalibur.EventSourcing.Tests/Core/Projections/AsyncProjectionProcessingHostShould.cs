// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA1506 // Excessive class coupling -- integration-style tests for BackgroundService require many DI types

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Excalibur.EventSourcing.Tests.Projections;

using Microsoft.Extensions.Hosting;
using Tests.Shared.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// Tests for <see cref="AsyncProjectionProcessingHost"/>:
/// constructor null guards, ExecuteAsync behavior (no IGlobalStreamQuery,
/// no async registrations, event processing, checkpointing, error resilience,
/// graceful shutdown).
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class AsyncProjectionProcessingHostShould : IDisposable
{
	private readonly InMemoryProjectionRegistry _registry = new();
	private readonly InMemorySubscriptionCheckpointStore _checkpointStore = new();
	private readonly ServiceCollection _services = new();

	public void Dispose()
	{
		// no-op
	}

	private AsyncProjectionProcessingHost CreateHost(
		IServiceProvider? sp = null,
		IEventSerializer? serializer = null,
		GlobalStreamProjectionOptions? options = null,
		ILogger<AsyncProjectionProcessingHost>? logger = null)
	{
		serializer ??= A.Fake<IEventSerializer>();
		options ??= new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" };

		if (sp == null)
		{
			sp = _services.BuildServiceProvider();
		}

		return new AsyncProjectionProcessingHost(
			_registry,
			serializer,
			_checkpointStore,
			Options.Create(options),
			sp,
			logger ?? NullLogger<AsyncProjectionProcessingHost>.Instance);
	}

	[Fact]
	public void ThrowOnNullRegistry()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AsyncProjectionProcessingHost(
				null!,
				A.Fake<IEventSerializer>(),
				_checkpointStore,
				Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }),
				A.Fake<IServiceProvider>(),
				NullLogger<AsyncProjectionProcessingHost>.Instance));
	}

	[Fact]
	public void ThrowOnNullSerializer()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AsyncProjectionProcessingHost(
				_registry,
				null!,
				_checkpointStore,
				Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }),
				A.Fake<IServiceProvider>(),
				NullLogger<AsyncProjectionProcessingHost>.Instance));
	}

	[Fact]
	public void ThrowOnNullCheckpointStore()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AsyncProjectionProcessingHost(
				_registry,
				A.Fake<IEventSerializer>(),
				null!,
				Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }),
				A.Fake<IServiceProvider>(),
				NullLogger<AsyncProjectionProcessingHost>.Instance));
	}

	[Fact]
	public void ThrowOnNullOptions()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AsyncProjectionProcessingHost(
				_registry,
				A.Fake<IEventSerializer>(),
				_checkpointStore,
				null!,
				A.Fake<IServiceProvider>(),
				NullLogger<AsyncProjectionProcessingHost>.Instance));
	}

	[Fact]
	public void ThrowOnNullServiceProvider()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AsyncProjectionProcessingHost(
				_registry,
				A.Fake<IEventSerializer>(),
				_checkpointStore,
				Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }),
				null!,
				NullLogger<AsyncProjectionProcessingHost>.Instance));
	}

	[Fact]
	public void ThrowOnNullLogger()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AsyncProjectionProcessingHost(
				_registry,
				A.Fake<IEventSerializer>(),
				_checkpointStore,
				Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }),
				A.Fake<IServiceProvider>(),
				null!));
	}

	[Fact]
	public async Task RefuseMissingGlobalStreamQueryRatherThanReportCaughtUp()
	{
		_registry.Register(CreateAsyncRegistration());
		using var host = CreateHost();
		await Should.ThrowAsync<InvalidOperationException>(
			() => host.ProcessPendingAsync(CancellationToken.None));
	}

	[Fact]
	public async Task ReturnCaughtUpWithoutScanningWhenNoAsyncRegistrationsExist()
	{
		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		_services.AddSingleton(fakeQuery);
		using var provider = _services.BuildServiceProvider();
		using var host = CreateHost(provider);
		var result = await host.ProcessPendingAsync(CancellationToken.None);
		result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		result.EventsApplied.ShouldBe(0);
		A.CallTo(() => fakeQuery.ReadAllAsync(
			A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
	}
	[Fact]
	public async Task PollGlobalStream_WhenAsyncRegistrationsExist()
	{
		// Arrange
		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		var readAllCalled = 0;
		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				Interlocked.Increment(ref readAllCalled);
				return new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>());
			});

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();

		_registry.Register(CreateAsyncRegistration());

		var options = new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
		};

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		var host = CreateHost(sp, options: options);

		// Act
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);

		// Poll until ReadAllAsync is called — avoids fragile fixed-delay timing on CI runners.
		await WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref readAllCalled) > 0,
			TestTimeouts.Scale(TimeSpan.FromSeconds(4)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);

		await cts.CancelAsync().ConfigureAwait(false);
		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert — ReadAllAsync was called at least once (polling loop ran)
		A.CallTo(() => fakeQuery.ReadAllAsync(
			A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();
	}

	[Fact]
	public async Task ProcessEvents_AndAdvancePosition()
	{
		// Arrange
		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		var callCount = 0;
		var storedEvents = new List<StoredEvent>
		{
			new("evt-1", "order-1", "Order", "OrderCreated", Array.Empty<byte>(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
			new("evt-2", "order-1", "Order", "OrderShipped", Array.Empty<byte>(), null, 2, DateTimeOffset.UtcNow) { GlobalPosition = 2 },
		};

		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				var count = Interlocked.Increment(ref callCount);
				// Return events on first call, empty on subsequent calls (so loop idles)
				return new ValueTask<IReadOnlyList<PositionedEvent>>((
					count == 1
						? storedEvents
						: (IReadOnlyList<StoredEvent>)Array.Empty<StoredEvent>()).AtTheirPositions());
			});

		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => fakeSerializer.DeserializeEvent(A<byte[]>._, A<Type>._))
			.Returns(new TestOrderPlaced());

		var applyInvoked = 0;
		_registry.Register(new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (events, ctx, sp, ct) =>
			{
				Interlocked.Add(ref applyInvoked, events.Count);
				return Task.CompletedTask;
			}));

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();

		var options = new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
			CheckpointInterval = 100, // custom-host option; built-in processing checkpoints each page
		};

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		var host = CreateHost(sp, fakeSerializer, options);

		// Act
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);

		// Poll until apply is invoked — avoids fragile fixed-delay timing on CI runners.
		await WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref applyInvoked) > 0,
			TestTimeouts.Scale(TimeSpan.FromSeconds(4)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);

		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert — events were dispatched to projection apply delegate
		applyInvoked.ShouldBeGreaterThan(0);
	}

	[Fact]
	public async Task Dispatch_the_whole_batch_once_in_stream_order_carrying_each_events_own_aggregate()
	{
		// Arrange — events from 2 different aggregates in one batch
		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		var callCount = 0;
		var storedEvents = new List<StoredEvent>
		{
			new("e1", "order-1", "Order", "OrderCreated", Array.Empty<byte>(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
			new("e2", "order-2", "Order", "OrderCreated", Array.Empty<byte>(), null, 2, DateTimeOffset.UtcNow) { GlobalPosition = 2 },
			new("e3", "order-1", "Order", "OrderShipped", Array.Empty<byte>(), null, 3, DateTimeOffset.UtcNow) { GlobalPosition = 3 },
		};

		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				var count = Interlocked.Increment(ref callCount);
				return new ValueTask<IReadOnlyList<PositionedEvent>>((
					count == 1
						? storedEvents
						: (IReadOnlyList<StoredEvent>)Array.Empty<StoredEvent>()).AtTheirPositions());
			});

		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => fakeSerializer.DeserializeEvent(A<byte[]>._, A<Type>._))
			.Returns(new TestOrderPlaced());

		var applyCallContexts = new List<string>();
		_registry.Register(new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (events, ctx, sp, ct) =>
			{
				// Record the aggregate carried by EACH event, in the order delivered.
				applyCallContexts.Add(string.Join(",", events.Select(static e => e.AggregateId)));
				return Task.CompletedTask;
			}));

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();

		var options = new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
		};

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		var host = CreateHost(sp, fakeSerializer, options);

		// Act
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);

		await WaitHelpers.WaitUntilAsync(
			() => applyCallContexts.Count >= 1,
			TestTimeouts.Scale(TimeSpan.FromSeconds(4)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);

		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// ONE call, carrying every event in GLOBAL ORDER, each with its own aggregate.
		//
		// This replaces an assertion that the host dispatched once PER AGGREGATE. That grouping was the
		// defect: a projection keyed by anything other than the aggregate maps events from many
		// aggregates onto one projection id, so it was written once per group -- and group order is
		// first-seen order, not stream order. The same id could be written at a later position and then
		// an earlier one, inside a single batch, with no concurrency involved.
		//
		// Strengthened rather than relaxed: the old arm only counted calls, this one pins the ORDER,
		// which is the property that was actually broken.
		applyCallContexts.Count.ShouldBe(
			1,
			"the batch must be delivered as one ordered fold, not split into per-aggregate calls.");
		applyCallContexts[0].ShouldBe(
			"order-1,order-2,order-1",
			"events must arrive in global stream order, each carrying the aggregate it came from.");
	}

	[Theory]
	[InlineData(null)]
	[InlineData(2L)]
	[Trait("Pattern", "Regression")]
	public async Task ReportAReApplicationOnlyForEventsItsOwnCheckpointSaysItApplied(long? effectedThrough)
	{
		// THE PROPERTY, not the mechanism. The previous version of this arm asserted that classification
		// followed the stream head captured at start -- which was a true statement about the
		// implementation and said nothing about what a consumer is promised. IsReplay = true tells a
		// handler an effect has ALREADY been performed, so it may skip one; the only durable evidence
		// that anything was ever delivered to this subscription is its own checkpoint. The head says an
		// event was committed before this run, which is a fact about the STORE.
		//
		// The null case is the one the head-based version could not express: a subscription with no
		// checkpoint has no evidence of any delivery, so NOTHING is a re-application. Under the old
		// predicate every event at or below the head -- all of them -- was reported as already applied,
		// and because the advance is independent of this flag they were marked done with their effects
		// suppressed.
		var query = A.Fake<IGlobalStreamQuery>();
        if (effectedThrough is { } seeded)
        {
            await SeedDefinitionAsync();
			_ = await _checkpointStore.AdvanceBoundCheckpointAsync(
				"AsyncProjectionProcessingHost",
				AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)),
				null, seeded, TestContext.Current.CancellationToken)
				.ConfigureAwait(false);
		}
		var stored = Enumerable.Range(1, 4).Select(i => new StoredEvent(
			$"e{i}", $"order-{i % 2}", "Order", "OrderCreated", [], null, i, DateTimeOffset.UtcNow)
			{ GlobalPosition = i }).ToArray();
		A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition position, int _, CancellationToken _) =>
				new ValueTask<IReadOnlyList<PositionedEvent>>((stored.Where(e => e.GlobalPosition > position.Position).ToArray()).AtTheirPositions()));
		var serializer = A.Fake<IEventSerializer>();
		A.CallTo(() => serializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(new TestOrderPlaced());
		var observed = new List<(long? Position, bool Replay)>();
		var batchHighWaterMarks = new List<long?>();
		var expectedDeliveries = stored.Count(e => e.GlobalPosition > (effectedThrough ?? 0));
		var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_registry.Register(new ProjectionRegistration(typeof(OrderSummary), ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(), inlineApply: (events, context, _, _) =>
			{
				observed.AddRange(events.Select(e => (e.GlobalPosition, context.IsReplay)));
				batchHighWaterMarks.Add(context.GlobalPosition);

				// A seeded checkpoint means the host resumes ABOVE it, so only the events past it are
				// ever delivered. Waiting for the whole stream here would time out rather than fail.
				if (observed.Count >= expectedDeliveries)
				{
					applied.TrySetResult();
				}
				return Task.CompletedTask;
			}));
		_services.AddSingleton(query);
		using var provider = _services.BuildServiceProvider();
		using var host = CreateHost(provider, serializer, new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
			CheckpointInterval = 1,
		});
		var projectionKey = AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary));
		await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			await applied.Task.WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(10))).ConfigureAwait(false);

			// The apply callback signals from INSIDE the batch, before the host has persisted the
			// checkpoint, so the StopAsync below can cut that write off. Wait for the durable value
			// while the host is still running; the assertion on it stays after the stop.
			await WaitHelpers.WaitUntilAsync(
				async token => await _checkpointStore
					.GetCheckpointAsync("AsyncProjectionProcessingHost", projectionKey, token)
					.ConfigureAwait(false) == 4L,
				TestTimeouts.Scale(TimeSpan.FromSeconds(10)),
				TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
		}
		finally
		{
			await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
		}
		observed.ShouldBe(stored
			.Where(e => e.GlobalPosition > (effectedThrough ?? 0))
			.Select(e => ((long?)e.GlobalPosition, effectedThrough is { } m && e.GlobalPosition <= m))
			.ToList());
		observed.ShouldAllBe(
			o => !o.Replay,
			customMessage: "an event above the run-start checkpoint has had no effect performed for it");

		// The batch-level context must carry the LAST event's position, not the first. This is the only
		// host-level cover for that wiring -- the context type is covered in isolation elsewhere, but
		// nothing else asserts the host populates it from the right end of the page, and it is shipped
		// public surface that handlers read as the batch's high-water mark.
		batchHighWaterMarks.ShouldAllBe(
			m => m == 4L,
			customMessage: "the batch context's position is the page's last event");
		var checkpoint = await _checkpointStore
			.GetCheckpointAsync("AsyncProjectionProcessingHost", projectionKey, CancellationToken.None)
			.ConfigureAwait(false);
		checkpoint.ShouldBe(4L);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	[Trait("Pattern", "Regression")]
	public async Task RetryTheFailedBatchWithoutAdvancingPastIt(bool recover)
	{
		// REWRITTEN, and the reason is the point. This arm used to pick which run to fail by its REPLAY
		// CLASSIFICATION -- head = 1 made event 1 a "replay run" and event 2 a "live run" inside one
		// batch. That split was an artefact of classifying against the stream head. A re-application is
		// now decided by the subscription's own checkpoint, and the host never reads at or below its own
		// checkpoint, so a batch cannot contain both kinds and the old theory had no cases left.
		//
		// What that arm was really protecting is unchanged and is asserted here directly: a failed apply
		// must NOT advance the checkpoint past the events it failed on, and the retry must re-read them.
		// Asserting the classification instead was asserting the mechanism.
		var query = A.Fake<IGlobalStreamQuery>();
		var stored = Enumerable.Range(1, 2).Select(i => new StoredEvent(
			$"e{i}", "order-1", "Order", "OrderCreated", [], null, i, DateTimeOffset.UtcNow)
			{ GlobalPosition = i }).ToArray();
		var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition position, int _, CancellationToken _) =>
			{
				if (position.Position == 2)
				{
					advanced.TrySetResult();
				}
				return new ValueTask<IReadOnlyList<PositionedEvent>>((
					stored.Where(e => e.GlobalPosition > position.Position).ToArray()).AtTheirPositions());
			});
		var serializer = A.Fake<IEventSerializer>();
		A.CallTo(() => serializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(new TestOrderPlaced());
		var observed = new List<(long? Position, bool Replay)>();
		var applies = 0;
		var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_registry.Register(new ProjectionRegistration(typeof(OrderSummary), ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(), inlineApply: (events, context, _, _) =>
			{
				observed.AddRange(events.Select(e => (e.GlobalPosition, context.IsReplay)));
				applies++;
				if (recover && applies > 1)
				{
					return Task.CompletedTask;
				}

				if (applies >= 2)
				{
					retried.TrySetResult();
				}

				throw new InvalidOperationException("Injected apply failure");
			}));
		_services.AddSingleton(query);
		using var provider = _services.BuildServiceProvider();
		using var host = CreateHost(provider, serializer, new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
			CheckpointInterval = 1,
		});
		await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			await (recover ? advanced.Task : retried.Task)
				.WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
		}
		finally
		{
			await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
		}

		var checkpoints = await _checkpointStore.EnumerateCheckpointsAsync(CancellationToken.None)
			.ConfigureAwait(false);
		if (recover)
		{
			checkpoints.ShouldHaveSingleItem().Position.ShouldBe(2L);
		}
		else
		{
			checkpoints.ShouldBeEmpty("a batch whose apply threw must not move the mark past it");
		}

		// The retry re-reads the SAME events rather than skipping them.
		observed.Take(4).Select(e => e.Position).ShouldBe(new long?[] { 1, 2, 1, 2 });

		// And every one of them is a first delivery: the host resumes ABOVE its checkpoint, so it never
		// hands a handler an event its own durable mark says was already applied. A true here would be
		// telling a handler to skip an effect that was never performed.
		observed.ShouldAllBe(
			e => !e.Replay,
			customMessage: "the host delivers only events above its checkpoint, so none is a re-application");
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task SaveNoCheckpointWhenStoppedPartWayThroughABatch()
	{
		// The safety property, kept. This arm used to pass for an incidental reason: the stream head
		// split one page into a "replay run" and a "live run", and the SECOND run's cancellation check
		// was what stopped the advance. Classification now reads the subscription's own checkpoint, the
		// host never reads at or below it, and a page is therefore ONE run -- so the accident is gone
		// and the property had to be made real. It is now enforced where it belongs: the advance itself
		// refuses to move when the token is cancelled.
		//
		// The handler below catches OperationCanceledException and returns, which is the case that
		// matters -- the host cannot distinguish it from a clean apply, so the only safe reading of a
		// cancelled apply is that it did not complete. Advancing would mark these events done and the
		// shutdown flush would persist it, after which nothing redelivers them.
		var query = A.Fake<IGlobalStreamQuery>();
		var stored = Enumerable.Range(1, 2).Select(i => new StoredEvent(
			$"e{i}", "order-1", "Order", "OrderCreated", [], null, i, DateTimeOffset.UtcNow)
			{ GlobalPosition = i }).ToArray();
		A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>((stored).AtTheirPositions()));
		var serializer = A.Fake<IEventSerializer>();
		A.CallTo(() => serializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(new TestOrderPlaced());
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var observed = new List<long?>();
		_registry.Register(new ProjectionRegistration(typeof(OrderSummary), ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(), inlineApply: async (events, _, _, token) =>
			{
				observed.AddRange(events.Select(e => e.GlobalPosition));
				entered.TrySetResult();
				// Hold the run until StopAsync cancels it, then finish normally. Shutdown must not
				// persist a checkpoint for it.
				try
				{
					await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
				}
			}));
		_services.AddSingleton(query);
		using var provider = _services.BuildServiceProvider();
		using var host = CreateHost(provider, serializer, new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test", CheckpointInterval = 1 });
		await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			await entered.Task.WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
		}
		finally
		{
			await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
		}
		// One run, so the whole page reaches the apply in a single call -- never split, never partly
		// dispatched.
		observed.ShouldBe(new long?[] { 1, 2 });

		// THE SAFETY PROPERTY: nothing is persisted for a run shutdown cancelled, so the next start
		// re-reads it. A duplicate delivery is declared and handlers owe idempotency; an event marked
		// done that nobody applied is neither.
		var checkpoints = await _checkpointStore.EnumerateCheckpointsAsync(CancellationToken.None).ConfigureAwait(false);
		checkpoints.ShouldBeEmpty("a run cancelled by shutdown must not leave a checkpoint behind");
	}

	[Fact]
	public async Task RestoreCheckpoint_OnStartup()
	{
		// Arrange — store a checkpoint so the host resumes from it
        await SeedDefinitionAsync();
		await _checkpointStore.AdvanceBoundCheckpointAsync("AsyncProjectionProcessingHost", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), null, 42, CancellationToken.None)
			.ConfigureAwait(false);

		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		GlobalStreamPosition? capturedPosition = null;

		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition pos, int _, CancellationToken _) =>
			{
				capturedPosition ??= pos;
				return new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>());
			});

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();
		_registry.Register(CreateAsyncRegistration());

		var options = new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
		};

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		var host = CreateHost(sp, options: options);

		// Act
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);

		// Poll until capturedPosition is set — avoids fragile fixed-delay timing on CI runners.
		await WaitHelpers.WaitUntilAsync(
			() => capturedPosition != null,
			TestTimeouts.Scale(TimeSpan.FromSeconds(4)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);

		await cts.CancelAsync().ConfigureAwait(false);
		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert — polling started from the checkpointed position (42)
		capturedPosition.ShouldNotBeNull();
		capturedPosition.Position.ShouldBe(42);
	}

	[Fact]
	public async Task HaltOnUndeserializablePoisonEvent_WithoutApplyingPastIt()
	{
		// Arrange — bd-red2ha (S841): an undeserializable (poison) event now HALTS the host instead of
		// skip-and-advance. The poison event is FIRST, so the good event after it must NOT be applied.
		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		var callCount = 0;
		var storedEvents = new List<StoredEvent>
		{
			new("e1", "order-1", "Order", "BadEvent", Array.Empty<byte>(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
			new("e2", "order-1", "Order", "GoodEvent", Array.Empty<byte>(), null, 2, DateTimeOffset.UtcNow) { GlobalPosition = 2 },
		};

		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				var count = Interlocked.Increment(ref callCount);
				return new ValueTask<IReadOnlyList<PositionedEvent>>((
					count == 1
						? storedEvents
						: (IReadOnlyList<StoredEvent>)Array.Empty<StoredEvent>()).AtTheirPositions());
			});

		var poisonObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType("BadEvent"))
			.Invokes(() => poisonObserved.TrySetResult())
			.Throws(new InvalidOperationException("Unknown event type"));
		A.CallTo(() => fakeSerializer.ResolveType("GoodEvent"))
			.Returns(typeof(TestOrderPlaced));
		A.CallTo(() => fakeSerializer.DeserializeEvent(A<byte[]>._, typeof(TestOrderPlaced)))
			.Returns(new TestOrderPlaced());

		var appliedCount = 0;
		_registry.Register(new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (events, ctx, sp, ct) =>
			{
				Interlocked.Add(ref appliedCount, events.Count);
				return Task.CompletedTask;
			}));

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		var host = CreateHost(sp, fakeSerializer, new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
		});

		// Act — start, wait until the host reaches the poison event, give halt-vs-advance a window, then stop.
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);
		await poisonObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
		await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert — the host HALTED at the poison; the good event AFTER it was NOT applied (no skip-and-advance,
		// so the poison is reprocessed on restart rather than silently skipped).
		appliedCount.ShouldBe(0);
	}

	[Fact]
	public async Task LatchTheHaltIntoHealthStateSoAStoppedHostIsNotReportedHealthy()
	{
		// THE WIRING HALF, and it is the half that was missing from the field this replaces.
		// ProjectionHealthState.AsyncLag existed, was published in the API baseline, was compared against
		// thresholds by the health check -- and NO host ever assigned it, so the check reported healthy at
		// every lag. Arms that set the field themselves could not see that. So this arm asserts the HOST
		// writes the latch, driving the real poison path, rather than calling RecordHalt itself.
		var healthState = new ProjectionHealthState();

		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		var storedEvents = new List<StoredEvent>
		{
			new("e1", "order-1", "Order", "BadEvent", Array.Empty<byte>(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
		};

        // A durable poison event remains readable until the checkpoint passes it.
        A.CallTo(() => fakeQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
            .Returns(new ValueTask<IReadOnlyList<PositionedEvent>>((storedEvents).AtTheirPositions()));

		var poisonObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType("BadEvent"))
			.Invokes(() => poisonObserved.TrySetResult())
			.Throws(new InvalidOperationException("Unknown event type"));

		_registry.Register(CreateAsyncRegistration());
		_ = _services.AddSingleton(fakeQuery);
		_ = _services.AddSingleton(healthState);
		var sp = _services.BuildServiceProvider();

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(5)));
		using var host = CreateHost(sp, fakeSerializer, new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
		});

		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);
		await poisonObserved.Task.WaitAsync(TestTimeouts.Scale(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
		// Poll the condition this test asserts rather than sleeping toward it. A fixed window is both
		// slower than it needs to be and flaky under a loaded agent: the halt is recorded by the host
		// loop a moment after the poison is observed, and 250ms was a guess at how long that takes.
		_ = await WaitHelpers.WaitUntilAsync(
			() => healthState.HaltedSubscription is not null,
			TestTimeouts.Scale(TimeSpan.FromSeconds(30)),
			cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(false);
		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Asserted unconditionally, NOT via the poll's return value: a timed-out poll must fail on the
		// value the test is about, naming what was read, rather than on a bare "returned false".
		healthState.HaltedSubscription.ShouldBe(
			GlobalStreamProjectionOptions.DefaultProjectionName,
			customMessage: "the host must record its own halt, or the health check reads a field nobody writes");
	}

	[Fact]
	public async Task ContinuePolling_AfterProjectionApplyError()
	{
		// Arrange — apply delegate throws on first batch, succeeds on second
		var fakeQuery = A.Fake<IGlobalStreamQuery>();

		// The store is faked on POSITION, not on how many times it is read, and that is the whole
		// point of this arrangement.
		//
		// It used to ration events by call count -- the first two reads returned an event, everything
		// after returned empty -- which made the test depend on the host reading exactly twice. Any
		// third read, from a poll landing between operations on a loaded agent, spent the budget: the
		// retry then received an empty batch, the second apply never happened, and the test failed
		// having proved nothing about the host. That is what went red on CI while passing 20 times
		// locally.
		//
		// It was also modelling the wrong behaviour. On an apply fault the host deliberately does NOT
		// advance the checkpoint, so the next read returns THE SAME BATCH and the apply is retried --
		// at-least-once reprocessing, which is the property this test exists to check. Handing the
		// retry a different event instead tested "the host read again and got new data", which is not
		// the same claim and is not the one in the test name.
		//
		// Keying on the position models the real store: the batch is served until the host advances
		// past it, and then the stream is empty. The host reads as many or as few times as it likes.
		var pendingEvent = new StoredEvent(
			"e-1", "order-1", "Order", "OrderCreated", Array.Empty<byte>(), null, 1, DateTimeOffset.UnixEpoch)
		{
			GlobalPosition = 1,
		};

		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition position, int _, CancellationToken _) =>
				new ValueTask<IReadOnlyList<PositionedEvent>>((
					// EXCLUSIVE: served while the cursor has not yet DELIVERED position 1. Under <= the stub
					// re-serves the event after the host has processed it, and the host loops forever.
					position.Position < pendingEvent.GlobalPosition
						? new List<StoredEvent> { pendingEvent }
						: (IReadOnlyList<StoredEvent>)Array.Empty<StoredEvent>()).AtTheirPositions()));

		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => fakeSerializer.DeserializeEvent(A<byte[]>._, A<Type>._))
			.Returns(new TestOrderPlaced());

		var applyCallCount = 0;
		_registry.Register(new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (events, ctx, sp, ct) =>
			{
				var c = Interlocked.Increment(ref applyCallCount);
				if (c == 1)
				{
					throw new InvalidOperationException("Transient projection failure");
				}

				return Task.CompletedTask;
			}));

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();

		// No deadline on this token. It is handed to StartAsync, and a token that expires part-way
		// through the wait below can only ever add a second failure mode to a test that already has
		// its own bound. A genuine hang is caught by the harness's --blame-hang-timeout, with a dump
		// naming what is stuck rather than a stopwatch expiring.
		using var cts = new CancellationTokenSource();
		var host = CreateHost(sp, fakeSerializer, new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
		});

		// Act
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);

		// Wait GENEROUSLY, because the bound costs nothing when the test passes.
		//
		// WaitUntilAsync returns the moment the condition holds, so on a healthy run this returns in
		// milliseconds whether the bound is four seconds or forty. The bound is therefore a
		// failure-detection timeout, not a performance assertion, and sizing it tightly buys nothing
		// while making the test fail on a loaded agent.
		//
		// It failed on CI at the previous bound: one apply seen instead of two. The host's fault path
		// waits IdlePollingInterval -- 50ms here -- before re-reading, so the retry is milliseconds
		// away, and missing it for twelve seconds means the loop's continuation was never scheduled.
		// That is thread-pool starvation on a busy agent, not the behaviour under test.
		//
		// The RESULT IS NOW CHECKED, which it was not. A timed-out wait used to fall through to the
		// assertion below, so starvation was reported as "saw 1 apply" -- a statement about the host,
		// blamed on the host, when the test had simply stopped waiting. The two failures need
		// different fixes and must not read alike.
		var sawRetry = await WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref applyCallCount) >= 2,
			TestTimeouts.Scale(TimeSpan.FromSeconds(30)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);

		sawRetry.ShouldBeTrue(
			$"the retry never arrived within the wait; applyCallCount was {Volatile.Read(ref applyCallCount)}. "
			+ "The host re-reads IdlePollingInterval (50ms) after an apply fault, so on a healthy agent "
			+ "the second apply is milliseconds away. Waiting this long and seeing nothing means either "
			+ "the loop stopped after the fault -- the defect this test exists to catch -- or the agent "
			+ "never scheduled its continuation.");

		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert — the host retried the SAME batch after the fault and then advanced past it.
		// Exactly two: the apply that threw, and the retry that succeeded. A lower bound would also
		// pass if the host spun on the batch forever, which is the opposite of the behaviour claimed.
		applyCallCount.ShouldBe(
			2,
			$"expected one faulting apply and one successful retry of the same batch, saw {applyCallCount}. "
			+ "One means the host never reprocessed the unadvanced batch; more than two means it never "
			+ "advanced past it and is reprocessing indefinitely.");
	}

	[Fact]
	public async Task NotAdvanceCheckpointPastAFailedApply_ReprocessingTheSameBatch()
	{
		// Arrange — h9nlsf (Dijkstra D6), the SAFETY arm paired with the liveness arm
		// (ContinuePolling_AfterProjectionApplyError above): on a projection APPLY fault the host must
		// HALT-at-failure — it must NOT advance the checkpoint past the failed batch, so the SAME batch is
		// reprocessed (at-least-once; applies are idempotent) rather than silently skipped. The read model
		// can therefore never drift from the event log. The prior test only proves the host keeps polling;
		// this one proves it does not advance past the fault.
		var fakeQuery = A.Fake<IGlobalStreamQuery>();
		var readCount = 0;

		// Position-aware: return the SAME single event at global position 1 while the host's position has
		// NOT advanced past it. If the host ever (incorrectly) advanced past position 1, it would ask from a
		// higher position and get an empty batch — so a continuously re-served e1 is direct evidence the
		// checkpoint was never advanced past the failed apply.
		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition pos, int batchSize, CancellationToken ct) =>
			{
				Interlocked.Increment(ref readCount);
				return new ValueTask<IReadOnlyList<PositionedEvent>>((
					pos.Position < 1
						? new List<StoredEvent>
						{
							new("e1", "order-1", "Order", "OrderCreated", Array.Empty<byte>(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
						}
						: (IReadOnlyList<StoredEvent>)Array.Empty<StoredEvent>()).AtTheirPositions());
			});

		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => fakeSerializer.DeserializeEvent(A<byte[]>._, A<Type>._))
			.Returns(new TestOrderPlaced());

		// Permanent apply fault — every apply throws, so the batch can never succeed and must be reprocessed.
		var applyCount = 0;
		_registry.Register(new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (events, ctx, sp, ct) =>
			{
				Interlocked.Increment(ref applyCount);
				throw new InvalidOperationException("Permanent projection failure");
			}));

		_services.AddSingleton(fakeQuery);
		var sp = _services.BuildServiceProvider();

		// Bounds are SCALED for CI, and then widened again because scaling alone was not enough. The host
		// re-applies within milliseconds locally (this test runs in ~0.3s, 3 for 3), but on a loaded runner
		// it has now twice exceeded its window: first an unscaled 4s, and then the SCALED 4s window, which
		// expired after a single apply at ~13s. Both times it reported applyCount == 1 as though the host
		// had advanced past a failed batch -- the failure looks exactly like the data-loss defect this test
		// exists to catch, which is the worst kind of flake because it accuses the very invariant it guards.
		//
		// So the window is generous rather than tight, which costs nothing when the host is healthy (it
		// returns in a third of a second) and costs a false accusation when it is not. The two bounds are
		// COUPLED and must stay ordered: the host runs under the token below, so a wait longer than the
		// token is inert -- the host would be cancelled before it could satisfy it.
		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		var host = CreateHost(sp, fakeSerializer, new GlobalStreamProjectionOptions
		{ SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),
			CheckpointInterval = 1, // would persist a checkpoint after a SINGLE event IF the host advanced past it
		});

		// Act — run until the same failing event has been reprocessed at least twice, then stop.
		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);
		await WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref applyCount) >= 2,
			TestTimeouts.Scale(TimeSpan.FromSeconds(20)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert (SAFETY) — the checkpoint was NEVER advanced past the failed batch:
		//   (1) the SAME event was re-read and re-applied (reprocess, not skip), and
		//   (2) no checkpoint position was ever persisted (CheckpointInterval=1 would have persisted one
		//       immediately had the host advanced past the fault).
		applyCount.ShouldBeGreaterThanOrEqualTo(2);
		var persisted = await _checkpointStore.EnumerateCheckpointsAsync(CancellationToken.None).ConfigureAwait(false);
		persisted.ShouldBeEmpty();
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task HaltOnContentionWithoutCallingItAFault(bool contention)
	{
		using var meterFactory = new OwnedMeterFactory();
		using var listener = new MeterListener();
		var measurements = new ConcurrentQueue<(string Name, long Value, KeyValuePair<string, object?>[] Tags)>();
		listener.InstrumentPublished = (instrument, owner) =>
		{
			if (meterFactory.Owns(instrument.Meter)) { owner.EnableMeasurementEvents(instrument); }
		};
		listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
			measurements.Enqueue((instrument.Name, value, tags.ToArray())));
		listener.Start();
		var logger = new ProjectionHostLogger();
		_ = _services.AddSingleton(new ProjectionObservability(meterFactory));

		// ONE THEORY, TWO ARMS, because the property under test is a DISTINCTION and a single arm cannot
		// express one. Both arms drive the identical fixture and differ only in the exception the apply
		// throws. What must be IDENTICAL between them is the halt: the checkpoint is not advanced and the
		// batch is redelivered, whether the write was refused by a competing writer or by a real fault.
		// What must DIFFER is everything an operator reads.
		//
		// The false arm is the non-vacuity control and it is not optional. "Health was not marked" passes
		// trivially against a host that never marks health at all -- a regression that would make the
		// true arm green while destroying the signal for genuine faults. The control proves the health
		// write still happens, so the true arm's silence means the type was classified rather than the
		// mechanism being dead.
		var healthState = new ProjectionHealthState();
		var fakeQuery = A.Fake<IGlobalStreamQuery>();

		// Re-serve the same event while the cursor has not passed it, so a continuously re-applied e1 is
		// direct evidence the checkpoint was never advanced past the refusal.
		A.CallTo(() => fakeQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition pos, int batchSize, CancellationToken ct) =>
				new ValueTask<IReadOnlyList<PositionedEvent>>((
					pos.Position < 1
						? new List<StoredEvent>
						{
							new("e1", "order-1", "Order", "OrderCreated", Array.Empty<byte>(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
						}
						: (IReadOnlyList<StoredEvent>)Array.Empty<StoredEvent>()).AtTheirPositions()));

		var fakeSerializer = A.Fake<IEventSerializer>();
		A.CallTo(() => fakeSerializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => fakeSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(new TestOrderPlaced());

		var applyCount = 0;
		_registry.Register(new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (events, ctx, sp, ct) =>
			{
				_ = Interlocked.Increment(ref applyCount);
				throw contention
					? new ProjectionContentionException(
						"The projection store refused to advance projection 'order-1' to position 1.")
					: new InvalidOperationException("Permanent projection failure");
			}));

		_ = _services.AddSingleton(fakeQuery);
		_ = _services.AddSingleton(healthState);
		using var sp = _services.BuildServiceProvider();

		using var cts = new CancellationTokenSource(TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		using var host = CreateHost(sp, fakeSerializer, new GlobalStreamProjectionOptions
		{
			SubscriptionScope = "unit-test",
			IdlePollingInterval = TimeSpan.FromMilliseconds(50),

			// Would persist a checkpoint after a SINGLE event IF the host advanced past the refusal.
			CheckpointInterval = 1,
		}, logger);

		await ((BackgroundService)host).StartAsync(cts.Token).ConfigureAwait(false);
		await WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref applyCount) >= 2,
			TestTimeouts.Scale(TimeSpan.FromSeconds(20)),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
		await ((BackgroundService)host).StopAsync(CancellationToken.None).ConfigureAwait(false);

		// SAFETY, asserted in BOTH arms -- contention must halt exactly as hard as a fault. If this ever
		// diverges, contention has become a silent skip, which is the data-loss shape the typed exception
		// must never introduce.
		applyCount.ShouldBeGreaterThanOrEqualTo(2);
		var persisted = await _checkpointStore.EnumerateCheckpointsAsync(CancellationToken.None).ConfigureAwait(false);
		persisted.ShouldBeEmpty();

		// CLASSIFICATION -- the half that regressed a consumer's health signal. A supported multi-host
		// deployment contends routinely, and reporting that as an unhealthy projection makes the only
		// instrument an operator alerts on permanently wrong.
		if (contention)
		{
			healthState.LastInlineError.ShouldBeNull(
				"contention is a designed, self-healing outcome and must not mark the projection unhealthy");
			healthState.LastErrorProjectionType.ShouldBeNull();
			measurements.ShouldContain(entry => entry.Name == "excalibur.projection.contention.count" && entry.Value > 0);
			measurements.ShouldNotContain(entry => entry.Name == "excalibur.projection.error.count");
			logger.Entries.ShouldContain(entry => entry.EventId == 113209 && entry.Level == LogLevel.Warning && entry.Exception == null);
			logger.Entries.ShouldNotContain(entry => entry.Level == LogLevel.Error);
		}
		else
		{
			healthState.LastInlineError.ShouldNotBeNull(
				"a genuine apply fault must still reach projection health -- if this arm ever goes green, "
				+ "the contention arm above proves nothing");
			healthState.LastErrorProjectionType.ShouldBe(nameof(OrderSummary));
			measurements.ShouldContain(entry => entry.Name == "excalibur.projection.error.count" && entry.Value > 0);
			measurements.ShouldNotContain(entry => entry.Name == "excalibur.projection.contention.count");
			logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Error && entry.Exception is InvalidOperationException);
			logger.Entries.ShouldNotContain(entry => entry.EventId == 113209);
		}
		measurements.ShouldAllBe(entry => entry.Tags.Any(tag =>
			tag.Key == "projection.type" && Equals(tag.Value, nameof(OrderSummary))));
	}

	[Fact]
	public void ImplementIHostedService()
	{
		var host = CreateHost();
		host.ShouldBeAssignableTo<IHostedService>();
		host.ShouldBeAssignableTo<BackgroundService>();
	}


    [Fact]
    public async Task PersistAnExplicitZeroCheckpointForAnEmptyStream()
    {
        var query = A.Fake<IGlobalStreamQuery>();
        A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
            .Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));
        _services.AddSingleton(query);
        _registry.Register(CreateAsyncRegistration());
        using var provider = _services.BuildServiceProvider();
        using var host = CreateHost(provider);
        var result = await host.ProcessPendingAsync(CancellationToken.None);
        result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
        result.Attestation.ShouldNotBeNull();
        var roster = await _checkpointStore.ReadSubscriptionAsync("AsyncProjectionProcessingHost", CancellationToken.None);
        roster.Members.Single().Position.ShouldBe(0);
    }

    [Fact]
    public async Task NeverAttestZeroWhenCheckpointInitializationFails()
    {
        var query = A.Fake<IGlobalStreamQuery>();
        A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
            .Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));
        _services.AddSingleton(query);
        _registry.Register(CreateAsyncRegistration());
        var checkpoints = A.Fake<ISubscriptionCheckpointStore>();
        A.CallTo(() => checkpoints.BindSubscriptionAsync(A<string>._, A<IReadOnlyList<SubscriptionMember>>._, A<CancellationToken>._))
            .ReturnsLazily((string name, IReadOnlyList<SubscriptionMember> members, CancellationToken token) => _checkpointStore.BindSubscriptionAsync(name, members, token));
        A.CallTo(() => checkpoints.ReadSubscriptionAsync(A<string>._, A<CancellationToken>._))
            .ReturnsLazily((string name, CancellationToken token) => _checkpointStore.ReadSubscriptionAsync(name, token));
        A.CallTo(() => checkpoints.AdvanceCheckpointAsync(A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
            .ThrowsAsync(new InvalidOperationException("checkpoint unavailable"));
        using var provider = _services.BuildServiceProvider();
        using var host = new AsyncProjectionProcessingHost(_registry, A.Fake<IEventSerializer>(), checkpoints,
            Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }), provider,
            NullLogger<AsyncProjectionProcessingHost>.Instance);
        var result = await host.ProcessPendingAsync(CancellationToken.None);
        result.Outcome.ShouldBe(ProjectionProcessingOutcome.Halted);
        result.HaltReason.ShouldBe(ProjectionHaltReason.CheckpointWriteFailed);
        result.Attestation.ShouldBeNull();
    }

	// --- Helpers ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitializeRequiredSiblingOnEmptyStreamDespiteAnotherMembersFailure(bool contested)
    {
        var query = A.Fake<IGlobalStreamQuery>();
        A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
            .Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));
        _services.AddSingleton(query);
        _registry.Register(CreateAsyncRegistration());
        _registry.Register(new ProjectionRegistration(typeof(InventoryView), ProjectionMode.Async,
            new MultiStreamProjection<InventoryView>(), inlineApply: (_, _, _, _) => Task.CompletedTask));
        var checkpoints = A.Fake<ISubscriptionCheckpointStore>();
        A.CallTo(() => checkpoints.BindSubscriptionAsync(A<string>._, A<IReadOnlyList<SubscriptionMember>>._, A<CancellationToken>._))
            .ReturnsLazily((string name, IReadOnlyList<SubscriptionMember> members, CancellationToken token) => _checkpointStore.BindSubscriptionAsync(name, members, token));
        A.CallTo(() => checkpoints.ReadSubscriptionAsync(A<string>._, A<CancellationToken>._))
            .ReturnsLazily((string name, CancellationToken token) => _checkpointStore.ReadSubscriptionAsync(name, token));
        A.CallTo(() => checkpoints.AdvanceCheckpointAsync(A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
            .ReturnsLazily((string name, string key, Guid binding, long? expected, long next, CancellationToken token) =>
            {
                if (key == SubscriptionKeys.ProjectionKey(typeof(OrderSummary)))
                {
                    return contested ? Task.FromResult(CheckpointAdvanceOutcome.Superseded)
                        : Task.FromException<CheckpointAdvanceOutcome>(new InvalidOperationException("checkpoint unavailable"));
                }
                return _checkpointStore.AdvanceCheckpointAsync(name, key, binding, expected, next, token);
            });
        using var provider = _services.BuildServiceProvider();
        using var host = new AsyncProjectionProcessingHost(_registry, A.Fake<IEventSerializer>(), checkpoints,
            Options.Create(new GlobalStreamProjectionOptions { SubscriptionScope = "unit-test" }), provider,
            NullLogger<AsyncProjectionProcessingHost>.Instance);

        (await host.ProcessPendingAsync(CancellationToken.None)).Outcome.ShouldNotBe(ProjectionProcessingOutcome.CaughtUp);
        var result = await host.ProcessThroughAsync(0, [typeof(InventoryView)], CancellationToken.None);

        result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
        result.Attestation.ShouldNotBeNull();
        var roster = await _checkpointStore.ReadSubscriptionAsync("AsyncProjectionProcessingHost", CancellationToken.None);
        roster.Members.Single(m => m.ProjectionKey == SubscriptionKeys.ProjectionKey(typeof(InventoryView))).Position.ShouldBe(0);
        roster.Members.Single(m => m.ProjectionKey == SubscriptionKeys.ProjectionKey(typeof(OrderSummary))).Position.ShouldBeNull();
    }

	/// <summary>
	/// LIVENESS: an unreachable projection DESTINATION must not stop the host from starting.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Measured in a real production deployment: a misconfigured Elasticsearch URL in appsettings made the
	/// WHOLE WEB APPLICATION fail to start. The destination probe faulted inside
	/// <c>IHostedService.StartAsync</c>, the exception propagated through the generic host, and every
	/// endpoint died -- including the write path and every route that never touches a projection. The URL
	/// in that incident pointed at something that was not Elasticsearch at all, so the client faulted while
	/// PARSING, which is why &quot;can it connect&quot; is the wrong question to guard on.
	/// </para>
	/// <para>
	/// The startup bind is deliberately strict, and that is correct for the checks around this one -- no
	/// probe registered, writes not positioned, scope not derivable -- because those are composition errors
	/// that no amount of waiting fixes. The destination probe is different in kind: it opens a connection to
	/// someone else&apos;s cluster. Optional and cross-cutting infrastructure fails OPEN here, as it does
	/// throughout this framework and as the BCL&apos;s own caching abstractions do.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task StartWhenTheProjectionDestinationIsUnreachable()
	{
		var health = new ProjectionHealthState();
		_ = _services.AddSingleton(health);
		_ = _services.AddSingleton<IGlobalStreamQuery>(A.Fake<IGlobalStreamQuery>());
		_ = _services.AddSingleton<IPositionedProjectionProbe>(new ThrowingDestinationProbe());

		var sp = _services.BuildServiceProvider();
		_registry.Register(CreateAsyncRegistration());

		using var host = CreateHost(sp);

		await Should.NotThrowAsync(
			() => host.StartAsync(CancellationToken.None),
			"an unreachable projection destination must not prevent the application from starting. Before "
			+ "this, a wrong URL in appsettings took down every endpoint in the web application, including "
			+ "the ones that never read a projection.");

		await host.StopAsync(CancellationToken.None);

		_ = health.HaltedSubscription.ShouldNotBeNull(
			"and it must not be silent either. Degrading is only acceptable because the host records itself "
			+ "UNHEALTHY, which the projection health check surfaces -- an operator sees a degraded endpoint "
			+ "rather than a process that will not boot, and nothing about the read model is quietly assumed "
			+ "to be working.");
	}

	/// <summary>A probe whose destination cannot be reached, as a wrong URL or a down cluster presents.</summary>
	private sealed class ThrowingDestinationProbe : IPositionedProjectionProbe
	{
		public Type ProjectionType => typeof(OrderSummary);

		public string ProjectionTypeName => nameof(OrderSummary);

		public bool IsPositioned(IServiceProvider services) => true;

		public Task EnsureVisibleAsync(IServiceProvider services, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		// This fake exists to exercise a DESTINATION fault, so it reports a barrier present and keeps the
		// visibility axis out of the arm. Answered explicitly rather than inherited from a default,
		// because a default would answer this question for every future implementor silently.
		public bool HasVisibilityBarrier(IServiceProvider services) => true;

		public string? GetDestinationIdentity(IServiceProvider services) => "unreachable-destination";

		// Not a connection refusal on purpose: the measured incident faulted while PARSING a response from
		// something that was not the expected store, so the guard must not key on a connectivity type.
		public ValueTask<string?> GetDestinationScopeAsync(
			IServiceProvider services, CancellationToken cancellationToken) =>
			throw new InvalidDataException("Expected JSON 'StartObject' token, but got 'Number'.");
	}

	private static ProjectionRegistration CreateAsyncRegistration()
	{
		return new ProjectionRegistration(
			typeof(OrderSummary),
			ProjectionMode.Async,
			new MultiStreamProjection<OrderSummary>(),
			inlineApply: (_, _, _, _) => Task.CompletedTask);
	}

    private Task<SubscriptionRoster> SeedDefinitionAsync()
    {
        var type = typeof(OrderSummary);
        var key = SubscriptionKeys.ProjectionKey(type);
        return _checkpointStore.BindSubscriptionAsync("AsyncProjectionProcessingHost",
            [new SubscriptionMember(key, SubscriptionKeys.DefinitionFingerprint("unit-test", "1",
                type.Assembly.GetName().Name!, key, string.Empty), string.Empty)], CancellationToken.None);
    }

	private sealed class OwnedMeterFactory : IMeterFactory
	{
		private readonly ConcurrentDictionary<Meter, byte> _meters = new();

		public Meter Create(MeterOptions options)
		{
			var meter = new Meter(options);
			_meters[meter] = 0;
			return meter;
		}

		public bool Owns(Meter meter) => _meters.ContainsKey(meter);

		public void Dispose()
		{
			foreach (var meter in _meters.Keys) { meter.Dispose(); }
		}
	}

	private sealed class ProjectionHostLogger : ILogger<AsyncProjectionProcessingHost>
	{
		public ConcurrentQueue<(LogLevel Level, int EventId, Exception? Exception)> Entries { get; } = new();

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, eventId.Id, exception));
	}

}
