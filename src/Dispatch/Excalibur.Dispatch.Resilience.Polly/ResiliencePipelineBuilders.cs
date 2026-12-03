// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Polly;
using Polly.Registry;

namespace Excalibur.Dispatch.Resilience.Polly;

/// <summary>
/// Sources the <see cref="ResiliencePipelineBuilder"/> each adapter in this package builds its pipeline from.
/// </summary>
/// <remarks>
/// <para>
/// Inside a container the builder comes from Polly's own registry configuration
/// (<see cref="ResiliencePipelineRegistryOptions{TKey}.BuilderFactory"/>, seated by
/// <c>AddResiliencePipelineRegistry&lt;string&gt;()</c>), so it carries the container's
/// <see cref="TimeProvider"/> and Polly's telemetry exactly as a pipeline registered with
/// <c>AddResiliencePipeline</c> does.
/// </para>
/// <para>
/// The adapters use the registry's builder rather than <c>GetOrAddPipeline</c> because their pipelines are
/// bound to one adapter instance: a circuit breaker's callbacks write that adapter's state, and the
/// per-transport registry and bulkhead manager remove and recreate entries. Polly's registry caches by key
/// for the container lifetime and has no removal, so caching there would hand a recreated adapter its
/// predecessor's pipeline and options, and would grow without the bound the transport registry enforces.
/// </para>
/// </remarks>
internal static class ResiliencePipelineBuilders
{
	/// <summary>The pipeline name every retry adapter reports in Polly telemetry.</summary>
	internal const string Retry = "Excalibur.Dispatch.Retry";

	/// <summary>The pipeline name every circuit-breaker adapter reports in Polly telemetry.</summary>
	internal const string CircuitBreaker = "Excalibur.Dispatch.CircuitBreaker";

	/// <summary>The pipeline name every bulkhead reports in Polly telemetry.</summary>
	internal const string Bulkhead = "Excalibur.Dispatch.Bulkhead";

	/// <summary>The registry key, and pipeline name, of the hedging policy.</summary>
	internal const string Hedging = "Excalibur.Dispatch.Hedging";

	/// <summary>
	/// The builder for an adapter constructed by hand, outside a container: Polly's defaults, the system clock
	/// and no telemetry.
	/// </summary>
	internal static readonly Func<ResiliencePipelineBuilder> Standalone = static () => new ResiliencePipelineBuilder();

	/// <summary>Gets the registry's builder factory from the container.</summary>
	/// <param name="serviceProvider">The container.</param>
	/// <returns>The factory Polly's registry builds its own pipelines from.</returns>
	internal static Func<ResiliencePipelineBuilder> From(IServiceProvider serviceProvider) =>
		serviceProvider.GetRequiredService<IOptions<ResiliencePipelineRegistryOptions<string>>>().Value.BuilderFactory;

	/// <summary>Creates a named builder from <paramref name="createBuilder"/>.</summary>
	/// <param name="createBuilder">The builder source.</param>
	/// <param name="name">The pipeline name reported as <c>pipeline.name</c>.</param>
	/// <param name="instanceName">The instance name reported as <c>pipeline.instance</c>.</param>
	/// <returns>The builder.</returns>
	internal static ResiliencePipelineBuilder Create(Func<ResiliencePipelineBuilder> createBuilder, string name, string instanceName)
	{
		var builder = createBuilder();
		builder.Name = name;
		builder.InstanceName = instanceName;
		return builder;
	}
}
