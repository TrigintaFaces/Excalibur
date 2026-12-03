// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Configuration options for <see cref="MultiTransportHealthCheck"/>.
/// </summary>
public sealed class MultiTransportHealthCheckOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether at least one transport must be registered.
	/// </summary>
	/// <value>True to require at least one transport; false to allow empty registry. Default is false.</value>
	/// <remarks>
	/// When set to true, the health check will return Unhealthy if no transports are registered.
	/// </remarks>
	public bool RequireAtLeastOneTransport { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the default transport must be healthy.
	/// </summary>
	/// <value>True to require default transport to be healthy; false to allow degraded default. Default is true.</value>
	/// <remarks>
	/// When set to true and a default transport is configured, the health check will return
	/// Unhealthy if the default transport is not running or reports unhealthy status.
	/// </remarks>
	public bool RequireDefaultTransportHealthy { get; set; } = true;

	/// <summary>
	/// Gets or sets how long the health check waits for one transport's own health check.
	/// </summary>
	/// <value>The timeout duration. Default is 5 seconds.</value>
	/// <remarks>
	/// A transport whose check has not completed in this time is reported unhealthy with the status
	/// <c>Timeout</c>, and the check's cancellation token is cancelled. The other transports are still reported.
	/// </remarks>
	public TimeSpan TransportCheckTimeout { get; set; } = TimeSpan.FromSeconds(5);

	/// <summary>
	/// Gets or sets a value indicating whether to run transport checks in parallel.
	/// </summary>
	/// <value>True to run checks in parallel; false to run sequentially. Default is true.</value>
	/// <remarks>
	/// When true the transports' health checks are started together, so the report takes about as long as the
	/// slowest one. When false each check is awaited before the next starts, so no two run at once.
	/// </remarks>
	public bool ParallelChecks { get; set; } = true;
}
