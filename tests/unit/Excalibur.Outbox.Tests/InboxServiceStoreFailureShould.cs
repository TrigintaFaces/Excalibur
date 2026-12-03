// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Outbox.Health;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// What the inbox background service does when its store fails during a drain, through a real generic host with
/// the default background-service exception behaviour and the service as <c>AddInboxHostedService</c> registers
/// it. A failed drain is logged with its exception, followed by a wait, and tried again; it does not stop the
/// host. The wait is measured on a clock the arm controls, so nothing here sleeps to observe it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class InboxServiceStoreFailureShould
{
	private static readonly TimeSpan Backoff = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

	[Fact]
	public async Task KeepTheHostRunning_AndDrainOnTheNextAttempt_WhenTheStoreFailsOnceAndRecovers()
	{
		var handled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		var harness = new Harness(read => read switch
		{
			1 => throw new InvalidOperationException("the store did not answer"),
			2 => [new InboxEntry("recovered", "OrderHandler", "OrderPlaced", [1, 2, 3], new Dictionary<string, object>(StringComparer.Ordinal)) { Status = InboxStatus.Failed }],
			_ => [],
		});
		A.CallTo(harness.Store).Invokes(call =>
		{
			if (call.Method.Name != nameof(IInboxStoreAdmin.GetAllTenantsFailedEntriesAsync) && call.Arguments.Contains("recovered"))
			{
				_ = handled.TrySetResult(call.Method.Name);
			}
		});
		harness.ConfigureRead();
		using var host = harness.Build();
		await host.StartAsync(CancellationToken.None);

		// The first drain fails; the service is then waiting, and the host is still up.
		await harness.BackoffAsync();
		harness.Stopping.IsCancellationRequested.ShouldBeFalse("one failed read must not stop the application");

		// Liveness: once the wait has elapsed the next drain reads again, and the entry it is given reaches the
		// store's bookkeeping, which only a drain that actually ran its consumer can cause.
		harness.Time.Advance(Backoff);
		(await handled.Task.WaitAsync(Patience)).ShouldNotBeNullOrEmpty();
		harness.Reads.ShouldBeGreaterThanOrEqualTo(2);
		harness.Stopping.IsCancellationRequested.ShouldBeFalse();

		// The service runs one drain to completion and then ends, as it did before: the retry is of a drain that
		// failed, not a poll. The host is still running when it has.
		var service = host.Services.GetServices<IHostedService>().OfType<InboxService>().Single();
		await service.ExecuteTask!.WaitAsync(Patience);
		harness.Failures.Count.ShouldBe(1, "only the first drain failed");
		harness.Stopping.IsCancellationRequested.ShouldBeFalse();

		await host.StopAsync(CancellationToken.None);
	}

	[Fact]
	public async Task KeepTheHostRunning_LogEachFailure_AndWaitBetweenAttempts_WhenTheStoreAlwaysFails()
	{
		var harness = new Harness(static _ => throw new InvalidOperationException("the store did not answer"));
		harness.ConfigureRead();
		using var host = harness.Build();
		await host.StartAsync(CancellationToken.None);

		for (var attempt = 1; attempt <= 3; attempt++)
		{
			// The service is waiting after its failed attempt. Until the whole wait has elapsed on its clock it
			// does not read again, however long this arm takes to look: that is the bound on a hot loop.
			await harness.BackoffAsync();
			harness.Reads.ShouldBe(attempt);
			harness.Time.Advance(Backoff - TimeSpan.FromMilliseconds(1));
			harness.Reads.ShouldBe(attempt, "an attempt before the wait has elapsed is the hot loop");
			harness.Failures.Count.ShouldBe(attempt, "each failed drain is logged once");
			harness.Stopping.IsCancellationRequested.ShouldBeFalse("a store that keeps failing must not stop the application");
			harness.Time.Advance(TimeSpan.FromMilliseconds(1));
		}

		await harness.BackoffAsync();
		harness.Reads.ShouldBe(4);
		harness.Failures.ShouldAllBe(static failure => failure is InvalidOperationException && failure.Message == "the store did not answer");

		// Health: the service is running and has done nothing, and says so. A failed drain is not activity, so
		// the inbox health check does not go on reporting healthy while every drain fails.
		harness.Health.IsRunning.ShouldBeTrue();
		harness.Health.TotalCycles.ShouldBe(0);
		var check = new InboxHealthCheck(
			harness.Health,
			Options.Create(new InboxHealthCheckOptions { DegradedInactivityTimeout = TimeSpan.Zero, UnhealthyInactivityTimeout = TimeSpan.Zero }));
		(await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None)).Status.ShouldBe(HealthStatus.Unhealthy);

		await host.StopAsync(CancellationToken.None);
	}

	[Fact]
	public async Task StopPromptly_WhenTheHostStopsDuringTheWait()
	{
		var harness = new Harness(static _ => throw new InvalidOperationException("the store did not answer"));
		harness.ConfigureRead();
		using var host = harness.Build();
		await host.StartAsync(CancellationToken.None);
		await harness.BackoffAsync();

		// The clock is never advanced, so the wait can only end by cancellation.
		var service = host.Services.GetServices<IHostedService>().OfType<InboxService>().Single();
		await host.StopAsync(CancellationToken.None).WaitAsync(Patience);

		service.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue("cancellation ends the service; it is not a failure");
		harness.Reads.ShouldBe(1);
	}

	private sealed class Harness(Func<int, IEnumerable<InboxEntry>> read)
	{
		private int _reads;

		public IInboxStore Store { get; } = A.Fake<IInboxStore>(static options => options.Implements<IInboxStoreAdmin>());

		public BackoffSignallingTime Time { get; } = new();

		public BackgroundServiceHealthState Health { get; } = new();

		public ConcurrentQueue<Exception> Failures { get; } = new();

		public CancellationToken Stopping { get; private set; }

		public int Reads => Volatile.Read(ref _reads);

		// Waits until the service is waiting to try again. Fails at once, and says why, if the application stops instead.
		public async Task BackoffAsync()
		{
			var backoff = Time.BackoffStarted;
			var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			using var registration = Stopping.Register(() => stopped.TrySetResult());
			var first = await Task.WhenAny(backoff, stopped.Task).WaitAsync(Patience);
			first.ShouldBeSameAs(backoff, "the application stopped instead of waiting to try the drain again");
		}

		// Configured after any catch-all rule a test adds, so that this rule is the one that answers the read.
		public void ConfigureRead() =>
			A.CallTo(() => ((IInboxStoreAdmin)Store).GetAllTenantsFailedEntriesAsync(A<int>._, A<DateTimeOffset?>._, A<int>._, A<CancellationToken>._))
				.ReturnsLazily(() => new ValueTask<IEnumerable<InboxEntry>>(read(Interlocked.Increment(ref _reads))));

		public IHost Build()
		{
			var builder = Host.CreateApplicationBuilder();
			_ = builder.Logging.ClearProviders().AddProvider(new FailureLog(Failures));
			_ = builder.Services
				.AddSingleton<TimeProvider>(Time)
				.AddSingleton(Health)
				.AddSingleton(Store)
				.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance)
				.AddInboxHostedService();
			var host = builder.Build();
			Stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
			return host;
		}
	}

	// A controllable clock that reports each time something starts waiting for the service's backoff on it.
	private sealed class BackoffSignallingTime : FakeTimeProvider
	{
		private readonly global::System.Threading.Channels.Channel<bool> _started = global::System.Threading.Channels.Channel.CreateUnbounded<bool>();

		public Task BackoffStarted => _started.Reader.ReadAsync().AsTask();

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			var timer = base.CreateTimer(callback, state, dueTime, period);
			if (dueTime == Backoff)
			{
				_ = _started.Writer.TryWrite(true);
			}

			return timer;
		}
	}

	// Collects the exceptions the inbox service logs, and nothing else.
	private sealed class FailureLog(ConcurrentQueue<Exception> failures) : ILoggerProvider, ILogger
	{
		private bool _service;

		public ILogger CreateLogger(string categoryName) =>
			categoryName == typeof(InboxService).FullName ? new FailureLog(failures) { _service = true } : this;

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => _service && logLevel >= LogLevel.Error;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (_service && logLevel >= LogLevel.Error && exception is not null)
			{
				failures.Enqueue(exception);
			}
		}

		public void Dispose()
		{
		}
	}
}
