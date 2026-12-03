// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Excalibur.Dispatch.Aspire;

/// <summary>
/// Answers the transport health check on a host with no transport registry, which exists only once a
/// transport is added. It reports what the framework check reports for an empty registry: healthy.
/// </summary>
internal sealed class NoTransportsHealthCheck : IHealthCheck
{
	internal static readonly NoTransportsHealthCheck Instance = new();

	public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken) =>
		Task.FromResult(HealthCheckResult.Healthy("No transports registered."));
}
