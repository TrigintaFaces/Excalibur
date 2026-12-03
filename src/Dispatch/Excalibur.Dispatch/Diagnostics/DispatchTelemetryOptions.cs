// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Dispatch.Diagnostics;

/// <summary>
/// Configuration options for Dispatch telemetry and observability features, covering both telemetry emission and performance monitoring.
/// </summary>
/// <remarks>
/// <para>
/// These options govern the <see cref="System.Diagnostics.ActivitySource"/> and
/// <see cref="System.Diagnostics.Metrics.Meter"/> instances handed out by <see cref="IDispatchTelemetryProvider"/>:
/// whether they record, the version they report, and the tags they carry. Sampling, batching and export are
/// decided by the telemetry SDK the host configures, not here.
/// </para>
/// </remarks>
public sealed class DispatchTelemetryOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether distributed tracing is enabled.
	/// </summary>
	/// <value> True to enable OpenTelemetry ActivitySource tracing; false to disable. Default is true. </value>
	public bool EnableTracing { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether metrics collection is enabled.
	/// </summary>
	/// <value> True to enable OpenTelemetry Meter metrics; false to disable. Default is true. </value>
	public bool EnableMetrics { get; set; } = true;

	/// <summary>
	/// Gets or sets the service version for telemetry data.
	/// </summary>
	/// <value> The version reported by every activity source and meter the provider creates. Default is "1.0.0". </value>
	[Required]
	public string ServiceVersion { get; set; } = "1.0.0";

	/// <summary>
	/// Gets or sets the tags attached to every activity source and meter the provider creates.
	/// </summary>
	/// <remarks>
	/// The tags are set on the source and the meter themselves, so a telemetry SDK reports them as attributes of
	/// the instrumentation scope for every span and measurement that scope produces. They are read when a source
	/// or meter is first requested; changing the dictionary afterwards does not alter one already handed out.
	/// </remarks>
	/// <value> The scope tags. Default is empty, which creates sources and meters with no tags. </value>
	public IDictionary<string, string> GlobalTags { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

	/// <summary>
	/// Creates a configuration for throughput scenarios: metrics stay on and tracing is turned off.
	/// </summary>
	/// <returns> Configuration with tracing disabled. </returns>
	public static DispatchTelemetryOptions CreateThroughputProfile() =>
		new()
		{
			EnableTracing = false, // Disabled for performance
			EnableMetrics = true,
		};

	/// <summary>
	/// Validates the configuration options and throws an exception if any values are invalid.
	/// </summary>
	/// <exception cref="ArgumentException"> Thrown when configuration values are invalid or inconsistent. </exception>
	public void Validate()
	{
		if (string.IsNullOrWhiteSpace(ServiceVersion))
		{
			throw new ArgumentException(
					ErrorMessages.ServiceVersionCannotBeNullOrEmpty,
					nameof(ServiceVersion));
		}
	}

	/// <summary>
	/// Copies all properties from this instance to the target instance.
	/// </summary>
	/// <param name="target"> The target instance to copy properties to. </param>
	/// <exception cref="ArgumentNullException"> Thrown when target is null. </exception>
	public void CopyTo(DispatchTelemetryOptions target)
	{
		ArgumentNullException.ThrowIfNull(target);

		target.EnableTracing = EnableTracing;
		target.EnableMetrics = EnableMetrics;
		target.ServiceVersion = ServiceVersion;
		target.GlobalTags = new Dictionary<string, string>(GlobalTags, StringComparer.Ordinal);
	}
}
