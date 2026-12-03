// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Aspire;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

using ITransportRegistry = Excalibur.Dispatch.Transport.ITransportRegistry;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Registers Excalibur Dispatch with the service defaults of a .NET Aspire application.
/// </summary>
public static class DispatchAspireHostApplicationBuilderExtensions
{
	/// <summary>The configuration section <see cref="DispatchAspireSettings"/> is read from.</summary>
	public const string DefaultConfigSectionName = "Aspire:Excalibur:Dispatch";

	/// <summary>
	/// The OpenTelemetry source and meter name pattern this registers. Every activity source and meter
	/// Excalibur ships is named under it, including the per-transport sources named after each
	/// transport, so a package added later is collected without changing this call.
	/// </summary>
	public const string TelemetryNamePattern = "Excalibur.*";

	/// <summary>
	/// Adds Excalibur telemetry to OpenTelemetry tracing and metrics, and the transport health check,
	/// in the shape of an Aspire client integration.
	/// </summary>
	/// <param name="builder">The host application builder, typically after <c>AddServiceDefaults()</c>.</param>
	/// <param name="configureSettings">Applied after the <see cref="DefaultConfigSectionName"/> section is read.</param>
	/// <returns>The builder.</returns>
	/// <remarks>
	/// <para>
	/// This does not register Dispatch itself; call <c>AddDispatch</c> as usual. Nor does it add an
	/// exporter: Aspire's service defaults add the OTLP exporter the dashboard reads, and this adds the
	/// Excalibur sources and meters to the same providers.
	/// </para>
	/// <para>
	/// The transport health check carries the <c>ready</c> tag, so Aspire's <c>/health</c> endpoint reports it and its
	/// <c>/alive</c> endpoint, which only checks <c>live</c>, does not restart a process over a broker outage.
	/// Health checks for persistence (outbox, event store) live in their own packages and are added there.
	/// </para>
	/// </remarks>
	public static IHostApplicationBuilder AddDispatchServiceDefaults(
		this IHostApplicationBuilder builder,
		Action<DispatchAspireSettings>? configureSettings = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		var section = builder.Configuration.GetSection(DefaultConfigSectionName);
		var settings = new DispatchAspireSettings
		{
			DisableHealthChecks = ReadFlag(section, nameof(DispatchAspireSettings.DisableHealthChecks)),
			DisableTracing = ReadFlag(section, nameof(DispatchAspireSettings.DisableTracing)),
			DisableMetrics = ReadFlag(section, nameof(DispatchAspireSettings.DisableMetrics)),
		};
		configureSettings?.Invoke(settings);

		if (!settings.DisableHealthChecks)
		{
			// Only the transport check: the Dispatch core checks report a default host as unhealthy (no
			// pluggable serializer registry) or degraded (no streaming handler), which is not a fault.
			_ = builder.Services.AddHealthChecks()
				.AddTransportHealthChecks(tags: ["transport", "messaging", "ready"]);

			// The transport check resolves the transport registry, which exists only once a transport is
			// added. A host with none reports what the check itself reports for an empty registry.
			_ = builder.Services.Configure<HealthCheckServiceOptions>(static options =>
			{
				foreach (var registration in options.Registrations)
				{
					if (registration.Name == TransportHealthChecksBuilderExtensions.DefaultHealthCheckName)
					{
						var factory = registration.Factory;
						registration.Factory = sp => sp.GetService<ITransportRegistry>() is null ? NoTransportsHealthCheck.Instance : factory(sp);
					}
				}
			});
		}

		if (!settings.DisableTracing)
		{
			_ = builder.Services.AddOpenTelemetry()
				.WithTracing(static tracing => tracing.AddSource(TelemetryNamePattern));
		}

		if (!settings.DisableMetrics)
		{
			_ = builder.Services.AddOpenTelemetry()
				.WithMetrics(static metrics => metrics.AddMeter(TelemetryNamePattern));
		}

		return builder;
	}

	// Read by hand rather than through ConfigurationBinder, whose reflection is not trim or AOT safe.
	private static bool ReadFlag(IConfigurationSection section, string key) =>
		bool.TryParse(section[key], out var value) && value;
}
