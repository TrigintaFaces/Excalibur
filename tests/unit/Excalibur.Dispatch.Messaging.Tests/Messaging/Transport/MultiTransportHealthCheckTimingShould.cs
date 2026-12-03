// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Excalibur.Dispatch.Tests.Messaging.Transport;

/// <summary>
/// <see cref="MultiTransportHealthCheckOptions.TransportCheckTimeout"/> and
/// <see cref="MultiTransportHealthCheckOptions.ParallelChecks"/> change what the health check does.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class MultiTransportHealthCheckTimingShould
{
	private static readonly TimeSpan TestBound = TimeSpan.FromSeconds(30);

	[Fact]
	public async Task ReportATransportWhoseCheckOutlivesTheTimeoutAndStillReportTheOthers()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var registry = new TransportRegistry();
		registry.RegisterTransport("stuck", new GatedAdapter("stuck", gate.Task, new Counter()), "Custom", TransportLocality.Local);
		registry.RegisterTransport("quick", new GatedAdapter("quick", Task.CompletedTask, new Counter()), "Custom", TransportLocality.Local);
		var healthCheck = new MultiTransportHealthCheck(
			registry,
			new MultiTransportHealthCheckOptions { TransportCheckTimeout = TimeSpan.FromMilliseconds(50) });

		// The stuck check never completes on its own, so only the timeout can end this call.
		var result = await healthCheck.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None).WaitAsync(TestBound);

		result.Status.ShouldBe(HealthStatus.Degraded);
		StatusOf(result, "stuck").ShouldBe("Timeout");
		StatusOf(result, "quick").ShouldBe("Healthy");
	}

	[Fact]
	public async Task StartEveryCheckTogetherWhenParallelChecksIsOn()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var started = new Counter();
		var registry = TwoGatedTransports(gate.Task, started);
		var healthCheck = new MultiTransportHealthCheck(registry, new MultiTransportHealthCheckOptions { ParallelChecks = true });

		var pending = healthCheck.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

		// Both checks are waiting on the gate, and both were started before either finished.
		started.Value.ShouldBe(2);

		gate.SetResult();
		var result = await pending.WaitAsync(TestBound);
		result.Status.ShouldBe(HealthStatus.Healthy);
	}

	[Fact]
	public async Task RunOneCheckAtATimeWhenParallelChecksIsOff()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var started = new Counter();
		var registry = TwoGatedTransports(gate.Task, started);
		var healthCheck = new MultiTransportHealthCheck(registry, new MultiTransportHealthCheckOptions { ParallelChecks = false });

		var pending = healthCheck.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

		// The first check is waiting on the gate, and the second has not been started.
		started.Value.ShouldBe(1);

		gate.SetResult();
		var result = await pending.WaitAsync(TestBound);
		result.Status.ShouldBe(HealthStatus.Healthy);
		started.Value.ShouldBe(2);
	}

	private static TransportRegistry TwoGatedTransports(Task gate, Counter started)
	{
		var registry = new TransportRegistry();
		registry.RegisterTransport("first", new GatedAdapter("first", gate, started), "Custom", TransportLocality.Local);
		registry.RegisterTransport("second", new GatedAdapter("second", gate, started), "Custom", TransportLocality.Local);
		return registry;
	}

	private static object? StatusOf(Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult result, string transport)
	{
		var transports = result.Data["Transports"].ShouldBeOfType<Dictionary<string, object>>();
		return transports[transport].ShouldBeOfType<Dictionary<string, object>>()["Status"];
	}

	private sealed class Counter
	{
		private int _value;

		public int Value => Volatile.Read(ref _value);

		public void Increment() => Interlocked.Increment(ref _value);
	}

	/// <summary>A running transport whose quick health check completes only when its gate does.</summary>
	private sealed class GatedAdapter(string name, Task gate, Counter started) : ITransportAdapter, ITransportHealthChecker
	{
		public string Name { get; } = name;

		public string TransportType => "Custom";

		public bool IsRunning => true;

		public TransportHealthCheckCategory Categories => TransportHealthCheckCategory.All;

		public async Task<TransportHealthCheckResult> CheckQuickHealthAsync(CancellationToken cancellationToken = default)
		{
			started.Increment();

			// Deliberately not observing the token: a check that ignores cancellation must still be bounded.
			await gate.ConfigureAwait(false);
			return TransportHealthCheckResult.Healthy("OK", TransportHealthCheckCategory.Connectivity, TimeSpan.Zero);
		}

		public Task<TransportHealthCheckResult> CheckHealthAsync(
			TransportHealthCheckContext context,
			CancellationToken cancellationToken = default)
			=> CheckQuickHealthAsync(cancellationToken);

		public Task<TransportHealthMetrics> GetHealthMetricsAsync(CancellationToken cancellationToken = default)
			=> Task.FromResult(new TransportHealthMetrics(
				DateTimeOffset.UtcNow,
				TransportHealthStatus.Healthy,
				consecutiveFailures: 0,
				totalChecks: 1,
				successRate: 1.0,
				averageCheckDuration: TimeSpan.Zero));

		public Task<IMessageResult> ReceiveAsync(object transportMessage, IDispatcher dispatcher, CancellationToken cancellationToken = default)
			=> Task.FromResult<IMessageResult>(null!);

		public Task SendAsync(IDispatchMessage message, string destination, IMessageContext context, CancellationToken cancellationToken = default)
			=> Task.CompletedTask;

		public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

		public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
	}
}
