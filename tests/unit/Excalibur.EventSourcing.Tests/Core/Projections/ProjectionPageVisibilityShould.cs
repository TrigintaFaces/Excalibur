// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;
using Excalibur.EventSourcing.Tests.Projections;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>Exercises the production registration and probe path, rather than a private host hook.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionPageVisibilityShould
{
	[Fact]
	public async Task FinishSearchVisibilityBeforeAcknowledgingThePage()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var barrier = A.Fake<IProjectionVisibilityBarrier>();
		A.CallTo(() => barrier.EnsureVisibleAsync(A<CancellationToken>._)).ReturnsLazily(async (CancellationToken token) =>
		{
			entered.TrySetResult();
			await release.Task.WaitAsync(token).ConfigureAwait(false);
		});
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var provider = Build(new Stream(), held, barrier, checkpoints);
		var host = Driver(provider);
		var processing = host.ProcessPendingAsync(safety.Token);
		await entered.Task.WaitAsync(safety.Token).ConfigureAwait(false);
		try
		{
			(await held.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false)).ShouldNotBeNull().EventCount.ShouldBe(1);
			(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBeNull(
				"folded state is not a searchable acknowledgment while its visibility barrier is blocked");
			processing.IsCompleted.ShouldBeFalse();
		}
		finally
		{
			release.TrySetResult();
		}
		(await processing.WaitAsync(safety.Token).ConfigureAwait(false)).Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBe(1);
	}

	[Fact]
	public async Task RunTheVisibilityBarrierEvenWhenTheProjectionAlreadyContainsTheEvent()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var held = new InMemoryProjectionStore<OrderSummary>();
		await held.UpsertAtPositionAsync("order-1", new OrderSummary { EventCount = 7 }, null, 1, safety.Token)
			.ConfigureAwait(false);
		var barrier = A.Fake<IProjectionVisibilityBarrier>();
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		await using var provider = Build(new Stream(), held, barrier, checkpoints);
		var result = await Driver(provider).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		(await held.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false)).ShouldNotBeNull().EventCount.ShouldBe(7,
			"the delegate must really skip the already-folded event rather than repeat a write with its own refresh");
		A.CallTo(() => barrier.EnsureVisibleAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBe(1);
	}

	[Fact]
	public async Task HaltWithoutAcknowledgingWhenSearchVisibilityFails()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var held = new InMemoryProjectionStore<OrderSummary>();
		var barrier = A.Fake<IProjectionVisibilityBarrier>();
		A.CallTo(() => barrier.EnsureVisibleAsync(A<CancellationToken>._)).ThrowsAsync(new InvalidOperationException("refresh refused"));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		await using var provider = Build(new Stream(), held, barrier, checkpoints);
		var result = await Driver(provider).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		result.Outcome.ShouldBe(ProjectionProcessingOutcome.Halted);
		(await held.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false)).ShouldNotBeNull().EventCount.ShouldBe(1);
		(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBeNull();
		A.CallTo(() => barrier.EnsureVisibleAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task FailStartAsyncOnAnIncompatibleDefinitionBeforeStartingTheBackgroundTask()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		await using var first = Build(new Stream(), new InMemoryProjectionStore<OrderSummary>(),
			A.Fake<IProjectionVisibilityBarrier>(), checkpoints);
		await Driver(first).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		var otherQuery = new Stream();
		await using var second = Build(otherQuery, new InMemoryProjectionStore<OrderSummary>(),
			A.Fake<IProjectionVisibilityBarrier>(), checkpoints, revision: "2");
		var incompatible = Driver(second);
		try
		{
			await Should.ThrowAsync<InvalidOperationException>(() => incompatible.StartAsync(safety.Token));
			incompatible.ExecuteTask.ShouldBeNull(".NET 10 startup validation must precede base.StartAsync");
			otherQuery.Reads.ShouldBe(0);
			(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBe(1);
		}
		finally
		{
			await incompatible.StopAsync(safety.Token).ConfigureAwait(false);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseAnAsyncRegistrationWithoutAnApplyDelegateBeforeScanning(bool startWorker)
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var query = new Stream();
		var barrier = A.Fake<IProjectionVisibilityBarrier>();
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		await using var provider = Build(query, new InMemoryProjectionStore<OrderSummary>(), barrier, checkpoints);
		var host = Driver(provider);
		provider.GetRequiredService<IProjectionRegistry>().Register(new ProjectionRegistration(typeof(OrderSummary),
			ProjectionMode.Async, new MultiStreamProjection<OrderSummary>(), inlineApply: null));
		try
		{
			if (startWorker)
				await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync(safety.Token));
			else
				await Should.ThrowAsync<InvalidOperationException>(() => host.ProcessPendingAsync(safety.Token));
			query.Reads.ShouldBe(0);
			A.CallTo(() => barrier.EnsureVisibleAsync(A<CancellationToken>._)).MustNotHaveHappened();
			(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBeNull();
		}
		finally
		{
			await host.StopAsync(safety.Token).ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task StopAtTheCapturedHeadEvenWhenEveryScanCanDiscoverAnotherEvent()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var query = new Stream(growing: true);
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var provider = Build(query, held, A.Fake<IProjectionVisibilityBarrier>(), checkpoints);
		var result = await Driver(provider).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		result.EventsApplied.ShouldBe(1);
		query.Reads.ShouldBe(1, "a perpetually growing source must not turn one request into a lifetime drain");
		(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBe(1);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseAChangedConfiguredDestinationBeforeScanningOrEffects(bool startWorker)
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		await using var original = Build(new Stream(), new InMemoryProjectionStore<OrderSummary>(),
			A.Fake<IProjectionVisibilityBarrier>(), checkpoints, destination: "elasticsearch/people-employees");
		await Driver(original).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		var otherQuery = new Stream();
		var otherHeld = new InMemoryProjectionStore<OrderSummary>();
		var otherBarrier = A.Fake<IProjectionVisibilityBarrier>();
		// Only the configured destination changes. Source/scope, revision, projection type and
		// subscription name are identical, reproducing a bounded-context prefix or index override drift.
		await using var changed = Build(otherQuery, otherHeld, otherBarrier, checkpoints,
			destination: "elasticsearch/payroll-employees");
		var host = Driver(changed);
		try
		{
			if (startWorker)
				await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync(safety.Token));
			else
				await Should.ThrowAsync<InvalidOperationException>(() => host.ProcessPendingAsync(safety.Token));
			otherQuery.Reads.ShouldBe(0);
			(await otherHeld.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false)).ShouldBeNull();
			A.CallTo(() => otherBarrier.EnsureVisibleAsync(A<CancellationToken>._)).MustNotHaveHappened();
			(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBe(1);
			if (startWorker) host.ExecuteTask.ShouldBeNull();
		}
		finally
		{
			await host.StopAsync(safety.Token).ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task AllowCooperationWhenTheConfiguredDestinationMatches()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var original = Build(new Stream(), held,
			A.Fake<IProjectionVisibilityBarrier>(), checkpoints, destination: "elasticsearch/people-employees");
		await Driver(original).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		await using var matching = Build(new Stream(), held,
			A.Fake<IProjectionVisibilityBarrier>(), checkpoints, destination: "elasticsearch/people-employees");
		var result = await Driver(matching).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		(await held.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false)).ShouldNotBeNull().EventCount.ShouldBe(1);
		(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBe(1);
	}

	[Fact]
	public async Task RefuseDestinationDriftBetweenBindingAndTheActualApplyScope()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var held = new InMemoryProjectionStore<OrderSummary>();
		var barrier = A.Fake<IProjectionVisibilityBarrier>();
		var query = new Stream();
		var resolvedTargets = new List<string>();
		await using var provider = Build(query, held, barrier, checkpoints, destinationForScope: resolution =>
		{
			var identity = resolution == 1 ? "elasticsearch/people-employees" : "elasticsearch/payroll-employees";
			resolvedTargets.Add(identity);
			return identity;
		});
		// Binding probes scope A. The same registered scoped-store factory resolves a changed
		// configured target in apply scope B, reproducing an options reload between those scopes.
		var result = await Driver(provider).ProcessPendingAsync(safety.Token).ConfigureAwait(false);
		result.Outcome.ShouldBe(ProjectionProcessingOutcome.Halted);
		resolvedTargets.Take(2).ShouldBe(["elasticsearch/people-employees", "elasticsearch/payroll-employees"]);
		query.Reads.ShouldBe(1, "an actual event page must reach dispatch, rather than passing through an idle path");
		(await held.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false)).ShouldBeNull(
			"the actual apply scope's destination must be checked before invoking its fold delegate");
		(await checkpoints.GetCheckpointAsync("visibility-host", AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token).ConfigureAwait(false)).ShouldBeNull();
		A.CallTo(() => barrier.EnsureVisibleAsync(A<CancellationToken>._)).MustNotHaveHappened();
	}

	/// <summary>
	/// The REFUSE side of the guard: a declared visibility requirement against a store presenting no
	/// barrier must not acknowledge the page.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the state no arm in this file could previously construct, and the one in which the
	/// fail-open and fail-closed implementations differ. The defect it detects is silent by
	/// construction: the fold commits, the checkpoint advances, and a reader is told a position is
	/// applied while the writes below it are not observable. Nothing downstream reports the difference,
	/// which is what puts it in the silent class rather than merely the wrong-answer class.
	/// </para>
	/// <para>
	/// Mutation that reddens this arm: in <c>PositionedProjectionProbe.EnsureVisibleAsync</c>, make the
	/// absent-barrier branch return <c>Task.CompletedTask</c> unconditionally instead of consulting the
	/// requirement. The checkpoint then advances to 1 and the outcome is <c>CaughtUp</c>. Verified by
	/// planting it, not by reasoning about it.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task NotAcknowledgeThePageWhenVisibilityIsRequiredAndTheStorePresentsNoBarrier()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var provider = Build(new Stream(), held, barrier: null, checkpoints, requireVisibility: true);

		var result = await Driver(provider).ProcessPendingAsync(safety.Token).ConfigureAwait(false);

		result.Outcome.ShouldNotBe(ProjectionProcessingOutcome.CaughtUp,
			"a page whose visibility could not be established must not report a clean sweep");
		(await checkpoints.GetCheckpointAsync("visibility-host",
			AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token)
			.ConfigureAwait(false))
			.ShouldBeNull("the checkpoint must not advance over folds no reader can observe");
	}

	/// <summary>
	/// The ADMIT side of the same guard: an undeclared requirement against a store presenting no barrier
	/// proceeds exactly as before.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Without this arm a blanket refusal passes its sibling above and is indistinguishable from the
	/// correct fix, while refusing every relational, document and in-memory host in the product. The
	/// over-guard side of a guard is routinely protected by nothing, so it gets its own arm: an
	/// immediately consistent store has no refresh window to wait for, and proceeding is the complete
	/// and correct answer rather than a tolerated degradation.
	/// </para>
	/// <para>
	/// This is also the liveness half. A refusal that fired here would fault the page, halt, be
	/// redelivered and fault again — loud, unbounded, and never progressing — which is the honest
	/// reason the unconditional completed task was there in the first place.
	/// </para>
	/// <para>
	/// Mutation that reddens this arm: make the same absent-barrier branch throw unconditionally. The
	/// checkpoint then stays null and the outcome is no longer <c>CaughtUp</c>. Verified by planting it.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task AcknowledgeThePageWhenNoBarrierResolvesAndNoneWasRequired()
	{
		using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var provider = Build(new Stream(), held, barrier: null, checkpoints);

		var result = await Driver(provider).ProcessPendingAsync(safety.Token).ConfigureAwait(false);

		result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		(await held.GetByIdAsync("order-1", safety.Token).ConfigureAwait(false))
			.ShouldNotBeNull().EventCount.ShouldBe(1);
		(await checkpoints.GetCheckpointAsync("visibility-host",
			AsyncProjectionProcessingHost.ProjectionKeyFor(typeof(OrderSummary)), safety.Token)
			.ConfigureAwait(false))
			.ShouldBe(1, "an immediately consistent store has no window to wait for");
	}

	/// <summary>
	/// The composition-time quantifier: a declared requirement is refused at startup, naming the
	/// projection, rather than one page at a time.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the second of the two checks and it covers a population the per-call check cannot: every
	/// REGISTERED projection, before any page is acknowledged. The per-call check covers the one this
	/// cannot — a store that resolves its capabilities per call, where a tenant onboarded after startup
	/// routes to a shard this check never saw. Neither subsumes the other, which is why both exist.
	/// </para>
	/// <para>
	/// Without this arm the startup half is an unexercised branch, and an unexercised refusal is
	/// indistinguishable from one that cannot fire.
	/// </para>
	/// <para>
	/// Mutation that reddens this arm: drop the <c>visibilityRequired</c> conjunct from the loop in
	/// <c>PositionedProjectionWriteValidator.Validate</c> so nothing is collected, or delete the
	/// <c>unobservable.Count > 0</c> throw. Verified by planting it.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task RefuseAtStartupWhenVisibilityIsRequiredAndAProjectionHasNoBarrier()
	{
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var provider = Build(new Stream(), held, barrier: null,
			new InMemorySubscriptionCheckpointStore(), requireVisibility: true);

		var validators = provider.GetServices<IStartupPrerequisiteValidator>()
			.Where(static candidate => candidate is PositionedProjectionWriteValidator)
			.ToList();
		validators.ShouldNotBeEmpty("the requirement must register a startup validator, or the "
			+ "composition-time quantifier is unenforced");

		var failure = Should.Throw<InvalidOperationException>(() => validators[0].Validate());

		failure.Message.ShouldContain(nameof(OrderSummary),
			customMessage: "the refusal must name which projection, not merely that one failed");
		failure.Message.ShouldContain("read-visibility barrier");
	}

	/// <summary>
	/// The admit side of the startup check: a host that requires POSITIONED writes but declares no
	/// visibility requirement starts cleanly against a store with no barrier.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The arrangement is what makes this non-trivial, and it is the half that is easy to get wrong.
	/// The validator must be REGISTERED — via the positioned-write requirement — while the visibility
	/// requirement is absent. Only then is the <c>visibilityRequired</c> conjunct load-bearing. An
	/// earlier version of this arm registered neither, so no validator existed, the loop body never
	/// executed, and it passed against every implementation including the one it was written to refuse.
	/// It is asserted non-empty below for that reason.
	/// </para>
	/// <para>
	/// Mutation that reddens this arm: drop the <c>visibilityRequired</c> conjunct from the loop in
	/// <c>PositionedProjectionWriteValidator.Validate</c>. Every host that registers the positioned-write
	/// guard would then refuse to start against an immediately consistent store — the product-breaking
	/// reading. Verified by planting it: it reddens this arm and nothing else.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task StartCleanlyWhenPositionedIsRequiredButVisibilityIsNot()
	{
		var held = new InMemoryProjectionStore<OrderSummary>();
		await using var provider = Build(new Stream(), held, barrier: null,
			new InMemorySubscriptionCheckpointStore(), requirePositioned: true);

		var validators = provider.GetServices<IStartupPrerequisiteValidator>()
			.Where(static candidate => candidate is PositionedProjectionWriteValidator)
			.ToList();
		validators.ShouldNotBeEmpty("the validator must be REGISTERED for this arm to assert anything; "
			+ "with none registered the loop below is empty and passes against any implementation");

		foreach (var validator in validators)
		{
			validator.Validate();
		}
	}

	// Resolve the HOST, not a cast of the pull interface. IProjectionProcessor is deliberately a
	// composite over every registered mode now, so casting it to one mode's host asserts the wiring
	// shape rather than anything these arms are about. The host is registered in its own right.
	private static AsyncProjectionProcessingHost Driver(IServiceProvider provider) =>
		provider.GetRequiredService<AsyncProjectionProcessingHost>();

	private static ServiceProvider Build(Stream query, InMemoryProjectionStore<OrderSummary> held,
		IProjectionVisibilityBarrier? barrier, ISubscriptionCheckpointStore checkpoints, string revision = "1",
		string destination = "test-default", Func<int, string>? destinationForScope = null,
		bool requireVisibility = false, bool requirePositioned = false)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		if (destinationForScope is null)
		{
			services.AddSingleton<IProjectionStore<OrderSummary>>(new CapabilitySurface(held, barrier, destination));
		}
		else
		{
			var resolutions = 0;
			services.AddScoped<IProjectionStore<OrderSummary>>(_ =>
				new CapabilitySurface(held, barrier, destinationForScope(Interlocked.Increment(ref resolutions))));
		}
		services.AddExcalibur(configuration => configuration.AddEventSourcing(es =>
		{
			es.UseInMemory();
			es.AddProjection<OrderSummary>(projection => projection.Async().When<TestOrderPlaced>((state, _) => state.EventCount++));
			es.AddProjectionProcessor(options =>
			{
				options.ProjectionName = "visibility-host";
				options.SubscriptionScope = "unit-source-and-destination";
				options.SubscriptionRevision = revision;
				options.BatchSize = 1;
				options.IdlePollingInterval = TimeSpan.FromHours(1);
			});
			if (requireVisibility)
			{
				_ = es.RequireProjectionVisibilityBarrier();
			}
			// Registers the SAME validator without the visibility requirement. Load-bearing for the
			// startup admit arm: without this the validator is not registered at all, the arm's loop
			// body never executes, and it passes against any implementation whatsoever.
			if (requirePositioned)
			{
				_ = es.RequirePositionedProjectionWrites();
			}
		}));
		var serializer = A.Fake<IEventSerializer>();
		A.CallTo(() => serializer.ResolveType(A<string>._)).Returns(typeof(TestOrderPlaced));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(new TestOrderPlaced());
		services.AddSingleton(serializer);
		services.AddSingleton<IGlobalStreamQuery>(query);
		services.AddSingleton(checkpoints);
		return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
	}

	// Handwritten instead of a proxy over the internal shared DTO: the capability seam is the
	// behavior under test, while projection state and its CAS are provided by the real store.
	// The barrier is NULLABLE on purpose, and that one character is what makes two of these arms
	// possible at all. While it was non-nullable and returned unconditionally, the state in which NO
	// barrier resolves was not constructible here -- so every arm in this file passed against the
	// fail-open code and against the fail-closed code alike, which is the only state that tells them
	// apart. A fixture that cannot reach the discriminating state proves nothing about it, however
	// many arms are green.
	private sealed class CapabilitySurface(InMemoryProjectionStore<OrderSummary> held,
		IProjectionVisibilityBarrier? barrier, string destination) : IProjectionStore<OrderSummary>
	{
		public object? GetService(Type serviceType) =>
            serviceType == typeof(IProjectionTenantBoundary) ? ProjectionTenantBoundary.EstateWide :
			serviceType == typeof(IPositionedProjectionStore<OrderSummary>) ? held
			: serviceType == typeof(IProjectionVisibilityBarrier) ? barrier
			: serviceType == typeof(IProjectionDestinationIdentity) ? new DestinationIdentity(destination)
			: serviceType.IsInstanceOfType(this) ? this : null;
		public Task<OrderSummary?> GetByIdAsync(string id, CancellationToken cancellationToken) =>
			held.GetByIdAsync(id, cancellationToken);
		public Task UpsertAsync(string id, OrderSummary projection, CancellationToken cancellationToken) =>
			held.UpsertAsync(id, projection, cancellationToken);
		public Task DeleteAsync(string id, CancellationToken cancellationToken) => held.DeleteAsync(id, cancellationToken);
		public Task<IReadOnlyList<OrderSummary>> QueryAsync(IDictionary<string, object>? filters,
			QueryOptions? options, CancellationToken cancellationToken) => held.QueryAsync(filters, options, cancellationToken);
		public Task<long> CountAsync(IDictionary<string, object>? filters, CancellationToken cancellationToken) =>
			held.CountAsync(filters, cancellationToken);
	}

	private sealed class DestinationIdentity(string identity) : IProjectionDestinationIdentity
	{
		public string Identity { get; } = identity;
	}

	private sealed class Stream(bool growing = false) : IGlobalStreamQuery
	{
		internal int Reads { get; private set; }
		public ValueTask<long> GetHeadPositionAsync(CancellationToken cancellationToken) =>
			ValueTask.FromResult(growing ? Reads + 1L : 1L);
		public ValueTask<IReadOnlyList<PositionedEvent>> ReadAllAsync(GlobalStreamPosition position, int maxCount,
			CancellationToken cancellationToken)
		{
			Reads++;
			var next = position.Position + 1;
			return ValueTask.FromResult<IReadOnlyList<PositionedEvent>>(growing || position.Position == 0
				? [new StoredEvent($"event-{next}", "order-1", "Order", "TestOrderPlaced", [1], null, next,
					DateTimeOffset.UnixEpoch) { GlobalPosition = next }.AtItsPosition()]
				: []);
		}
		public ValueTask<IReadOnlyList<PositionedEvent>> ReadByEventTypeAsync(string eventType, GlobalStreamPosition position,
			int maxCount, CancellationToken cancellationToken) => ReadAllAsync(position, maxCount, cancellationToken);
	}
}
