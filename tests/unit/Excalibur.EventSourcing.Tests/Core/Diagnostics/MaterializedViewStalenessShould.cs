// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Diagnostics;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.EventSourcing.Tests.Diagnostics;

/// <summary>
/// Staleness must be measured against an injected clock, so a host can test the threshold it configures.
/// </summary>
/// <remarks>
/// <para>
/// A materialized-view health check reports Degraded when views are stale, and the staleness number comes
/// from here. It was computed from <c>DateTimeOffset.UtcNow</c> read inside the method, which makes the
/// threshold untestable: there is no way to place a refresh in the past without sleeping, and a test that
/// sleeps is the non-deterministic kind this repository forbids.
/// </para>
/// <para>
/// The clock was not missing from the subsystem — it was injected into the wrong type. The health check
/// took a <c>TimeProvider</c> and discarded it, while the metrics that actually computes elapsed time read
/// the ambient clock. Threading it to the type that measures is what makes these arms possible.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class MaterializedViewStalenessShould
{
	[Fact]
	public void Measure_staleness_against_the_injected_clock()
	{
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
		using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory(),clock);

		metrics.RecordRefreshSuccess("orders", TimeSpan.FromMilliseconds(5), eventsProcessed: 3);

		clock.Advance(TimeSpan.FromMinutes(10));

		metrics.GetMaxStalenessSeconds().ShouldBe(
			600,
			tolerance: 0.001,
			customMessage: "ten minutes after the only refresh, staleness is ten minutes -- read from the "
				+ "clock the host injected, not from the ambient one");
	}

	[Fact]
	public void Report_no_staleness_before_the_clock_moves()
	{
		// The LIVENESS half. An implementation that always returned a large number would satisfy the arm
		// above once the tolerance was loosened, and would mark every healthy host Degraded.
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
		using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory(),clock);

		metrics.RecordRefreshSuccess("orders", TimeSpan.FromMilliseconds(5), eventsProcessed: 3);

		metrics.GetMaxStalenessSeconds().ShouldBe(
			0,
			tolerance: 0.001,
			customMessage: "a refresh that just happened is not stale");
	}

	[Fact]
	public void Report_the_oldest_view_when_several_are_tracked()
	{
		// GetMaxStalenessSeconds is a MAX over views, so the arm has to distinguish it from "the staleness
		// of whichever view was written last".
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
		using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory(),clock);

		metrics.RecordRefreshSuccess("stale-view", TimeSpan.FromMilliseconds(5), eventsProcessed: 1);
		clock.Advance(TimeSpan.FromMinutes(5));
		metrics.RecordRefreshSuccess("fresh-view", TimeSpan.FromMilliseconds(5), eventsProcessed: 1);

		metrics.GetMaxStalenessSeconds().ShouldBe(
			300,
			tolerance: 0.001,
			customMessage: "the oldest view decides the number, not the most recently refreshed one");
	}
}
