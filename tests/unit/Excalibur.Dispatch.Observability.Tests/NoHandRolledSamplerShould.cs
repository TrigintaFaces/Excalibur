// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Observability.Metrics;

namespace Excalibur.Dispatch.Observability.Tests;

/// <summary>
/// Sampling belongs to the OpenTelemetry SDK (ParentBasedSampler / TraceIdRatioBasedSampler), which decides
/// from the trace id so every service agrees. The package ships no sampler of its own: one that decides per
/// message and records a flag nothing reads advertises a control that has no effect.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Observability")]
public sealed class NoHandRolledSamplerShould
{
	[Fact]
	public void ShipNoTypeInTheSamplingNamespace()
	{
		typeof(DispatchMetrics).Assembly.GetTypes()
			.Where(static t => t.Namespace == "Excalibur.Dispatch.Observability.Sampling")
			.Select(static t => t.FullName)
			.ShouldBeEmpty();
	}

	[Fact]
	public void ControlTheAssemblyScanFindsAKnownNamespace()
	{
		// Positive control: the same scan finds the metrics namespace, so an empty result above is not a blind scan.
		typeof(DispatchMetrics).Assembly.GetTypes()
			.Count(static t => t.Namespace == "Excalibur.Dispatch.Observability.Metrics")
			.ShouldBeGreaterThan(0);
	}
}
