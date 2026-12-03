// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Middleware.Logging;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Validation.Context;

using Microsoft.Extensions.DependencyInjection.Extensions;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Tests.Diagnostics;

/// <summary>
/// Every metric-emitting middleware takes its meter from the container's <see cref="System.Diagnostics.Metrics.IMeterFactory"/>.
/// A meter built with <c>new Meter</c> is process-wide: two hosts in one process, or two test containers,
/// share one set of instruments, and a consumer's factory scoping never reaches them.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Dispatch")]
public sealed class DispatchMiddlewareMeterScopeShould
{
	[Fact]
	public void Create_retry_instruments_from_the_containers_factory()
	{
		using var provider = Build(static b => b.UseRetry());
		using var scope = provider.CreateScope();
		_ = scope.ServiceProvider.GetRequiredService<RetryMiddleware>();
		provider.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.RetryMiddleware);
	}

	[Fact]
	public void Create_circuit_breaker_instruments_from_the_containers_factory()
	{
		using var provider = Build(static b => b.UseCircuitBreaker());
		using var scope = provider.CreateScope();
		_ = scope.ServiceProvider.GetRequiredService<CircuitBreakerMiddleware>();
		provider.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.CircuitBreakerMiddleware);
	}

	[Fact]
	public void Create_circuit_breaker_policy_instruments_from_the_containers_factory()
	{
		using var provider = Build(static _ => { });
		_ = provider.GetRequiredService<ITransportCircuitBreakerRegistry>().GetOrCreate("meter-scope-" + Guid.NewGuid().ToString("N"));
		var fresh = new ServiceCollection();
		_ = fresh.AddDispatch();
		using var other = fresh.BuildServiceProvider();
		_ = other.GetRequiredService<ITransportCircuitBreakerRegistry>().GetOrCreate("meter-scope-other");
		provider.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.CircuitBreakerMiddleware);
		other.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.CircuitBreakerMiddleware);
	}

	[Fact]
	public void Create_context_validation_instruments_from_the_containers_factory()
	{
		using var provider = Build(static b => b.UseContextValidation());
		using var scope = provider.CreateScope();
		_ = scope.ServiceProvider.GetRequiredService<ContextValidationMiddleware>();
		provider.ShouldBeCreatedByTheContainersFactory("Excalibur.Dispatch.Messaging.ContextValidation");
	}

	[Fact]
	public void Create_inbox_instruments_from_the_containers_factory()
	{
		using var provider = Build(static b => b.UseInbox());
		using var scope = provider.CreateScope();
		_ = scope.ServiceProvider.GetRequiredService<InboxMiddleware>();
		provider.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.Inbox);
	}

	[Fact]
	public void Create_metrics_logging_instruments_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatch();
		services.TryAddScoped<MetricsLoggingMiddleware>();
		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();
		_ = scope.ServiceProvider.GetRequiredService<MetricsLoggingMiddleware>();
		provider.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.Messaging);
	}

	[Fact]
	public void Create_poison_message_instruments_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatch();
		_ = services.AddPoisonMessageHandling();
		using var provider = services.BuildServiceProvider();
		_ = provider.GetRequiredService<PoisonMessageMiddleware>();
		provider.ShouldBeCreatedByTheContainersFactory(DispatchTelemetryConstants.Meters.PoisonMessage);
	}

	private static ServiceProvider Build(Action<IDispatchBuilder> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(configure);
		return services.BuildServiceProvider();
	}
}
