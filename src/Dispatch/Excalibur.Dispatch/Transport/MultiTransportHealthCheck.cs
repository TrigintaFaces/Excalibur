// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Diagnostics;

using Microsoft.Extensions.Diagnostics.HealthChecks;

using MsHealthCheckContext = Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext;
using MsHealthCheckResult = Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Health check that monitors all registered transports in the TransportRegistry.
/// </summary>
/// <remarks>
/// <para>
/// This health check aggregates the status of all registered transports:
/// </para>
/// <list type="bullet">
/// <item><description>Healthy: All transports are running</description></item>
/// <item><description>Degraded: At least one transport is not running, but default transport is healthy</description></item>
/// <item><description>Unhealthy: No transports registered, default transport not running, or critical failures</description></item>
/// </list>
/// </remarks>
internal sealed class MultiTransportHealthCheck : IHealthCheck
{
	private readonly ITransportRegistry _registry;
	private readonly MultiTransportHealthCheckOptions _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="MultiTransportHealthCheck"/> class.
	/// </summary>
	/// <param name="registry">The transport registry to monitor.</param>
	/// <param name="options">Optional health check options.</param>
	public MultiTransportHealthCheck(
		ITransportRegistry registry,
		MultiTransportHealthCheckOptions? options = null)
	{
		ArgumentNullException.ThrowIfNull(registry);
		_registry = registry;
		_options = options ?? new MultiTransportHealthCheckOptions();
	}

	/// <inheritdoc/>
	public async Task<MsHealthCheckResult> CheckHealthAsync(
		MsHealthCheckContext context,
		CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();
		var data = new Dictionary<string, object>(StringComparer.Ordinal);

		var hasDefault = _registry.HasDefaultTransport;
		var defaultName = _registry.DefaultTransportName;

		var transportNames = _registry.GetTransportNames().ToList();
		var transportCount = transportNames.Count;

		data["TransportCount"] = transportCount;
		data["HasDefaultTransport"] = hasDefault;
		data["DefaultTransportName"] = defaultName ?? "None";

		// No transports registered
		if (transportCount == 0)
		{
			data["Duration"] = stopwatch.Elapsed.TotalMilliseconds;

			if (_options.RequireAtLeastOneTransport)
			{
				return MsHealthCheckResult.Unhealthy(
					"No transports registered in TransportRegistry.",
					data: data);
			}

			return MsHealthCheckResult.Healthy(
				"No transports registered (this may be intentional).",
				data: data);
		}

		// Each transport is probed by its own task, bounded by TransportCheckTimeout. They are started together
		// when ParallelChecks is on and one after another when it is off; the report is assembled in registry
		// order either way.
		var probes = new Task<TransportProbe?>[transportCount];
		for (var i = 0; i < transportCount; i++)
		{
			cancellationToken.ThrowIfCancellationRequested();
			probes[i] = ProbeAsync(transportNames[i], defaultName, cancellationToken);
			if (!_options.ParallelChecks)
			{
				_ = await probes[i].ConfigureAwait(false);
			}
		}

		var results = await Task.WhenAll(probes).ConfigureAwait(false);

		var healthyCount = 0;
		var degradedCount = 0;
		var unhealthyCount = 0;
		var defaultTransportHealthy = defaultName is null;
		var transportStatuses = new Dictionary<string, object>(StringComparer.Ordinal);

		foreach (var probe in results)
		{
			if (probe is not { } result)
			{
				continue;
			}

			switch (result.Status)
			{
				case TransportHealthStatus.Healthy:
					healthyCount++;
					break;
				case TransportHealthStatus.Degraded:
					degradedCount++;
					break;
				default:
					unhealthyCount++;
					break;
			}

			if (string.Equals(result.Name, defaultName, StringComparison.Ordinal))
			{
				// Enumerated positively, not as "anything but Unhealthy": a status that has not
				// been established yet must not read as healthy enough to route to.
				defaultTransportHealthy = result.IsRunning
					&& result.Status is TransportHealthStatus.Healthy or TransportHealthStatus.Degraded;
			}

			transportStatuses[result.Name] = result.Data;
		}

		data["Transports"] = transportStatuses;
		data["HealthyCount"] = healthyCount;
		data["DegradedCount"] = degradedCount;
		data["UnhealthyCount"] = unhealthyCount;
		data["Duration"] = stopwatch.Elapsed.TotalMilliseconds;

		// All unhealthy
		if (unhealthyCount == transportCount)
		{
			return MsHealthCheckResult.Unhealthy(
				$"All {transportCount} transports are unhealthy.",
				data: data);
		}

		// Default transport is unhealthy (critical)
		if (_options.RequireDefaultTransportHealthy && hasDefault && !defaultTransportHealthy)
		{
			return MsHealthCheckResult.Unhealthy(
				$"Default transport '{defaultName}' is not healthy.",
				data: data);
		}

		// Some transports are degraded or unhealthy
		if (degradedCount > 0 || unhealthyCount > 0)
		{
			return MsHealthCheckResult.Degraded(
				$"{healthyCount}/{transportCount} transports healthy, {degradedCount} degraded, {unhealthyCount} unhealthy.",
				data: data);
		}

		// All healthy
		return MsHealthCheckResult.Healthy(
			$"All {transportCount} transports are healthy.",
			data: data);
	}

	private async Task<TransportProbe?> ProbeAsync(string name, string? defaultName, CancellationToken cancellationToken)
	{
		var adapter = _registry.GetTransportAdapter(name);
		if (adapter is null)
		{
			return null;
		}

		var isRunning = adapter.IsRunning;
		var transportData = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["TransportType"] = adapter.TransportType,
			["IsRunning"] = isRunning,
			["IsDefault"] = name == defaultName
		};

		// Fall back to IsRunning when the adapter has no detailed health check.
		if (adapter is not ITransportHealthChecker healthChecker)
		{
			transportData["Status"] = isRunning ? "Running" : "NotRunning";
			return new TransportProbe(
				name, isRunning ? TransportHealthStatus.Healthy : TransportHealthStatus.Unhealthy, isRunning, transportData);
		}

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(_options.TransportCheckTimeout);

		try
		{
			// WaitAsync as well as the token: a checker that ignores its token must not hold the report open.
			var healthResult = await healthChecker.CheckQuickHealthAsync(timeout.Token)
				.WaitAsync(_options.TransportCheckTimeout, cancellationToken)
				.ConfigureAwait(false);

			transportData["Status"] = healthResult.Status.ToString();
			transportData["Description"] = healthResult.Description;

			// Merge health check data
			foreach (var (key, value) in healthResult.Data)
			{
				transportData[$"Health_{key}"] = value;
			}

			return new TransportProbe(name, healthResult.Status, isRunning, transportData);
		}
		catch (Exception ex) when (ex is TimeoutException
			|| (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
		{
			transportData["Status"] = "Timeout";
			transportData["Error"] = $"The health check did not complete within {_options.TransportCheckTimeout}.";
			return new TransportProbe(name, TransportHealthStatus.Unhealthy, isRunning, transportData);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			transportData["Status"] = "Error";
			transportData["Error"] = ex.Message;
			return new TransportProbe(name, TransportHealthStatus.Unhealthy, isRunning, transportData);
		}
	}

	private readonly record struct TransportProbe(
		string Name,
		TransportHealthStatus Status,
		bool IsRunning,
		Dictionary<string, object> Data);
}
