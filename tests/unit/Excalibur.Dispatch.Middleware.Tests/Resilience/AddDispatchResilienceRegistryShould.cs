// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using Polly;
using Polly.Registry;
using Polly.Retry;
using Polly.Timeout;

namespace Excalibur.Dispatch.Middleware.Tests.Resilience;

/// <summary>
/// <c>AddDispatchResilience</c> registers a named pipeline in Polly's registry, so the pipeline is resolved
/// through <see cref="ResiliencePipelineProvider{TKey}"/>, built with the container's
/// <see cref="TimeProvider"/>, and emits Polly's own telemetry. Every arm goes through the real
/// <see cref="ServiceCollection"/>.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Resilience)]
public sealed class AddDispatchResilienceRegistryShould : UnitTestBase
{
	[Fact]
	public async Task ResolveTheNamedPipelineFromTheResiliencePipelineProvider()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatchResilience("orders", builder => builder.AddRetry(new RetryStrategyOptions
		{
			MaxRetryAttempts = 2,
			Delay = TimeSpan.Zero,
		}));

		await using var provider = services.BuildServiceProvider();
		var pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>().GetPipeline("orders");

		var calls = 0;
		var result = await pipeline.ExecuteAsync(_ =>
		{
			calls++;
			return calls < 3 ? throw new InvalidOperationException("transient") : ValueTask.FromResult(42);
		}, CancellationToken.None);

		result.ShouldBe(42);
		calls.ShouldBe(3);
	}

	[Fact]
	public async Task RefuseANameThatWasNeverRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatchResilience("orders", builder => builder.AddTimeout(TimeSpan.FromSeconds(5)));

		await using var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<ResiliencePipelineProvider<string>>();

		_ = Should.Throw<KeyNotFoundException>(() => registry.GetPipeline("payments"));
		registry.GetPipeline("orders").ShouldNotBeNull();
	}

	[Fact]
	public async Task BuildThePipelineOnTheContainersTimeProvider()
	{
		var time = new FakeTimeProvider();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<TimeProvider>(time);
		_ = services.AddDispatchResilience("orders", builder => builder.AddTimeout(TimeSpan.FromSeconds(1)));

		await using var provider = services.BuildServiceProvider();
		var pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>().GetPipeline("orders");

		var execution = pipeline.ExecuteAsync(
			async ct => await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false),
			CancellationToken.None).AsTask();

		execution.IsCompleted.ShouldBeFalse();
		time.Advance(TimeSpan.FromSeconds(2));

		_ = await Should.ThrowAsync<TimeoutRejectedException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
	}

	[Fact]
	public async Task EmitPollyTelemetryTaggedWithThePipelineName()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatchResilience("orders-telemetry", builder => builder.AddRetry(new RetryStrategyOptions
		{
			MaxRetryAttempts = 1,
			Delay = TimeSpan.Zero,
		}));

		await using var provider = services.BuildServiceProvider();
		var pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>().GetPipeline("orders-telemetry");

		using var recorder = new PollyEventRecorder();
		var calls = 0;
		await pipeline.ExecuteAsync(_ =>
		{
			calls++;
			return calls == 1 ? throw new InvalidOperationException("transient") : ValueTask.CompletedTask;
		}, CancellationToken.None);

		recorder.Events("orders-telemetry").ShouldContain("OnRetry");
	}

	[Fact]
	public async Task NotAttributeTelemetryToAPipelineBuiltOutsideTheRegistry()
	{
		// Control for the arm above: the listener is not satisfied by any retry that runs. A pipeline built
		// by hand, with no telemetry configured, records nothing under its name.
		var pipeline = new ResiliencePipelineBuilder { Name = "orders-raw" }
			.AddRetry(new RetryStrategyOptions { MaxRetryAttempts = 1, Delay = TimeSpan.Zero })
			.Build();

		using var recorder = new PollyEventRecorder();
		var calls = 0;
		await pipeline.ExecuteAsync(_ =>
		{
			calls++;
			return calls == 1 ? throw new InvalidOperationException("transient") : ValueTask.CompletedTask;
		}, CancellationToken.None);

		calls.ShouldBe(2);
		recorder.Events("orders-raw").ShouldBeEmpty();
	}
}
