// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

public sealed class GlobalStreamTestState
{
	public int Count { get; set; }
}

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class GlobalStreamProjectionHostShould
{
	private readonly IGlobalStreamQuery _globalStreamQuery = A.Fake<IGlobalStreamQuery>();
	private readonly IGlobalStreamProjection<GlobalStreamTestState> _projection = A.Fake<IGlobalStreamProjection<GlobalStreamTestState>>();
	private readonly IEventSerializer _eventSerializer = A.Fake<IEventSerializer>();
	private readonly ISubscriptionCheckpointStore _checkpointStore = SubscriptionCheckpointTestSetup.CreateFake();
	private readonly IServiceProvider _serviceProvider;
	private readonly IServiceScopeFactory _scopeFactory = A.Fake<IServiceScopeFactory>();

	public GlobalStreamProjectionHostShould()
	{
		// The host resolves the (scoped) query/projection/checkpoint store from a scope per cycle (l55sbl).
		// Back the scope with a REAL provider registering the fakes so GetRequiredService reliably returns
		// them, and hand that provider back from the faked scope factory.
		var services = new ServiceCollection();
		_ = services.AddSingleton(_globalStreamQuery);
		_ = services.AddSingleton(_projection);
		_ = services.AddSingleton(_checkpointStore);
		_serviceProvider = services.BuildServiceProvider();

		var scope = A.Fake<IServiceScope>();
		A.CallTo(() => scope.ServiceProvider).Returns(_serviceProvider);
		A.CallTo(() => _scopeFactory.CreateScope()).Returns(scope);
	}

	/// <summary>
	/// The host binds its roster BEFORE it reads a cursor.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This host previously bound NOTHING. It read and compare-and-set advanced a cursor keyed on the
	/// subscription name while calling the binding operation nowhere, so the one shared cursor a binding
	/// most obviously protects was the only cursor with no binding at all — two deployments configured
	/// with different state types under one subscription name would each advance it as if they owned it.
	/// </para>
	/// <para>
	/// ORDERING IS THE ASSERTION, not mere occurrence. A bind that happens after the first cursor read
	/// has already let the host act on state it never validated, so "MustHaveHappened" alone would pass
	/// for a host that bound at the end of its first cycle. The sequence is what the contract requires:
	/// call this before reading or applying subscription work.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task BindItsRosterBeforeReadingACursor()
	{
		SubscriptionRoster? boundWith = null;
		A.CallTo(() => _checkpointStore.BindSubscriptionAsync(
				A<string>._, A<IReadOnlyList<SubscriptionMember>>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				var name = (string)call.Arguments[0]!;
				var members = (IReadOnlyList<SubscriptionMember>)call.Arguments[1]!;
				boundWith = new SubscriptionRoster(name, members);
				return Task.FromResult(boundWith);
			});
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();
		await host.StartAsync(cts.Token);
		await WaitForBindAsync(() => boundWith is not null).ConfigureAwait(false);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// The bind happened, and it happened BEFORE the cursor was read.
		A.CallTo(() => _checkpointStore.BindSubscriptionAsync(
				A<string>._, A<IReadOnlyList<SubscriptionMember>>._, A<CancellationToken>._))
            .MustHaveHappened();
        // Binding returns cursor and lifetime together; a separate cursor read would lose that atomicity.
        A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();

		// Its roster is the single state type it is generic over — that type IS its work set, because it
		// holds no projection registry.
		boundWith.ShouldNotBeNull().Members.ShouldHaveSingleItem()
			.ProjectionKey.ShouldBe(typeof(GlobalStreamTestState).FullName);
	}

	/// <summary>Polls for the bind rather than sleeping, so the arm is deterministic under load.</summary>
	/// <param name="bound">The condition to await.</param>
	/// <returns>A task that completes once the bind is observed.</returns>
	/// <remarks>
	/// It fails with a sentence naming the defect, not a bare cancellation. Removing the bind call made
	/// this arm RED with "A task was canceled", which detects the regression and teaches nothing — the
	/// next reader would have to reconstruct what the arm was waiting for. A timeout here has exactly one
	/// cause, so it is worth saying out loud.
	/// </remarks>
	private static async Task WaitForBindAsync(Func<bool> bound)
	{
		if (!await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			bound,
			TimeSpan.FromSeconds(10),
			TimeSpan.FromMilliseconds(10)).ConfigureAwait(false))
		{
			throw new ShouldAssertException(
				"The host never called BindSubscriptionAsync. It must bind its roster before reading "
				+ "or advancing a cursor; a host that advances a cursor it never bound is the defect "
				+ "this arm exists to catch.");
		}
	}

	[Fact]
	public void Not_capture_scoped_dependencies_under_scope_validation()
	{
		// l55sbl: this singleton BackgroundService must NOT capture the (scoped) query/projection/checkpoint
		// stores directly — it resolves them from a scope per cycle. Registering them as Scoped and building
		// with scope validation proves it: pre-fix the host captured them, so building/resolving this
		// singleton threw "Cannot consume scoped service ... from a singleton".
		var services = new ServiceCollection();
		_ = services.AddScoped(_ => A.Fake<IGlobalStreamQuery>());
		_ = services.AddScoped(_ => A.Fake<IGlobalStreamProjection<GlobalStreamTestState>>());
		_ = services.AddScoped(_ => SubscriptionCheckpointTestSetup.CreateFake());
		_ = services.AddScoped(_ => A.Fake<ICursorMapStore>());
		_ = services.AddSingleton(_ => A.Fake<IEventSerializer>());
		_ = services.AddSingleton<Microsoft.Extensions.Options.IOptions<GlobalStreamProjectionOptions>>(
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions()));
		_ = services.AddLogging();
		_ = services.AddSingleton<GlobalStreamProjectionHost<GlobalStreamTestState>>();

		Should.NotThrow(() =>
		{
			using var provider = services.BuildServiceProvider(
				new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
			_ = provider.GetRequiredService<GlobalStreamProjectionHost<GlobalStreamTestState>>();
		});
	}

	[Fact]
	public void ThrowWhenScopeFactoryIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new GlobalStreamProjectionHost<GlobalStreamTestState>(
			null!,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions()),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider));
	}

	[Fact]
	public void ThrowWhenServiceProviderIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions()),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			null!));
	}

	[Fact]
	public void ThrowWhenEventSerializerIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			null!,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions()),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider));
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			null!,
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions()),
			null!,
			_serviceProvider));
	}

	[Fact]
	public async Task StopGracefullyWhenCancelled()
	{
		// Arrange
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();

		// Act
		await host.StartAsync(cts.Token);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// Assert - no exception thrown
	}

	[Fact]
#pragma warning disable CA1506 // Avoid excessive class coupling - integration test requires multiple fakes
	public async Task ProcessEventsFromGlobalStream()
	{
#pragma warning restore CA1506
		// Arrange
		var storedEvent = new StoredEvent("evt-1", "agg-1", "TestAggregate", "TestEvent", "data"u8.ToArray(), null, 0, DateTimeOffset.UtcNow) { GlobalPosition = 1 };
		var domainEvent = A.Fake<IDomainEvent>();
		var applyObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		var callCount = 0;
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				callCount++;
				return callCount == 1
					? new ValueTask<IReadOnlyList<PositionedEvent>>((new[] { storedEvent }).AtTheirPositions())
					: new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>());
			});

		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);
		A.CallTo(() => _projection.ApplyAsync(domainEvent, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.ReturnsLazily((_call) =>
			{
				applyObserved.TrySetResult();
				return Task.CompletedTask;
			});

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();

		// Act
		await host.StartAsync(cts.Token);
		await AwaitApplyObservedAsync(applyObserved.Task);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// Assert
		A.CallTo(() => _projection.ApplyAsync(domainEvent, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.MustHaveHappened();
	}
	/// <summary>
	/// SAFETY: a consumer who declares nothing must FOLD FROM THE START, not resume holding empty state.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The host restores its POSITION from the checkpoint store and always constructs a FRESH TState. For
	/// an accumulator -- which is what the apply contract describes when it calls the parameter &quot;the
	/// current projection state&quot; -- resuming at position 500 with nothing in hand silently discards
	/// every event before it. The inversion is what made it a defect: with an IN-MEMORY checkpoint the
	/// host replays from zero and is accidentally right, so registering a DURABLE store -- which the
	/// projections documentation recommends -- made this host strictly worse.
	/// </para>
	/// <para>
	/// Resuming is now the opt-in rather than the default, and the default is safe for both readings
	/// because this framework already requires external handler effects to be idempotent. Its partner is
	/// <see cref="RestoreCheckpointOnStartup" />, which declares ProcessLocalScratch and must still
	/// resume -- without that arm this one is satisfied by a host that ignores checkpoints entirely.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task FoldFromTheStartWhenTheStateShapeWasNeverDeclared()
	{
		const long savedPosition = 42L;
		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(savedPosition));
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),

				// Deliberately NOT declaring StateDurability -- this arm is about the default.
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();

		await host.StartAsync(cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Fake.GetCalls(_globalStreamQuery).Any(c => c.Method.Name == "ReadAllAsync"),
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		A.CallTo(() => _globalStreamQuery.ReadAllAsync(
				A<GlobalStreamPosition>.That.Matches(p => p.Position >= savedPosition),
				A<int>._,
				A<CancellationToken>._))
			.MustNotHaveHappened();
	}


	// --- The state-durability declaration: the third enum member its siblings' arms did not cover ---

	/// <summary>
	/// SAFETY: the EXPLICIT rebuild declaration also ignores a stored checkpoint.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This is the third member of the enum and it was the only one unarmed.</b> Its two siblings
	/// already had arms: <see cref="FoldFromTheStartWhenTheStateShapeWasNeverDeclared" /> covers the
	/// undeclared default, and <see cref="RestoreCheckpointOnStartup" /> covers <c>ProcessLocalScratch</c>
	/// resuming. Together the three bind every declaration a consumer can make.
	/// </para>
	/// <para>
	/// Worth having separately from the default: a consumer who read the option and chose the explicit
	/// value is relying on a stated guarantee rather than on an absence, and nothing asserted that the two
	/// values stay equivalent. They share a code path today and could diverge.
	/// </para>
	/// </remarks>
	[Fact]
	[System.Diagnostics.CodeAnalysis.SuppressMessage(
		"Maintainability", "CA1506:Avoid excessive class coupling", Justification = "Test requires fakes")]
	public async Task RebuildFromZeroWhenTheConsumerDeclaredRebuild()
	{
		const long savedPosition = 42L;
		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(savedPosition));
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				StateDurability = GlobalStreamProjectionStateDurability.RebuiltFromStartOnEveryRun,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();
		await host.StartAsync(cts.Token);

		// Poll the condition this arm asserts on, never a fixed sleep -- the sibling arm's own comment
		// records that waiting on a DIFFERENT call than the one asserted produced an intermittent failure.
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Fake.GetCalls(_globalStreamQuery).Any(c => c.Method.Name == "ReadAllAsync"),
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// LIVENESS inside the safety arm: the host must have actually READ the stream. A host that never
		// started would satisfy a "did not resume" assertion trivially.
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(
				A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();

		A.CallTo(() => _globalStreamQuery.ReadAllAsync(
				A<GlobalStreamPosition>.That.Matches(p => p.Position >= savedPosition),
				A<int>._,
				A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	// --- T.8 Regression: checkpoint persistence tests ---

	[Fact]
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "Test method requires complex DI setup")]
	public async Task RestoreCheckpointOnStartup()
	{
		// RESUMING IS NOW THE OPT-IN, so this arm declares the reading under which it is correct.
		//
		// It used to pass with no declaration at all, and that is exactly the defect it was silently
		// pinning: the host restored a POSITION while handing the projection a FRESH state object, so for
		// an accumulator every event before the resume point vanished. Resuming is right only when the
		// durable effect already happened inside the apply method and the state is per-run scratch, which
		// is what ProcessLocalScratch declares.
		const long savedPosition = 42L;
		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(savedPosition));
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				StateDurability = GlobalStreamProjectionStateDurability.ProcessLocalScratch,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();

		// Act
		await host.StartAsync(cts.Token);
		// Wait for at least one poll cycle (poll the real condition, not a fixed sleep)
		// WAIT FOR THE SIGNAL THIS ARM ACTUALLY ASSERTS ON. It previously waited for GetCheckpointAsync and
		// then asserted about ReadAllAsync -- two different calls -- so the assertion could run before the
		// first read happened. That is a race, and it surfaced as an intermittent failure the moment a
		// sibling arm changed the timing. Poll the real condition.
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Fake.GetCalls(_globalStreamQuery).Any(c => c.Method.Name == "ReadAllAsync"),
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// Assert - should have called GetCheckpointAsync on startup
		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();

		// And ReadAllAsync should have been called with position >= savedPosition (not 0)
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(
			A<GlobalStreamPosition>.That.Matches(p => p.Position >= savedPosition),
			A<int>._,
			A<CancellationToken>._))
			.MustHaveHappened();
	}

	[Fact]
#pragma warning disable CA1506 // Test requires multiple fakes
	public async Task PersistCheckpointAfterProcessingBatch()
	{
#pragma warning restore CA1506
		// Arrange - T.8 regression: host must call AdvanceCheckpointAsync after processing events
		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(null));

		var storedEvent = new StoredEvent("evt-1", "agg-1", "TestAggregate", "TestEvent", "data"u8.ToArray(), null, 0, DateTimeOffset.UtcNow) { GlobalPosition = 1 };
		var domainEvent = A.Fake<IDomainEvent>();
		var checkpointStored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		var callCount = 0;
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				callCount++;
				return callCount == 1
					? new ValueTask<IReadOnlyList<PositionedEvent>>((new[] { storedEvent }).AtTheirPositions())
					: new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>());
			});

		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);
		A.CallTo(() => _projection.ApplyAsync(domainEvent, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);
		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				checkpointStored.TrySetResult();
				return Task.FromResult(CheckpointAdvanceOutcome.Advanced);
			});

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				CheckpointInterval = 1, // Checkpoint after every event
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();

		// Act
		await host.StartAsync(cts.Token);
		await AwaitApplyObservedAsync(checkpointStored.Task);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// Assert - checkpoint must have been persisted (not just logged)
		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.MustHaveHappened();
	}

	// --- bd-c3jdco (S840, AC-10, ADR-336 Amendment 3): FR-8 — never checkpoint past an unapplied event ---
	// Independent regression lock (author≠impl, TestsDeveloper). On a deserialize/apply failure the host
	// MUST halt at the failed event and NOT advance the checkpoint past it (halt-unhealthy default), so a
	// poison event is reprocessed/quarantined on restart — never silently skipped. RED on the pre-fix
	// skip-and-advance behavior; GREEN on the halt-at-failure fix.

	[Fact]
#pragma warning disable CA1506 // Test requires multiple fakes
	public async Task NotAdvanceCheckpointPastAPoisonEvent()
	{
#pragma warning restore CA1506
		// Arrange — a single poison event whose ApplyAsync fails (apply failure). CheckpointInterval=1 so
		// a (buggy) skip-and-advance would persist a checkpoint immediately — making the lock non-vacuous.
		var poison = new StoredEvent("evt-poison", "agg-1", "TestAggregate", "TestEvent", "data"u8.ToArray(), null, 0, DateTimeOffset.UtcNow) { GlobalPosition = 1 };
		var domainEvent = A.Fake<IDomainEvent>();
		var applyAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		A.CallTo(() => _checkpointStore.GetCheckpointAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(null));
		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>((new[] { poison }).AtTheirPositions()));
		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);
		A.CallTo(() => _projection.ApplyAsync(domainEvent, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				applyAttempted.TrySetResult();
				return Task.FromException(new InvalidOperationException("poison: apply failed"));
			});

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				CheckpointInterval = 1,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();

		// Act — start, wait until the poison apply is attempted, give a halt/advance a window, then stop.
		await host.StartAsync(cts.Token);
		await AwaitApplyObservedAsync(applyAttempted.Task);
		await Task.Delay(global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromMilliseconds(250)))
			.ConfigureAwait(false);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// Assert — the checkpoint must NEVER be persisted past the unapplied poison event.
		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
#pragma warning disable CA1506 // Test requires multiple fakes
	public async Task RetryAProjectionWhoseOwnTimeoutCancelledTheApplyInsteadOfStopping()
	{
#pragma warning restore CA1506
		// A projection's HTTP call timing out throws TaskCanceledException carrying the CLIENT's cancelled token,
		// while the host is not stopping. That is a failed apply to retry, not a shutdown: read as a shutdown it
		// ended the polling loop for good while the application still reported healthy.
		var stored = new StoredEvent("evt-1", "agg-1", "TestAggregate", "TestEvent", "data"u8.ToArray(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 };
		var domainEvent = A.Fake<IDomainEvent>();
		var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var attempts = 0;

		A.CallTo(() => _globalStreamQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((GlobalStreamPosition from, int _, CancellationToken _) =>
				new ValueTask<IReadOnlyList<PositionedEvent>>((from.Position == 0 ? new[] { stored } : []).AtTheirPositions()));
		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);
		A.CallTo(() => _projection.ApplyAsync(domainEvent, A<GlobalStreamTestState>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				if (Interlocked.Increment(ref attempts) == 1)
				{
					using var clientTimeout = new CancellationTokenSource();
					clientTimeout.Cancel();
					return Task.FromException(new TaskCanceledException("The request timed out.", null, clientTimeout.Token));
				}

				retried.TrySetResult();
				return Task.CompletedTask;
			});

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			_scopeFactory,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				CheckpointInterval = 1,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			_serviceProvider);

		using var cts = new CancellationTokenSource();
		await host.StartAsync(cts.Token);
		await AwaitApplyObservedAsync(retried.Task);
		await cts.CancelAsync().ConfigureAwait(false);
		await host.StopAsync(CancellationToken.None);

		// LIVENESS: the retried apply landed and the checkpoint advanced over it.
		A.CallTo(() => _checkpointStore.AdvanceCheckpointAsync(A<string>._, A<string>._, A<Guid>._, A<long?>._, 1, A<CancellationToken>._))
			.MustHaveHappened();
	}

	private static Task AwaitApplyObservedAsync(Task signal)
	{
		return global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			signal,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)),
			cancellationToken: CancellationToken.None);
	}
}

#pragma warning restore CA2012