// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Resilience.Polly;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using Polly.Timeout;

namespace Excalibur.Dispatch.Middleware.Tests.Resilience;

/// <summary>
/// Every Polly adapter the package registers builds its pipeline from Polly's registry builder, so each one
/// runs on the container's <see cref="TimeProvider"/> and emits Polly's <c>resilience.polly.strategy.events</c>
/// instrument. Every arm resolves through the real <see cref="ServiceCollection"/> registration path.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Resilience)]
public sealed class PollyAdaptersRegistryShould : UnitTestBase
{
	private static readonly DateTimeOffset Epoch = new(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);

	[Fact]
	public async Task RunTheNamedRetryPolicyOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddPollyRetryPolicy("orders", o =>
		{
			o.MaxRetryAttempts = 1;
			o.BaseDelay = TimeSpan.FromMinutes(1);
			o.BackoffStrategy = BackoffStrategy.Constant;
			o.UseJitter = false;
		});

		await using var provider = services.BuildServiceProvider();
		var policy = provider.GetRequiredKeyedService<IRetryPolicy>("orders");

		using var recorder = new PollyEventRecorder();
		var calls = 0;
		var execution = policy.ExecuteAsync(_ =>
		{
			calls++;
			return calls == 1 ? throw new TimeoutException("transient") : Task.FromResult(7);
		}, CancellationToken.None);

		await WaitUntilAsync(() => calls == 1);
		execution.IsCompleted.ShouldBeFalse();
		time.Advance(TimeSpan.FromMinutes(1));

		(await execution.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(7);
		recorder.Events("Excalibur.Dispatch.Retry", "orders").ShouldContain("OnRetry");
	}

	[Fact]
	public async Task RunTheAdapterRetryPolicyOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddPollyResilienceAdapters(o => o.RetryOptions = new PollyRetryOptions
		{
			MaxRetryAttempts = 1,
			BaseDelay = TimeSpan.FromMinutes(1),
			BackoffStrategy = BackoffStrategy.Constant,
		});

		await using var provider = services.BuildServiceProvider();
		var policy = provider.GetRequiredService<IRetryPolicy>();

		using var recorder = new PollyEventRecorder();
		var calls = 0;
		var execution = policy.ExecuteAsync(_ =>
		{
			calls++;
			return calls == 1 ? throw new TimeoutException("transient") : Task.FromResult(7);
		}, CancellationToken.None);

		await WaitUntilAsync(() => calls == 1);
		time.Advance(TimeSpan.FromMinutes(1));

		(await execution.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(7);
		recorder.Events("Excalibur.Dispatch.Retry").ShouldContain("OnRetry");
	}

	[Fact]
	public async Task OpenTheNamedCircuitBreakerOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddPollyCircuitBreaker("payments", ConfigureBreaker);

		await using var provider = services.BuildServiceProvider();
		var policy = provider.GetRequiredKeyedService<ICircuitBreakerPolicy>("payments");

		using var recorder = new PollyEventRecorder();
		await TripAsync(policy);

		policy.State.ShouldBe(CircuitState.Open);
		((ICircuitBreakerDiagnostics)policy).LastOpenedAt.ShouldBe(Epoch);
		recorder.Events("Excalibur.Dispatch.CircuitBreaker", "payments").ShouldContain("OnCircuitOpened");
	}

	[Fact]
	public async Task OpenATransportCircuitBreakerOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.Configure<CircuitBreakerOptions>(ConfigureBreaker);
		_ = services.AddPollyResilienceAdapters();

		await using var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<ITransportCircuitBreakerRegistry>();
		registry.ShouldBeOfType<PollyTransportCircuitBreakerRegistry>();
		var policy = registry.GetOrCreate("kafka");

		using var recorder = new PollyEventRecorder();
		await TripAsync(policy);

		policy.State.ShouldBe(CircuitState.Open);
		((ICircuitBreakerDiagnostics)policy).LastOpenedAt.ShouldBe(Epoch);
		recorder.Events("Excalibur.Dispatch.CircuitBreaker", "kafka").ShouldContain("OnCircuitOpened");
	}

	[Fact]
	public async Task TimeOutTheNamedBulkheadOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddBulkhead("db", o => o.OperationTimeout = TimeSpan.FromMinutes(1));

		await using var provider = services.BuildServiceProvider();
		var bulkhead = provider.GetRequiredKeyedService<IBulkheadPolicy>("db");

		using var recorder = new PollyEventRecorder();
		await AssertTimesOutOnTheFakeClockAsync(bulkhead, time);

		recorder.Events("Excalibur.Dispatch.Bulkhead", "db").ShouldContain("OnTimeout");
	}

	[Fact]
	public async Task TimeOutABulkheadFromTheManagerOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddPollyResilience();

		await using var provider = services.BuildServiceProvider();
		var bulkhead = provider.GetRequiredService<BulkheadManager>()
			.GetOrCreateBulkhead("cache", new BulkheadOptions { OperationTimeout = TimeSpan.FromMinutes(1) });

		using var recorder = new PollyEventRecorder();
		await AssertTimesOutOnTheFakeClockAsync(bulkhead, time);

		recorder.Events("Excalibur.Dispatch.Bulkhead", "cache").ShouldContain("OnTimeout");
	}

	[Fact]
	public async Task LaunchTheHedgedAttemptOnTheContainerClockAndEmitPollyTelemetry()
	{
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddHedgingPolicy(o =>
		{
			o.MaxHedgedAttempts = 1;
			o.Delay = TimeSpan.FromMinutes(1);
		});

		await using var provider = services.BuildServiceProvider();
		var hedging = provider.GetRequiredService<HedgingPolicy>();

		using var recorder = new PollyEventRecorder();
		var attempts = 0;
		var execution = hedging.ExecuteAsync(async ct =>
		{
			if (Interlocked.Increment(ref attempts) == 1)
			{
				await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
			}

			return "hedged";
		}, CancellationToken.None);

		await WaitUntilAsync(() => Volatile.Read(ref attempts) == 1);
		execution.IsCompleted.ShouldBeFalse();
		time.Advance(TimeSpan.FromMinutes(1));

		(await execution.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("hedged");
		recorder.Events("Excalibur.Dispatch.Hedging").ShouldContain("OnHedging");
	}

	[Fact]
	public async Task StillMeasureABulkheadThatSucceeds()
	{
		// Liveness partner for the timeout arms: the container clock does not make a healthy operation fail.
		var time = new FakeTimeProvider(Epoch);
		var services = NewServices(time);
		_ = services.AddBulkhead("db-ok", o => o.OperationTimeout = TimeSpan.FromMinutes(1));

		await using var provider = services.BuildServiceProvider();
		var bulkhead = provider.GetRequiredKeyedService<IBulkheadPolicy>("db-ok");

		(await bulkhead.ExecuteAsync(_ => Task.FromResult(3), CancellationToken.None)).ShouldBe(3);
		bulkhead.GetMetrics().TotalExecutions.ShouldBe(1);
	}

	private static ServiceCollection NewServices(TimeProvider time)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(time);
		return services;
	}

	private static void ConfigureBreaker(CircuitBreakerOptions o)
	{
		o.FailureRatio = 0.5;
		o.MinimumThroughput = 2;
		o.SamplingDuration = TimeSpan.FromSeconds(30);
		o.BreakDuration = TimeSpan.FromSeconds(30);
	}

	private static async Task TripAsync(ICircuitBreakerPolicy policy)
	{
		for (var i = 0; i < 2; i++)
		{
			_ = await Should.ThrowAsync<InvalidOperationException>(() =>
				policy.ExecuteAsync<int>(_ => throw new InvalidOperationException("boom"), CancellationToken.None));
		}
	}

	private static async Task AssertTimesOutOnTheFakeClockAsync(IBulkheadPolicy bulkhead, FakeTimeProvider time)
	{
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var execution = bulkhead.ExecuteAsync<int>(async ct =>
		{
			started.TrySetResult();
			await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
			return 0;
		}, CancellationToken.None);

		await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
		execution.IsCompleted.ShouldBeFalse();
		time.Advance(TimeSpan.FromMinutes(2));

		_ = await Should.ThrowAsync<TimeoutRejectedException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		var deadline = DateTime.UtcNow.AddSeconds(10);
		while (!condition())
		{
			if (DateTime.UtcNow > deadline)
			{
				throw new TimeoutException("Condition was not met within 10 seconds.");
			}

			await Task.Delay(10).ConfigureAwait(false);
		}
	}
}
