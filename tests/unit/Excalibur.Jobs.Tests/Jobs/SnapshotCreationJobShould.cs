// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.Jobs.Jobs;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Jobs.Tests.Jobs;

/// <summary>
/// Unit tests for <see cref="SnapshotCreationJob{TAggregate, TKey}"/>.
/// Verifies constructor guards, execute flow, missing dependency handling, and cancellation.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Jobs")]
public sealed class SnapshotCreationJobShould
{
	private readonly IServiceScopeFactory _fakeScopeFactory;
	private readonly IServiceScope _fakeScope;
	private readonly IServiceProvider _fakeScopeProvider;
	private readonly IEventSourcedRepository<StubAggregate, Guid> _fakeRepository;
	private readonly ISnapshotManager _fakeSnapshotManager;
	private readonly StubSnapshotCreationJob _sut;

	public SnapshotCreationJobShould()
	{
		_fakeScopeFactory = A.Fake<IServiceScopeFactory>();
		_fakeScope = A.Fake<IServiceScope>();
		_fakeScopeProvider = A.Fake<IServiceProvider>();
		_fakeRepository = A.Fake<IEventSourcedRepository<StubAggregate, Guid>>();
		_fakeSnapshotManager = A.Fake<ISnapshotManager>();

		A.CallTo(() => _fakeScopeFactory.CreateScope()).Returns(_fakeScope);
		A.CallTo(() => _fakeScope.ServiceProvider).Returns(_fakeScopeProvider);
		A.CallTo(() => _fakeScopeProvider.GetService(typeof(IEventSourcedRepository<StubAggregate, Guid>)))
			.Returns(_fakeRepository);
		A.CallTo(() => _fakeScopeProvider.GetService(typeof(ISnapshotManager)))
			.Returns(_fakeSnapshotManager);

		_sut = new StubSnapshotCreationJob(_fakeScopeFactory, NullLogger<StubSnapshotCreationJob>.Instance);
	}

	// --- Constructor null guards ---

	[Fact]
	public void ThrowWhenScopeFactoryIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new StubSnapshotCreationJob(null!, NullLogger<StubSnapshotCreationJob>.Instance));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new StubSnapshotCreationJob(_fakeScopeFactory, null!));
	}

	// --- ExecuteAsync ---

	[Fact]
	public async Task ExecuteSuccessfully_WhenAggregatesExist()
	{
		// Arrange
		var id1 = Guid.NewGuid();
		var id2 = Guid.NewGuid();
		_sut.AggregateIdsToReturn = [id1, id2];

		var aggregate1 = new StubAggregate(id1);
		var aggregate2 = new StubAggregate(id2);
		var fakeSnapshot = A.Fake<ISnapshot>();

		A.CallTo(() => _fakeRepository.GetByIdAsync(id1, A<CancellationToken>._))
			.Returns(aggregate1);
		A.CallTo(() => _fakeRepository.GetByIdAsync(id2, A<CancellationToken>._))
			.Returns(aggregate2);
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(A<StubAggregate>._, A<CancellationToken>._))
			.Returns(fakeSnapshot);

		// Act
		await _sut.ExecuteAsync(CancellationToken.None);

		// Assert
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(A<StubAggregate>._, A<CancellationToken>._))
			.MustHaveHappened(2, Times.Exactly);
		A.CallTo(() => _fakeSnapshotManager.SaveSnapshotAsync(A<string>._, fakeSnapshot, A<CancellationToken>._))
			.MustHaveHappened(2, Times.Exactly);
	}

	/// <summary>
	/// LIVENESS: one aggregate failing must not abandon the rest of the batch.
	/// </summary>
	/// <remarks>
	/// A snapshot is derived state with no independent value, so skipping one costs a slower load for
	/// that aggregate until the next run retries it. Aborting the batch costs every aggregate AFTER the
	/// failing one, and because there is no resume marker the next run starts from the beginning and
	/// fails in the same place -- a job that reports failure on every run and makes no progress. The
	/// failing aggregate is deliberately FIRST here: with the pre-fix single catch around the whole
	/// loop, nothing after it was ever attempted.
	/// </remarks>
	[Fact]
	public async Task ContinueTheBatchWhenOneAggregateFails()
	{
		// Arrange
		var failing = Guid.NewGuid();
		var healthy = Guid.NewGuid();
		_sut.AggregateIdsToReturn = [failing, healthy];

		var fakeSnapshot = A.Fake<ISnapshot>();

		A.CallTo(() => _fakeRepository.GetByIdAsync(failing, A<CancellationToken>._))
			.Throws(new InvalidOperationException("transient store failure"));
		A.CallTo(() => _fakeRepository.GetByIdAsync(healthy, A<CancellationToken>._))
			.Returns(new StubAggregate(healthy));
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(A<StubAggregate>._, A<CancellationToken>._))
			.Returns(fakeSnapshot);

		// Act -- the job itself must NOT throw; a per-aggregate fault is not a job fault.
		await _sut.ExecuteAsync(CancellationToken.None);

		// Assert: the aggregate after the failure was still snapshotted.
		A.CallTo(() => _fakeSnapshotManager.SaveSnapshotAsync(A<string>._, fakeSnapshot, A<CancellationToken>._))
			.MustHaveHappened(1, Times.Exactly);
	}

	/// <summary>
	/// An erased stream gets no snapshot and is not a failure, and the job writes NOTHING about it: the refusal
	/// names no aggregate on purpose, and a log line carrying this job's own identifier would record which
	/// subject was erased on every run. RED input: counting it as an aggregate failure, which logs the id.
	/// </summary>
	[Fact]
	public async Task SkipAnErasedStreamWithoutLoggingItsIdentifier()
	{
		var erased = Guid.NewGuid();
		var healthy = Guid.NewGuid();
		var logger = new RecordingLogger();
		var sut = new StubSnapshotCreationJob(_fakeScopeFactory, logger) { AggregateIdsToReturn = [erased, healthy] };
		var fakeSnapshot = A.Fake<ISnapshot>();
		A.CallTo(() => _fakeRepository.GetByIdAsync(erased, A<CancellationToken>._)).Throws(new ErasedStreamException());
		A.CallTo(() => _fakeRepository.GetByIdAsync(healthy, A<CancellationToken>._)).Returns(new StubAggregate(healthy));
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(A<StubAggregate>._, A<CancellationToken>._)).Returns(fakeSnapshot);

		await sut.ExecuteAsync(CancellationToken.None);

		A.CallTo(() => _fakeSnapshotManager.SaveSnapshotAsync(A<string>._, fakeSnapshot, A<CancellationToken>._))
			.MustHaveHappened(1, Times.Exactly);
		logger.Lines.ShouldNotBeEmpty("the job logs its start and completion, so an empty log would prove nothing");
		logger.Lines.ShouldAllBe(line => !line.Contains(erased.ToString(), StringComparison.OrdinalIgnoreCase));
	}

	private sealed class RecordingLogger : ILogger
	{
		internal List<string> Lines { get; } = [];
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Lines.Add(formatter(state, exception) + " " + exception);
	}

	/// <summary>
	/// SAFETY: cancellation is NOT an aggregate failure and must not be absorbed by the per-item guard.
	/// Without this arm, a guard written as a bare catch-all would pass the liveness arm above while
	/// silently converting "the caller asked us to stop" into "we carried on".
	/// </summary>
	[Fact]
	public async Task PropagateCancellationRatherThanTreatingItAsAnAggregateFailure()
	{
		// Arrange
		var id = Guid.NewGuid();
		_sut.AggregateIdsToReturn = [id];

		using var cts = new CancellationTokenSource();
		A.CallTo(() => _fakeRepository.GetByIdAsync(id, A<CancellationToken>._))
			.Throws(new OperationCanceledException(cts.Token));

		// Act / Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(
			async () => await _sut.ExecuteAsync(cts.Token).ConfigureAwait(true)).ConfigureAwait(true);

		A.CallTo(() => _fakeSnapshotManager.SaveSnapshotAsync(A<string>._, A<ISnapshot>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task SkipNullAggregates()
	{
		// Arrange
		var id1 = Guid.NewGuid();
		_sut.AggregateIdsToReturn = [id1];

		A.CallTo(() => _fakeRepository.GetByIdAsync(id1, A<CancellationToken>._))
			.Returns((StubAggregate?)null);

		// Act
		await _sut.ExecuteAsync(CancellationToken.None);

		// Assert
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(A<StubAggregate>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task ReturnEarly_WhenRepositoryIsNull()
	{
		// Arrange
		A.CallTo(() => _fakeScopeProvider.GetService(typeof(IEventSourcedRepository<StubAggregate, Guid>)))
			.Returns(null);

		// Act -- should not throw
		await Should.NotThrowAsync(() => _sut.ExecuteAsync(CancellationToken.None));

		// Assert
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(A<StubAggregate>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task ReturnEarly_WhenSnapshotManagerIsNull()
	{
		// Arrange
		A.CallTo(() => _fakeScopeProvider.GetService(typeof(ISnapshotManager)))
			.Returns(null);

		// Act -- should not throw
		await Should.NotThrowAsync(() => _sut.ExecuteAsync(CancellationToken.None));
	}

	[Fact]
	public async Task RethrowOperationCanceledException()
	{
		// Arrange
		var id1 = Guid.NewGuid();
		_sut.AggregateIdsToReturn = [id1];

		var aggregate = new StubAggregate(id1);
		A.CallTo(() => _fakeRepository.GetByIdAsync(id1, A<CancellationToken>._))
			.Returns(aggregate);

		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		await Should.ThrowAsync<OperationCanceledException>(() =>
			_sut.ExecuteAsync(cts.Token));
	}

	/// <summary>
	/// FLIPPED TO THE NEW CONTRACT. This arm previously asserted that a snapshot failure for a single
	/// aggregate aborts the whole job and rethrows -- it encoded the defect as the requirement, which is
	/// the clearest evidence the defect was real rather than cosmetic.
	/// </summary>
	/// <remarks>
	/// A per-aggregate fault is now isolated: the job continues, records the failure, and completes.
	/// The assertion is STRENGTHENED rather than relaxed -- it does not merely stop expecting a throw,
	/// it asserts the surviving aggregate WAS snapshotted, which is the property the isolation exists to
	/// deliver. Job-level faults (an unavailable id source, a missing dependency) still propagate; they
	/// are covered by the arms above.
	/// </remarks>
	[Fact]
	public async Task IsolateASnapshotFailureToItsOwnAggregateAndCompleteTheJob()
	{
		// Arrange
		var failing = Guid.NewGuid();
		var healthy = Guid.NewGuid();
		_sut.AggregateIdsToReturn = [failing, healthy];

		var fakeSnapshot = A.Fake<ISnapshot>();
		A.CallTo(() => _fakeRepository.GetByIdAsync(A<Guid>._, A<CancellationToken>._))
			.ReturnsLazily((Guid id, CancellationToken _) => new StubAggregate(id));

		// The snapshot step fails for the first aggregate only.
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(
				A<StubAggregate>.That.Matches(a => a.Id == failing), A<CancellationToken>._))
			.ThrowsAsync(new InvalidOperationException("Snapshot failed"));
		A.CallTo(() => _fakeSnapshotManager.CreateSnapshotAsync(
				A<StubAggregate>.That.Matches(a => a.Id == healthy), A<CancellationToken>._))
			.Returns(fakeSnapshot);

		// Act -- the job must NOT throw: one aggregate's fault is not the job's fault.
		await _sut.ExecuteAsync(CancellationToken.None);

		// Assert -- and this is the strengthening: the aggregate AFTER the failure was still saved.
		A.CallTo(() => _fakeSnapshotManager.SaveSnapshotAsync(A<string>._, fakeSnapshot, A<CancellationToken>._))
			.MustHaveHappened(1, Times.Exactly);
	}

	[Fact]
	public async Task HandleEmptyAggregateIdList()
	{
		// Arrange
		_sut.AggregateIdsToReturn = [];

		// Act
		await _sut.ExecuteAsync(CancellationToken.None);

		// Assert
		A.CallTo(() => _fakeRepository.GetByIdAsync(A<Guid>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}
}

/// <summary>
/// Concrete stub aggregate for testing SnapshotCreationJob.
/// </summary>
public sealed class StubAggregate(Guid id) : IAggregateRoot<Guid>, IAggregateSnapshotSupport
{
	public Guid Id { get; } = id;
	string IAggregateRoot.Id => Id.ToString();
	public long Version => 1;
	public IReadOnlyList<IDomainEvent> GetUncommittedEvents() => [];
	public void MarkEventsAsCommitted() { }
	public void ApplyEvent(IDomainEvent eventData) { }
	public object? GetService(Type serviceType) => null;
	public string AggregateType => "StubAggregate";
	public string? ETag { get; set; }
	public void LoadFromHistory(IEnumerable<HistoricEvent> history) { }
	public void LoadFromSnapshot(ISnapshot snapshot) { }

	[RequiresUnreferencedCode("Test")]
	[RequiresDynamicCode("Test")]
	public ISnapshot CreateSnapshot() => throw new NotSupportedException();
}

/// <summary>
/// Concrete test subclass of SnapshotCreationJob for testing.
/// </summary>
[RequiresUnreferencedCode("Test")]
[RequiresDynamicCode("Test")]
public sealed class StubSnapshotCreationJob(
	IServiceScopeFactory scopeFactory,
	ILogger logger)
	: SnapshotCreationJob<StubAggregate, Guid>(scopeFactory, logger)
{
	public IReadOnlyList<Guid> AggregateIdsToReturn { get; set; } = [];

	protected override Task<IReadOnlyList<Guid>> GetAggregateIdsAsync(
		IServiceProvider serviceProvider,
		CancellationToken cancellationToken)
		=> Task.FromResult(AggregateIdsToReturn);
}
