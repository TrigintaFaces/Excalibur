// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ProjectionRebuildServiceShould : IDisposable
{
	private readonly IServiceProvider _serviceProvider = SubscriptionCheckpointTestSetup.CreateRebuildProvider<ProjectionRebuildTestState>();
	private readonly IEventSerializer _eventSerializer = A.Fake<IEventSerializer>();
	private readonly ProjectionRebuildOptions _options = new() { OfflineRebuildAcknowledged = true, SingleHost = true };
	private readonly ProjectionRebuildService _sut;

	public ProjectionRebuildServiceShould()
	{
		var optionsWrapper = Microsoft.Extensions.Options.Options.Create(_options);
		_sut = new ProjectionRebuildService(
			_serviceProvider,
			_eventSerializer,
			optionsWrapper,
			NullLogger<ProjectionRebuildService>.Instance);
	}

	public void Dispose() => _sut.Dispose();

	[Fact]
	public async Task ReturnIdleStatusWhenNoRebuildHasRun()
	{
		// Act
		var status = await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None);

		// Assert
		status.ShouldNotBeNull();
		status.State.ShouldBe(ProjectionRebuildState.Idle);
		status.ProjectionName.ShouldBe("ProjectionRebuildTestState");
		status.Progress.ShouldBe(0);
	}

	[Fact]
	public async Task ReturnEmptyListWhenNoRebuildsHaveRun()
	{
		// Act
		var statuses = await _sut.GetAllStatusesAsync(CancellationToken.None);

		// Assert
		statuses.ShouldNotBeNull();
		statuses.ShouldBeEmpty();
	}

	[Fact]
	public async Task FailWhenNoGlobalStreamQueryIsRegistered()
	{
		// Arrange
		A.CallTo(() => _serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(null);

		// Act
		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None));

		// Assert
		thrown.Message.ShouldContain("IGlobalStreamQuery");
		var status = await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Failed);
		status.ProjectionName.ShouldBe("ProjectionRebuildTestState");
	}

	[Fact]
	public async Task FailWhenNoMultiStreamProjectionIsRegistered()
	{
		// Arrange
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		A.CallTo(() => _serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(globalQuery);
		A.CallTo(() => _serviceProvider.GetService(typeof(MultiStreamProjection<ProjectionRebuildTestState>)))
			.Returns(null);

		// Act
		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None));

		// Assert
		thrown.Message.ShouldContain(nameof(ProjectionRebuildTestState));
		var status = await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Failed);
	}

	[Fact]
	public async Task CompleteWhenNoEventsExist()
	{
		// Arrange
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		var projection = new MultiStreamProjection<ProjectionRebuildTestState>();
		A.CallTo(() => _serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(globalQuery);
		A.CallTo(() => _serviceProvider.GetService(typeof(MultiStreamProjection<ProjectionRebuildTestState>)))
			.Returns(projection);
		A.CallTo(() => globalQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>()));

		// Act
		await _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None);

		// Assert
		var status = await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Completed);
		status.Progress.ShouldBe(100);
	}

	[Fact]
	public async Task ProcessEventsInBatches()
	{
		// Arrange
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		var projection = new MultiStreamProjection<ProjectionRebuildTestState>();
		A.CallTo(() => _serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(globalQuery);
		A.CallTo(() => _serviceProvider.GetService(typeof(MultiStreamProjection<ProjectionRebuildTestState>)))
			.Returns(projection);

		IReadOnlyList<StoredEvent> batch1 =
		[
			new StoredEvent("evt-1", "agg-1", "TestAggregate", "TestEvent", "data1"u8.ToArray(), null, 0, DateTimeOffset.UtcNow) { GlobalPosition = 1 },
			new StoredEvent("evt-2", "agg-1", "TestAggregate", "TestEvent", "data2"u8.ToArray(), null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 2 },
		];

		var callCount = 0;
		A.CallTo(() => globalQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((_) =>
			{
				callCount++;
				return callCount == 1
					? new ValueTask<IReadOnlyList<PositionedEvent>>((batch1).AtTheirPositions())
					: new ValueTask<IReadOnlyList<PositionedEvent>>(Array.Empty<PositionedEvent>());
			});

		// Act
		await _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None);

		// Assert
		var status = await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Completed);
		status.Progress.ShouldBe(100);
		status.LastRebuiltAt.ShouldNotBeNull();
	}

	[Fact]
	public void ThrowWhenServiceProviderIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new ProjectionRebuildService(
			null!,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
			NullLogger<ProjectionRebuildService>.Instance));
	}

	[Fact]
	public void ThrowWhenEventSerializerIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new ProjectionRebuildService(
			_serviceProvider,
			null!,
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
			NullLogger<ProjectionRebuildService>.Instance));
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new ProjectionRebuildService(
			_serviceProvider,
			_eventSerializer,
			null!,
			NullLogger<ProjectionRebuildService>.Instance));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new ProjectionRebuildService(
			_serviceProvider,
			_eventSerializer,
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
			null!));
	}

	[Fact]
	public async Task RejectAConcurrentRebuildOfTheSameProjection()
	{
		// th0wtn: a second rebuild of the same projection while one is in progress must be rejected, so two
		// overlapping rebuilds cannot interleave replays and race the final UpsertAsync.
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		A.CallTo(() => _serviceProvider.GetService(typeof(IGlobalStreamQuery))).Returns(globalQuery);
		A.CallTo(() => _serviceProvider.GetService(typeof(MultiStreamProjection<ProjectionRebuildTestState>)))
			.Returns(new MultiStreamProjection<ProjectionRebuildTestState>());
		A.CallTo(() => _serviceProvider.GetService(typeof(IProjectionStore<ProjectionRebuildTestState>)))
			.Returns(new InMemoryProjectionStore<ProjectionRebuildTestState>());

		// Hold the first rebuild inside ReadAllAsync so it stays in-progress (claim held).
		var gate = new TaskCompletionSource<IReadOnlyList<StoredEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => globalQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<PositionedEvent>>((gate.Task).AtTheirPositions()));

		var first = _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None);

		// Wait until the first rebuild has claimed the projection (poll the real state, not a fixed sleep).
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			async () => (await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None)).State
				== ProjectionRebuildState.Rebuilding,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
		var status = await _sut.GetStatusAsync<ProjectionRebuildTestState>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Rebuilding);

		// Non-vacuity: pre-fix a second concurrent rebuild silently overwrote the status and ran in parallel;
		// now it is rejected.
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None));

		// Release the first rebuild; it completes and frees the claim.
		gate.SetResult(Array.Empty<StoredEvent>());
		await first;

		// After completion the claim is released, so a fresh rebuild of the same projection is allowed again.
		await Should.NotThrowAsync(
			() => _sut.RebuildAsync<ProjectionRebuildTestState>(CancellationToken.None));
	}
}

public sealed class ProjectionRebuildTestState
{
	public int Count { get; set; }
}

#pragma warning restore CA2012
