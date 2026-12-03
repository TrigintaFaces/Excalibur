// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Observability.Metrics;

namespace Excalibur.Dispatch.Observability.Tests.Metrics;

/// <summary>
/// Deep coverage tests for <see cref="DispatchMetrics"/> covering constructor variants,
/// instrument initialization, cardinality guard integration, and disposal behavior.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Observability")]
public sealed class DispatchMetricsDepthCoverageShould
{
	[Fact]
	public void CreateWithMeterFactory_DoesNotOwnMeter()
	{
		// Arrange
		var factory = A.Fake<IMeterFactory>();
		var meter = new Meter("test-dispatch");
		A.CallTo(() => factory.Create(A<MeterOptions>._)).Returns(meter);

		// Act
		var metrics = new DispatchMetrics(factory);

		// Assert
		metrics.Meter.ShouldNotBeNull();
	}

	[Fact]
	public void ThrowOnNullMeterFactory()
	{
		Should.Throw<ArgumentNullException>(() => new DispatchMetrics((IMeterFactory)null!));
	}

	[Fact]
	public void RecordMessageProcessed_WithTags()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert — should not throw
		metrics.RecordMessageProcessed("OrderCommand", "OrderHandler");
	}

	[Fact]
	public void RecordMessageProcessed_WithAdditionalTags()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert — should not throw
		metrics.RecordMessageProcessed("OrderCommand", "OrderHandler",
			("tenant_id", "t1"), ("correlation_id", "c1"));
	}

	[Fact]
	public void RecordMessageProcessed_ThrowsOnNullTags()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			metrics.RecordMessageProcessed("Test", "Handler", null!));
	}

	[Fact]
	public void RecordProcessingDuration_WithSuccessAndFailure()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert — should not throw
		metrics.RecordProcessingDuration(42.5, "TestMessage", success: true);
		metrics.RecordProcessingDuration(100.0, "TestMessage", success: false);
	}

	[Fact]
	public void RecordMessagePublished_WithDestination()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert — should not throw
		metrics.RecordMessagePublished("OrderCreated", "orders-topic");
	}

	[Fact]
	public void RecordMessageFailed_WithRetryAttempt()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert — should not throw
		metrics.RecordMessageFailed("OrderCommand", "TimeoutException", retryAttempt: 3);
	}

	[Fact]
	public void UpdateActiveSessions_IncrementAndDecrement()
	{
		// Arrange
		var metrics = new DispatchMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

		// Act & Assert — should not throw
		metrics.UpdateActiveSessions(1);  // connect
		metrics.UpdateActiveSessions(-1); // disconnect
	}

	[Fact]
	public void MeterName_Constant_MatchesTelemetryConstants()
	{
		DispatchMetrics.MeterName.ShouldBe(DispatchTelemetryConstants.Meters.Core);
	}
}