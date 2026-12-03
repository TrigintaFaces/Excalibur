// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Versioning;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// Functional tests for <see cref="ProjectionRebuildService"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionRebuildServiceFunctionalShould
{
	private sealed class TestProjection
	{
		public int EventCount { get; set; }
	}

	[MessageName("Test.UpcastTestEventV1")]
	private sealed record UpcastTestEventV1 : DomainEvent, IVersionedMessage
	{
		int IVersionedMessage.Version => 1;
		string IVersionedMessage.MessageType => "UpcastTestEvent";
	}

	[Fact]
	public async Task RebuildAsync_AppliesUpcastingPipeline_WhenAutoUpcastOnReplayEnabled()
	{
		// 4o3wzt: a rebuild must upcast events before applying them (as the write side does), or the read model
		// diverges from the write model when an event schema evolves. Pre-fix the pipeline was never invoked
		// during rebuild — this asserts it is, so the assertion is RED on the pre-fix code.
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		var projection = new MultiStreamProjection<TestProjection>();
		var serializer = A.Fake<IEventSerializer>();
		var pipeline = A.Fake<IUpcastingPipeline>();
		var serviceProvider = SubscriptionCheckpointTestSetup.CreateRebuildProvider<TestProjection>();

		var v1 = new UpcastTestEventV1();
		var stored = new StoredEvent("e1", "agg-1", "Agg", "UpcastTestEvent", [0x01], null, 1, DateTimeOffset.UtcNow) { GlobalPosition = 1 };

		A.CallTo(() => serviceProvider.GetService(typeof(IGlobalStreamQuery))).Returns(globalQuery);
		A.CallTo(() => serviceProvider.GetService(typeof(MultiStreamProjection<TestProjection>))).Returns(projection);
		A.CallTo(() => serviceProvider.GetService(typeof(IUpcastingPipeline))).Returns(pipeline);
		A.CallTo(() => serviceProvider.GetService(typeof(Microsoft.Extensions.Options.IOptions<UpcastingOptions>)))
			.Returns(Microsoft.Extensions.Options.Options.Create(new UpcastingOptions { EnableAutoUpcastOnReplay = true }));
		A.CallTo(() => serializer.ResolveType("UpcastTestEvent")).Returns(typeof(UpcastTestEventV1));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, typeof(UpcastTestEventV1))).Returns(v1);
		A.CallTo(() => pipeline.Upcast(v1)).Returns(v1);
		A.CallTo(() => globalQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsNextFromSequence(
				new List<StoredEvent> { stored }.AtTheirPositions(),
				new List<PositionedEvent>());

		var sut = new ProjectionRebuildService(
			serviceProvider,
			serializer,
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true,  BatchSize = 100 }),
			NullLogger<ProjectionRebuildService>.Instance);

		await sut.RebuildAsync<TestProjection>(CancellationToken.None);

		A.CallTo(() => pipeline.Upcast(v1)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RebuildAsync_WithNoGlobalQuery_ShouldThrowAndSetStatusToFailed()
	{
		// Arrange
		var serviceProvider = SubscriptionCheckpointTestSetup.CreateRebuildProvider<TestProjection>();
		A.CallTo(() => serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(null);

		var sut = new ProjectionRebuildService(
			serviceProvider,
			A.Fake<IEventSerializer>(),
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
			NullLogger<ProjectionRebuildService>.Instance);

		// Act -- a rebuild that cannot read the stream must not return as though it ran.
		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			() => sut.RebuildAsync<TestProjection>(CancellationToken.None));

		// Assert
		thrown.Message.ShouldContain("IGlobalStreamQuery");
		var status = await sut.GetStatusAsync<TestProjection>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Failed);
	}

	[Fact]
	public async Task RebuildAsync_WithNoProjection_ShouldThrowAndSetStatusToFailed()
	{
		// Arrange
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		var serviceProvider = SubscriptionCheckpointTestSetup.CreateRebuildProvider<TestProjection>();

		A.CallTo(() => serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(globalQuery);
		A.CallTo(() => serviceProvider.GetService(typeof(MultiStreamProjection<TestProjection>)))
			.Returns(null);

		var sut = new ProjectionRebuildService(
			serviceProvider,
			A.Fake<IEventSerializer>(),
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
			NullLogger<ProjectionRebuildService>.Instance);

		// Act
		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			() => sut.RebuildAsync<TestProjection>(CancellationToken.None));

		// Assert
		thrown.Message.ShouldContain(nameof(TestProjection));
		var status = await sut.GetStatusAsync<TestProjection>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Failed);
	}

	[Fact]
	public async Task RebuildAsync_WithEmptyGlobalStream_ShouldCompleteSuccessfully()
	{
		// Arrange
		var globalQuery = A.Fake<IGlobalStreamQuery>();
		var projection = new MultiStreamProjection<TestProjection>();
		var serviceProvider = SubscriptionCheckpointTestSetup.CreateRebuildProvider<TestProjection>();

		A.CallTo(() => serviceProvider.GetService(typeof(IGlobalStreamQuery)))
			.Returns(globalQuery);
		A.CallTo(() => serviceProvider.GetService(typeof(MultiStreamProjection<TestProjection>)))
			.Returns(projection);
		A.CallTo(() => globalQuery.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.Returns(new List<PositionedEvent>());

		var sut = new ProjectionRebuildService(
			serviceProvider,
			A.Fake<IEventSerializer>(),
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true,  BatchSize = 100 }),
			NullLogger<ProjectionRebuildService>.Instance);

		// Act
		await sut.RebuildAsync<TestProjection>(CancellationToken.None);

		// Assert
		var status = await sut.GetStatusAsync<TestProjection>(CancellationToken.None);
		status.State.ShouldBe(ProjectionRebuildState.Completed);
		status.Progress.ShouldBe(100);
	}

	[Fact]
	public async Task GetStatusAsync_WithNoRebuilds_ShouldReturnIdle()
	{
		// Arrange
		var sut = new ProjectionRebuildService(
			SubscriptionCheckpointTestSetup.CreateRebuildProvider<TestProjection>(),
			A.Fake<IEventSerializer>(),
			Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
			NullLogger<ProjectionRebuildService>.Instance);

		// Act
		var status = await sut.GetStatusAsync<TestProjection>(CancellationToken.None);

		// Assert
		status.State.ShouldBe(ProjectionRebuildState.Idle);
		status.ProjectionName.ShouldBe("TestProjection");
	}

	[Fact]
	public void Constructor_ShouldThrowOnNullServiceProvider()
	{
		Should.Throw<ArgumentNullException>(() =>
			new ProjectionRebuildService(
				null!,
				A.Fake<IEventSerializer>(),
				Microsoft.Extensions.Options.Options.Create(new ProjectionRebuildOptions { OfflineRebuildAcknowledged = true, SingleHost = true }),
				NullLogger<ProjectionRebuildService>.Instance));
	}
}
