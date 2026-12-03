// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Implementation;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using System.Diagnostics.Metrics;

#pragma warning disable CA1506 // Excessive class coupling -- test methods create repository with many DI parameters by design

using IEventStore = Excalibur.EventSourcing.IEventStore;
using AppendResult = Excalibur.EventSourcing.AppendResult;

namespace Excalibur.EventSourcing.Tests.Snapshots;

/// <summary>
/// A.6 (y94bgd): Integration tests verifying auto-snapshot triggers from SaveAsync.
/// Tests: snapshot created on threshold, best-effort (failure doesn't fail save),
/// no-op when disabled, per-aggregate named options.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Pattern", "EventSourcing")]
public sealed class AutoSnapshotIntegrationShould
{
    private static readonly AsyncLocal<object?> MetricTestScope = new();

    [Theory]
    [InlineData("evaluated")]
    [InlineData("created")]
    [InlineData("failed")]
    public async Task IsolateMetricListenerFailuresFromSnapshotWork(string failingInstrument)
    {
        var marker = new object();
        var previousScope = MetricTestScope.Value;
        MetricTestScope.Value = marker;
        using var listener = new MeterListener();
        var observations = new Dictionary<string, int>(StringComparer.Ordinal);
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == "Excalibur.EventSourcing.AutoSnapshot")
            {
                target.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
        {
            if (!ReferenceEquals(MetricTestScope.Value, marker)) { return; }
            observations[instrument.Name] = observations.GetValueOrDefault(instrument.Name) + 1;
            if (instrument.Name == "excalibur.eventsourcing.auto_snapshot." + failingInstrument)
            {
                throw new InvalidOperationException("metric listener fault");
            }
        });
        try
        {
            listener.Start();
            var snapshotManager = A.Fake<ISnapshotManager>();
            var snapshot = A.Fake<ISnapshot>();
            A.CallTo(() => snapshotManager.CreateSnapshotAsync(A<SnapshotTestAggregate>._, A<CancellationToken>._))
                .Returns(snapshot);
            var policyCalls = 0;
            var originalFailure = new InvalidOperationException("policy fault");
            var options = CreateOptions(o => o.CustomPolicy = _ =>
            {
                policyCalls++;
                if (failingInstrument == "failed") { throw originalFailure; }
                return true;
            });
            var logger = new SnapshotLogger(false);
            var eventStore = CreateFakeEventStore("metric-aggregate");
            var repo = new EventSourcedRepository<SnapshotTestAggregate>(
                eventStore, CreateFakeSerializer(), id => new SnapshotTestAggregate(id),
                Options.Create(new EventSourcedRepositoryOptions()), snapshotManager: snapshotManager,
                autoSnapshotOptions: options, logger: logger, tenantContext: TestTenantContext.SingleTenantDefault);
            var aggregate = new SnapshotTestAggregate("metric-aggregate");
            aggregate.SetValue(1);
            aggregate.SetValue(2);

            var result = await repo.SaveAsync(aggregate, CancellationToken.None);

            observations.GetValueOrDefault("excalibur.eventsourcing.auto_snapshot." + failingInstrument).ShouldBe(1);
            policyCalls.ShouldBe(1);
            result.CommittedVersion.ShouldBe(2);
            result.SessionToken.ShouldBe(1);
            aggregate.GetUncommittedEvents().ShouldBeEmpty();
            A.CallTo(() => eventStore.AppendAsync(A<string>._, A<string>._,
                A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
            if (failingInstrument == "failed")
            {
                logger.Calls.ShouldBe(1);
                logger.LastException.ShouldBeSameAs(originalFailure);
                A.CallTo(() => snapshotManager.SaveSnapshotAsync(A<string>._, A<ISnapshot>._, A<CancellationToken>._))
                    .MustNotHaveHappened();
            }
            else
            {
                logger.Calls.ShouldBe(0);
                observations.GetValueOrDefault("excalibur.eventsourcing.auto_snapshot.failed").ShouldBe(0);
                A.CallTo(() => snapshotManager.CreateSnapshotAsync(A<SnapshotTestAggregate>._, A<CancellationToken>._))
                    .MustHaveHappenedOnceExactly();
                A.CallTo(() => snapshotManager.SaveSnapshotAsync("metric-aggregate", snapshot, A<CancellationToken>._))
                    .MustHaveHappenedOnceExactly();
            }
        }
        finally
        {
            listener.Dispose();
            MetricTestScope.Value = previousScope;
        }
    }
	#region Test Aggregate

	[MessageName("SnapshotTestAggregate")]
	internal sealed class SnapshotTestAggregate : AggregateRoot
	{
		public SnapshotTestAggregate() { }
		public SnapshotTestAggregate(string id) : base(id) { }

		public int Value { get; private set; }

		public void SetValue(int value)
		{
			RaiseEvent(new ValueSetEvent
			{
				AggregateId = Id,
				Version = Version,
				Value = value
			});
		}

		// Reaching a version beyond int.MaxValue by appending events is not feasible in a test, so the
		// arms covering that boundary stamp it directly.
		public void ForceVersion(long version) => Version = version;

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			if (@event is ValueSetEvent e)
			{
				Value = e.Value;
				return true;
			}

			return false;
		}
	}

	[MessageName("Test.ValueSetEvent")]
	internal sealed class ValueSetEvent : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();
		public string AggregateId { get; init; } = string.Empty;
		public long Version { get; init; }
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata { get; init; }
		public int Value { get; init; }
	}

	#endregion

	#region Helpers

	private static IEventStore CreateFakeEventStore(string aggregateId, params IDomainEvent[] existingEvents)
	{
		var store = A.Fake<IEventStore>();

		_ = A.CallTo(() => store.AppendAsync(
			A<string>._, A<string>._, A<IReadOnlyList<EventData>>._, A<long>._, A<CancellationToken>._))
			.Returns(AppendResult.CreateSuccess(existingEvents.Length + 1, 1, 1));

		return store;
	}

	private static IEventSerializer CreateFakeSerializer()
	{
		var serializer = A.Fake<IEventSerializer>();
		_ = A.CallTo(() => serializer.ResolveType(A<string>._))
			.Returns(typeof(ValueSetEvent));
		return serializer;
	}

	private static IOptionsMonitor<AutoSnapshotOptions> CreateOptions(Action<AutoSnapshotOptions> configure)
	{
		var options = new AutoSnapshotOptions();
		configure(options);
		var monitor = A.Fake<IOptionsMonitor<AutoSnapshotOptions>>();
		_ = A.CallTo(() => monitor.Get(A<string>._)).Returns(options);
		_ = A.CallTo(() => monitor.CurrentValue).Returns(options);
		return monitor;
	}

	#endregion

	[Fact]
	public async Task TriggerSnapshotWhenEventCountThresholdMet()
	{
		// Arrange
		var snapshotManager = A.Fake<ISnapshotManager>();
		var fakeSnapshot = A.Fake<ISnapshot>();
		_ = A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.Returns(fakeSnapshot);

		var options = CreateOptions(o => o.EventCountThreshold = 3);
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.SetValue(2);
		aggregate.SetValue(3);

		// Act
		await repo.SaveAsync(aggregate, CancellationToken.None);

		// Assert -- snapshot was created
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => snapshotManager.SaveSnapshotAsync(
			"agg-1", fakeSnapshot, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task NotTriggerSnapshotWhenBelowThreshold()
	{
		// Arrange
		var snapshotManager = A.Fake<ISnapshotManager>();
		var options = CreateOptions(o => o.EventCountThreshold = 100);
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.SetValue(2);

		// Act
		await repo.SaveAsync(aggregate, CancellationToken.None);

		// Assert -- no snapshot created
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task NotFailSaveWhenSnapshotFails()
	{
		// Arrange -- best-effort: snapshot failure must NOT fail the save
		var snapshotManager = A.Fake<ISnapshotManager>();
		_ = A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.Throws(new InvalidOperationException("Snapshot store unavailable"));

		var options = CreateOptions(o => o.EventCountThreshold = 1);
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(42);
		aggregate.SetValue(43);

		// Act -- should NOT throw despite snapshot failure
		await repo.SaveAsync(aggregate, CancellationToken.None);

		// Assert -- events were still appended to event store
		A.CallTo(() => eventStore.AppendAsync(
			A<string>._, A<string>._, A<IReadOnlyList<EventData>>._, A<long>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task NotFailSaveWhenTheSnapshotPhaseIsCancelledAfterTheCommit()
	{
		// The arm above proves an InvalidOperationException cannot fail the save. It could not catch the
		// case that shipped, because the catch it exercises used to EXCLUDE OperationCanceledException --
		// so a caller who cancelled while the snapshot was in flight had its durable save reported as a
		// failure. The exception type is the whole difference between the two arms.
		var snapshotManager = A.Fake<ISnapshotManager>();

		using var caller = new CancellationTokenSource();

		// Commits and THEN cancels: at the instant the caller gives up, the events are already durable, so
		// nothing cancellation does here can undo them.
		var eventStore = A.Fake<IEventStore>();
		_ = A.CallTo(() => eventStore.AppendAsync(
				A<string>._, A<string>._, A<IReadOnlyList<EventData>>._, A<long>._, A<CancellationToken>._))
			.Invokes(() => caller.Cancel())
			.Returns(AppendResult.CreateSuccess(2, 1, 2));

		// Honours the token it is handed, as a real snapshot manager does.
		_ = A.CallTo(() => snapshotManager.CreateSnapshotAsync(
				A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.Invokes((SnapshotTestAggregate _, CancellationToken token) => token.ThrowIfCancellationRequested())
			.Returns(A.Fake<ISnapshot>());

		var options = CreateOptions(o => o.EventCountThreshold = 1);

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(42);
		aggregate.SetValue(43);

		// SAFETY -- the durable save is not reported as failed.
		var result = await repo.SaveAsync(aggregate, caller.Token);
		result.CommittedVersion.ShouldBe(aggregate.Version);

		// LIVENESS -- and the snapshot was actually attempted, so a repository that skipped the phase
		// whenever the caller had cancelled would not pass on the assertion above alone.
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();

		caller.IsCancellationRequested.ShouldBeTrue("this arm is vacuous unless the caller really cancelled");
	}

	[Fact]
	public async Task NotEvaluateWhenNoThresholdsConfigured()
	{
		// Arrange -- all thresholds null = zero overhead path
		var snapshotManager = A.Fake<ISnapshotManager>();
		var options = CreateOptions(_ => { }); // all null
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.SetValue(2);

		// Act
		await repo.SaveAsync(aggregate, CancellationToken.None);

		// Assert -- snapshot manager never called
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task NotEvaluateWhenSnapshotManagerIsNull()
	{
		// Arrange -- no snapshot manager = auto-snapshot disabled
		var options = CreateOptions(o => o.EventCountThreshold = 1);
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: null,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.SetValue(2);

		// Act -- should complete without error
		await repo.SaveAsync(aggregate, CancellationToken.None);

		// Assert -- events still appended
		A.CallTo(() => eventStore.AppendAsync(
			A<string>._, A<string>._, A<IReadOnlyList<EventData>>._, A<long>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task TriggerSnapshotWithCustomPolicy()
	{
		// Arrange
		var snapshotManager = A.Fake<ISnapshotManager>();
		var fakeSnapshot = A.Fake<ISnapshot>();
		_ = A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.Returns(fakeSnapshot);

		var options = CreateOptions(o =>
			o.CustomPolicy = ctx => ctx.EventsSinceSnapshot >= 2);
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.SetValue(2);

		// Act
		await repo.SaveAsync(aggregate, CancellationToken.None);

		// Assert
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task PreserveCommittedResultWhenEventCountExceedsAnInt()
	{
		// Snapshot decisions must support the same version range as the committed stream.
		var snapshotManager = A.Fake<ISnapshotManager>();
		_ = A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.Returns(A.Fake<ISnapshot>());

		long observedCount = 0;
		var options = CreateOptions(o => o.CustomPolicy = context =>
		{
			observedCount = context.EventsSinceSnapshot;
			return true;
		});
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.ForceVersion((long)int.MaxValue + 8);

		var result = await repo.SaveAsync(aggregate, CancellationToken.None);
		result.CommittedVersion.ShouldBe((long)int.MaxValue + 9);
		result.SessionToken.ShouldBe(1);
		observedCount.ShouldBe(result.CommittedVersion);
		aggregate.GetUncommittedEvents().ShouldBeEmpty();
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData("options")]
	[InlineData("policy")]
	[InlineData("strategy")]
	[InlineData("diagnostics")]
	[InlineData("strategy-diagnostics")]
	public async Task PreserveCommittedResultWhenSnapshotEvaluationThrows(string failure)
	{
		var snapshotManager = A.Fake<ISnapshotManager>();
		var options = CreateOptions(o => o.CustomPolicy = _ =>
			throw new InvalidOperationException("Snapshot policy failed"));
		var strategy = A.Fake<ISnapshotStrategy>();
		var logger = new SnapshotLogger(failure is "diagnostics" or "strategy-diagnostics");
		var useStrategy = failure is "strategy" or "strategy-diagnostics";
		if (failure == "options")
		{
			A.CallTo(() => options.Get(A<string>._))
				.Throws(new InvalidOperationException("Snapshot options failed"));
		}
		if (useStrategy)
		{
			A.CallTo(() => strategy.ShouldCreateSnapshot(A<IAggregateRoot>._))
				.Throws(new InvalidOperationException("Snapshot strategy failed"));
		}

		var eventStore = CreateFakeEventStore("agg-1");
		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore, CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id), Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			snapshotStrategy: useStrategy ? strategy : null,
			autoSnapshotOptions: useStrategy ? null : options,
			logger: logger, tenantContext: TestTenantContext.SingleTenantDefault);
		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);
		aggregate.SetValue(2);

		var result = await repo.SaveAsync(aggregate, CancellationToken.None);
		result.CommittedVersion.ShouldBe(2);
		result.SessionToken.ShouldBe(1);
		logger.Calls.ShouldBe(1);
		A.CallTo(() => eventStore.AppendAsync(A<string>._, A<string>._,
			A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		aggregate.GetUncommittedEvents().ShouldBeEmpty();
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	private sealed class SnapshotLogger(bool fail) : ILogger<EventSourcedRepository<SnapshotTestAggregate, string>>
	{
		public int Calls { get; private set; }
		public Exception? LastException { get; private set; }
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			Calls++;
			LastException = exception;
			if (fail) { throw new InvalidOperationException("Snapshot diagnostic sink failed"); }
		}
	}

	[Fact]
	public async Task StillEvaluateWhenTheEventCountSinceTheLastSnapshotIsTheLargestItCanHold()
	{
		// LIVENESS, and the boundary the arm above must not swallow: a count that fits in an int is still
		// evaluated normally. Without this, a narrowing that rejected everything would pass that arm.
		var snapshotManager = A.Fake<ISnapshotManager>();
		var fakeSnapshot = A.Fake<ISnapshot>();
		_ = A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.Returns(fakeSnapshot);

		var options = CreateOptions(o => o.EventCountThreshold = 1);
		var eventStore = CreateFakeEventStore("agg-1");

		var repo = new EventSourcedRepository<SnapshotTestAggregate>(
			eventStore,
			CreateFakeSerializer(),
			id => new SnapshotTestAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()),
			snapshotManager: snapshotManager,
			autoSnapshotOptions: options, tenantContext: TestTenantContext.SingleTenantDefault);

		var aggregate = new SnapshotTestAggregate("agg-1");
		aggregate.SetValue(1);

		// One event commits on save, so the post-save version is exactly int.MaxValue.
		aggregate.ForceVersion(int.MaxValue - 1);

		await repo.SaveAsync(aggregate, CancellationToken.None);

		aggregate.Version.ShouldBe(int.MaxValue);
		A.CallTo(() => snapshotManager.CreateSnapshotAsync(
			A<SnapshotTestAggregate>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}
}
