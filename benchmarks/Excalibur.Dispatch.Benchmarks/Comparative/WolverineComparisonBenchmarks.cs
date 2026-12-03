// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using BenchmarkDotNet.Attributes;
using System.Collections.Concurrent;

using Excalibur.Dispatch.Benchmarks.Infrastructure;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Pipeline;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Wolverine;

using DispatchContext = Excalibur.Dispatch.IMessageContext;

namespace Excalibur.Dispatch.Benchmarks.Comparative;

#pragma warning disable CA1707 // Identifiers should not contain underscores - benchmark naming convention

/// <summary>
/// Comparative benchmarks: Excalibur vs Wolverine.
/// Measures relative performance for async messaging scenarios.
/// </summary>
/// <remarks>
/// Framework Versions:
/// - Excalibur: 1.0.0 (local build)
/// - Wolverine: 5.31.1
///
/// Dispatch uses lean AddDispatch() (no cache/dedupe/outbox middleware).
/// The fixture compares disclosed configurations; APIs and result shapes differ.
/// Fresh context per invocation, with the fixture’s explicit cache warmup and freeze settings.
/// </remarks>
/// ComparativeBenchmarkConfig does not enable a memory diagnoser; its base-class results
/// provide no allocation measurement. The separately configured WarmPath subclass enables
/// memory diagnostics. Interpret its allocation results with that workload and configuration.
[Config(typeof(ComparativeBenchmarkConfig))]
public class WolverineComparisonBenchmarks
{
	private static readonly TimeSpan QueueCompletionTimeout = TimeSpan.FromSeconds(5);

	// Excalibur infrastructure — standard (lean) path
	private IServiceProvider? _dispatchServiceProvider;
	private IDispatcher? _dispatcher;
	private IMessageContextFactory? _dispatchContextFactory;

	// Excalibur infrastructure — direct-local path (no middleware)
	private IServiceProvider? _dispatchDirectServiceProvider;
	private IDispatcher? _contextLessDispatcher;

	// Wolverine infrastructure
	private IHost? _wolverineHost;
	private IMessageBus? _wolverineBus;

	/// <summary>
	/// Initialize both Dispatch and Wolverine before benchmarks.
	/// </summary>
	[GlobalSetup]
	public async Task GlobalSetup()
	{
		WolverineBenchmarkCompletionTracker.Reset();

		// Setup Excalibur — lean default (no cache/dedupe/outbox)
		var dispatchServices = new ServiceCollection();
		_ = dispatchServices.AddLogging();
		_ = dispatchServices.AddDispatch();
		_ = dispatchServices.AddTransient<IActionHandler<WolverineTestCommand>, DispatchWolverineCommandHandler>();
		_ = dispatchServices.AddTransient<IEventHandler<WolverineTestEvent>, DispatchWolverineEventHandler1>();
		_ = dispatchServices.AddTransient<IEventHandler<WolverineTestEvent>, DispatchWolverineEventHandler2>();
		_ = dispatchServices.AddTransient<IActionHandler<WolverineTestQuery, int>, DispatchWolverineQueryHandler>();

		_dispatchServiceProvider = dispatchServices.BuildServiceProvider();
		_dispatcher = _dispatchServiceProvider.GetRequiredService<IDispatcher>();
		_dispatchContextFactory = _dispatchServiceProvider.GetRequiredService<IMessageContextFactory>();

		// Setup Excalibur — strict direct-local (no middleware, for ultra-local comparison)
		var directDispatchServices = new ServiceCollection();
		_ = directDispatchServices.AddLogging();
		_ = directDispatchServices.AddDispatch(builder =>
		{
			_ = builder.ConfigurePipeline("DirectLocal", pipeline => pipeline.UseProfile(DefaultPipelineProfiles.Direct));
			_ = builder.WithOptions(options =>
			{
				options.UseLightMode = true;
				options.Features.EnableMetrics = false;
				options.Features.EnableAuthorization = false;
				options.Features.ValidateMessageSchemas = false;
				options.Features.EnableVersioning = false;
				options.Features.EnableMultiTenancy = false;
				options.Features.EnableTransactions = false;
			});
		});
		_ = directDispatchServices.AddTransient<IActionHandler<WolverineTestCommand>, DispatchWolverineCommandHandler>();
		_ = directDispatchServices.AddTransient<IEventHandler<WolverineTestEvent>, DispatchWolverineEventHandler1>();
		_ = directDispatchServices.AddTransient<IEventHandler<WolverineTestEvent>, DispatchWolverineEventHandler2>();
		_ = directDispatchServices.AddTransient<IActionHandler<WolverineTestQuery, int>, DispatchWolverineQueryHandler>();

		_dispatchDirectServiceProvider = directDispatchServices.BuildServiceProvider();
		_contextLessDispatcher = _dispatchDirectServiceProvider.GetRequiredService<IDispatcher>();

		// Setup Wolverine (local bus only, no external transports)
		_wolverineHost = await Host.CreateDefaultBuilder()
			// Host.CreateDefaultBuilder installs Console, Debug and EventSource logging providers. The
			// Dispatch side of every comparison is a bare ServiceCollection with no provider, so leaving
			// these on measures Wolverine's logging pipeline against our silence — a per-message console
			// write inside the measured region, biasing the result in our favour. Clear them so both
			// sides log nothing and the comparison is of dispatch overhead.
			.ConfigureLogging(logging => logging.ClearProviders())
			.UseWolverine(opts =>
			{
				// Local bus only (no external transports for fair comparison)
				_ = opts.LocalQueueFor<WolverineCommandMessage>();
				_ = opts.LocalQueueFor<WolverineEventMessage>();
				_ = opts.LocalQueueFor<WolverineQueryMessage>();

				// Keep benchmark handler discovery deterministic across BDN worker processes.
				opts.Discovery.IncludeAssembly(typeof(WolverineComparisonBenchmarks).Assembly);
				opts.Discovery.IncludeType(typeof(WolverineCommandHandler));
				opts.Discovery.IncludeType(typeof(WolverineEventHandler));
				opts.Discovery.IncludeType(typeof(WolverineEventHandler2));
				opts.Discovery.IncludeType(typeof(WolverineQueryHandler));
			})
			.StartAsync();

		_wolverineBus = _wolverineHost.Services.GetRequiredService<IMessageBus>();

		await VerifyFanOutCompletion();

		// Warm and freeze Dispatch caches so benchmark reflects optimized production mode.
		WarmupAndFreezeDispatchCaches();
	}

	/// <summary>
	/// Requires two probe signals when invocation completion is observed, before timing.
	/// </summary>
	/// <remarks>
	/// This checks the signal count, not distinct handler identities, thread affinity or absence
	/// of queueing. The fixture runs in isolation because its completion tracker is shared.
	/// </remarks>
	private async Task VerifyFanOutCompletion()
	{
		var probeId = Guid.NewGuid();
		var bothHandlersSignalled = WolverineBenchmarkCompletionTracker.Register(probeId, expectedSignals: 2);
		try
		{
			await BenchmarkCompletionGuard.VerifyCompletedAsync(
				_wolverineBus!.InvokeAsync(new WolverineEventMessage { Message = "fanout-probe", BenchmarkId = probeId }),
				bothHandlersSignalled).ConfigureAwait(false);
		}
		finally
		{
			WolverineBenchmarkCompletionTracker.Reset();
		}
	}

	/// <summary>
	/// Cleanup after benchmarks.
	/// </summary>
	[GlobalCleanup]
	public async Task GlobalCleanup()
	{
		if (_dispatchServiceProvider is IDisposable dispatchDisposable)
		{
			dispatchDisposable.Dispose();
		}

		if (_dispatchDirectServiceProvider is IDisposable directDisposable)
		{
			directDisposable.Dispose();
		}

		if (_wolverineHost != null)
		{
			await _wolverineHost.StopAsync();
			_wolverineHost.Dispose();
		}

		WolverineBenchmarkCompletionTracker.Reset();
	}

	// ============================================================================
	// CATEGORY 1: Command Handler Invocation
	// ============================================================================

	/// <summary>
	/// Baseline: Excalibur.Dispatch single command handler invocation (standard path).
	/// </summary>
	[Benchmark(Baseline = true, Description = "Dispatch: Single command")]
	public ValueTask<IMessageResult> Dispatch_SingleCommand()
	{
		var command = new WolverineTestCommand { Value = 42 };
		return DispatchWithFreshContextAsync(command);
	}

	/// <summary>
	/// Excalibur.Dispatch configured DirectLocal profile using the two-argument dispatch overload.
	/// Measure this configuration separately from the standard path.
	/// </summary>
	[Benchmark(Description = "Dispatch: Single command (context-less 2-arg)")]
	public ValueTask<IMessageResult> Dispatch_SingleCommand_UltraLocal()
	{
		var command = new WolverineTestCommand { Value = 42 };
		return _contextLessDispatcher!.DispatchAsync(command, CancellationToken.None);
	}

	/// <summary>
	/// Wolverine: Single command invocation (InvokeAsync - in-process execution).
	/// </summary>
	[Benchmark(Description = "Wolverine: Single command (InvokeAsync)")]
	public Task Wolverine_SingleCommandInvoke()
	{
		var command = new WolverineCommandMessage { Value = 42 };
		return _wolverineBus.InvokeAsync(command, CancellationToken.None);
	}

	/// <summary>
	/// Wolverine: Single command via local queue (SendAsync - queued execution).
	/// </summary>
	[Benchmark(Description = "Wolverine: Single command (SendAsync)")]
	public async Task Wolverine_SingleCommandSend()
	{
		var benchmarkId = Guid.NewGuid();
		var completionTask = WolverineBenchmarkCompletionTracker.Register(benchmarkId, expectedSignals: 1);
		var command = new WolverineCommandMessage
		{
			Value = 42,
			BenchmarkId = benchmarkId,
		};
		await _wolverineBus.SendAsync(command);
		await completionTask.WaitAsync(QueueCompletionTimeout);
	}

	// ============================================================================
	// CATEGORY 2: Event Broadcasting
	// ============================================================================

	/// <summary>
	/// Baseline: Excalibur.Dispatch event to multiple handlers (1 event → 2 handlers).
	/// </summary>
	[Benchmark(Description = "Dispatch: Event to 2 handlers")]
	public ValueTask<IMessageResult> Dispatch_EventMultipleHandlers()
	{
		var @event = new WolverineTestEvent { Message = "test" };
		return DispatchWithFreshContextAsync(@event);
	}

	/// <summary>
	/// Wolverine: InvokeAsync event with two configured handlers.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The previously published 53.7x comparison used <c>PublishAsync</c> plus a completion tracker.
	/// That queue-based workload differs from the current <c>InvokeAsync</c> row and does not
	/// isolate the cost of a particular scheduling or dispatch component.
	/// </para>
	/// <para>
	/// This row uses <c>InvokeAsync</c> with two non-sticky handler registrations. The setup
	/// completion check does not establish thread affinity, absence of queueing or distinct
	/// handler identities; those properties must not be inferred from its two anonymous signals.
	/// </para>
	/// <para>
	/// Two completion signals are required once at startup by
	/// <see cref="VerifyFanOutCompletion"/>. Missing completion signals invalidate the comparison;
	/// their timing effect is not assumed.
	/// </para>
	/// </remarks>
	[Benchmark(Description = "Wolverine: Event to 2 handlers (InvokeAsync)")]
	public Task Wolverine_EventPublish()
	{
		var @event = new WolverineEventMessage
		{
			Message = "test",
			BenchmarkId = Guid.Empty,
		};
		return _wolverineBus.InvokeAsync(@event);
	}

	// ============================================================================
	// CATEGORY 3: Concurrent Operations
	// ============================================================================

	/// <summary>
	/// Baseline: Excalibur.Dispatch 10 concurrent commands.
	/// </summary>
	[Benchmark(Description = "Dispatch: 10 concurrent commands")]
	public Task Dispatch_ConcurrentCommands10()
	{
		var tasks = new Task<IMessageResult>[10];
		for (int i = 0; i < 10; i++)
		{
			var command = new WolverineTestCommand { Value = i };
			tasks[i] = DispatchWithFreshContextAsync(command).AsTask();
		}

		return Task.WhenAll(tasks);
	}

	/// <summary>
	/// Wolverine: 10 concurrent commands (InvokeAsync).
	/// </summary>
	[Benchmark(Description = "Wolverine: 10 concurrent commands")]
	public Task Wolverine_ConcurrentCommands10()
	{
		var tasks = new List<Task>(10);
		for (int i = 0; i < 10; i++)
		{
			var command = new WolverineCommandMessage { Value = i };
			tasks.Add(_wolverineBus.InvokeAsync(command, CancellationToken.None));
		}

		return Task.WhenAll(tasks);
	}

	// ============================================================================
	// CATEGORY 4: Query / Return Value
	// ============================================================================

	/// <summary>
	/// Baseline: Excalibur.Dispatch query with return value.
	/// </summary>
	[Benchmark(Description = "Dispatch: Query with return value")]
	public ValueTask<MessageResult<int>> Dispatch_QueryWithReturnValue()
	{
		var query = new WolverineTestQuery { Id = 123 };
		return DispatchWithFreshContextTypedAsync<WolverineTestQuery, int>(query);
	}

	/// <summary>
	/// Wolverine: Query with return value (InvokeAsync with response).
	/// </summary>
	[Benchmark(Description = "Wolverine: Query with return value")]
	public Task<int> Wolverine_QueryWithReturnValue()
	{
		var query = new WolverineQueryMessage { Id = 123 };
		return _wolverineBus.InvokeAsync<int>(query, CancellationToken.None);
	}

	// ============================================================================
	// CATEGORY 5: High Concurrency
	// ============================================================================

	/// <summary>
	/// Baseline: Excalibur.Dispatch 100 concurrent commands.
	/// </summary>
	[Benchmark(Description = "Dispatch: 100 concurrent commands")]
	public Task Dispatch_ConcurrentCommands100()
	{
		var tasks = new Task<IMessageResult>[100];
		for (int i = 0; i < 100; i++)
		{
			var command = new WolverineTestCommand { Value = i };
			tasks[i] = DispatchWithFreshContextAsync(command).AsTask();
		}

		return Task.WhenAll(tasks);
	}

	/// <summary>
	/// Wolverine: 100 concurrent commands (InvokeAsync).
	/// </summary>
	[Benchmark(Description = "Wolverine: 100 concurrent commands")]
	public Task Wolverine_ConcurrentCommands100()
	{
		var tasks = new List<Task>(100);
		for (int i = 0; i < 100; i++)
		{
			var command = new WolverineCommandMessage { Value = i };
			tasks.Add(_wolverineBus.InvokeAsync(command, CancellationToken.None));
		}

		return Task.WhenAll(tasks);
	}

	/// <summary>
	/// Baseline: Excalibur.Dispatch batch queries (10 queries).
	/// </summary>
	[Benchmark(Description = "Dispatch: Batch queries (10)")]
	public Task Dispatch_BatchQueries10()
	{
		var tasks = new Task<MessageResult<int>>[10];
		for (int i = 0; i < 10; i++)
		{
			var query = new WolverineTestQuery { Id = i };
			tasks[i] = DispatchWithFreshContextTypedAsync<WolverineTestQuery, int>(query).AsTask();
		}

		return Task.WhenAll(tasks);
	}

	/// <summary>
	/// Wolverine: Batch queries (10 queries).
	/// </summary>
	[Benchmark(Description = "Wolverine: Batch queries (10)")]
	public Task Wolverine_BatchQueries10()
	{
		var tasks = new List<Task<int>>(10);
		for (int i = 0; i < 10; i++)
		{
			var query = new WolverineQueryMessage { Id = i };
			tasks.Add(_wolverineBus.InvokeAsync<int>(query, CancellationToken.None));
		}

		return Task.WhenAll(tasks);
	}

	// ============================================================================
	// Helper Methods
	// ============================================================================

	private void WarmupAndFreezeDispatchCaches()
	{
		_ = DispatchWithFreshContextAsync(new WolverineTestCommand { Value = 1 })
			.GetAwaiter().GetResult();
		_ = DispatchWithFreshContextAsync(new WolverineTestEvent { Message = "warmup" })
			.GetAwaiter().GetResult();

		if (_contextLessDispatcher is not null)
		{
			_ = _contextLessDispatcher.DispatchAsync(new WolverineTestCommand { Value = 1 }, CancellationToken.None)
				.GetAwaiter().GetResult();
		}

		HandlerInvoker.FreezeCache();
		HandlerInvokerRegistry.FreezeCache();
		HandlerActivator.FreezeCache();
		FinalDispatchHandler.FreezeResultFactoryCache();
	}

	// Deliberately NOT async, and neither are the single-call benchmark methods that use it. An async
	// frame whose result is a non-null reference allocates a Task<T> (AsyncTaskMethodBuilder<T> only
	// caches the default-result task), so an async helper plus an async benchmark body charged the
	// Dispatch arm ~144 B that a competitor arm returning its own library Task never paid. Returning
	// the dispatcher's own Task preserves fresh-context-per-invocation while keeping the harness frame
	// count at zero for every arm, so the allocation column measures the library, not the harness.
	private ValueTask<IMessageResult> DispatchWithFreshContextAsync<TMessage>(TMessage message)
		where TMessage : IDispatchMessage
	{
		return FreshContextBenchmarkDispatch.DispatchAsync<TMessage>(_dispatcher, _dispatchContextFactory, message);
	}

	// Deliberately NOT async, and neither are the single-call benchmark methods that use it. An async
	// frame whose result is a non-null reference allocates a Task<T> (AsyncTaskMethodBuilder<T> only
	// caches the default-result task), so an async helper plus an async benchmark body charged the
	// Dispatch arm ~144 B that a competitor arm returning its own library Task never paid. Returning
	// the dispatcher's own Task preserves fresh-context-per-invocation while keeping the harness frame
	// count at zero for every arm, so the allocation column measures the library, not the harness.
	private ValueTask<MessageResult<TResponse>> DispatchWithFreshContextTypedAsync<TMessage, TResponse>(TMessage message)
		where TMessage : IDispatchAction<TResponse>
	{
		return FreshContextBenchmarkDispatch.DispatchAsync<TMessage, TResponse>(_dispatcher, _dispatchContextFactory, message);
	}

}

// ============================================================================
// Test Messages and Handlers (Excalibur)
// ============================================================================

#pragma warning disable SA1402 // File may only contain a single type

/// <summary>
/// Test command for Dispatch/Wolverine comparison benchmarks.
/// </summary>
public record WolverineTestCommand : IDispatchAction
{
	public int Value { get; init; }
}

/// <summary>
/// Handler for WolverineTestCommand (Dispatch).
/// </summary>
public class DispatchWolverineCommandHandler : IActionHandler<WolverineTestCommand>
{
	public ValueTask HandleAsync(WolverineTestCommand message, IMessageContext context, CancellationToken cancellationToken)
	{
		// Simulate minimal processing
		_ = message.Value * 2;
		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Test event for Dispatch/Wolverine comparison benchmarks.
/// </summary>
public record WolverineTestEvent : IDispatchEvent
{
	public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Handler 1 for WolverineTestEvent (Dispatch).
/// </summary>
public class DispatchWolverineEventHandler1 : IEventHandler<WolverineTestEvent>
{
	public ValueTask HandleAsync(WolverineTestEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		// Simulate minimal processing
		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handler 2 for WolverineTestEvent (Dispatch).
/// </summary>
public class DispatchWolverineEventHandler2 : IEventHandler<WolverineTestEvent>
{
	public ValueTask HandleAsync(WolverineTestEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		// Simulate minimal processing
		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Test query for Dispatch/Wolverine comparison benchmarks.
/// </summary>
public record WolverineTestQuery : IDispatchAction<int>
{
	public int Id { get; init; }
}

/// <summary>
/// Handler for WolverineTestQuery (Dispatch).
/// </summary>
public class DispatchWolverineQueryHandler : IActionHandler<WolverineTestQuery, int>
{
	public ValueTask<int> HandleAsync(WolverineTestQuery message, IMessageContext context, CancellationToken cancellationToken)
	{
		// Simulate query processing
		var result = message.Id * 2;
		return ValueTask.FromResult(result);
	}
}

// ============================================================================
// Test Messages and Handlers (Wolverine)
// ============================================================================

/// <summary>
/// Test command message for Wolverine benchmarks.
/// </summary>
public record WolverineCommandMessage
{
	public int Value { get; set; }
	public Guid BenchmarkId { get; set; }
}

/// <summary>
/// Wolverine handler for WolverineCommandMessage (convention-based, auto-discovered).
/// </summary>
public static class WolverineCommandHandler
{
	public static Task Handle(WolverineCommandMessage command, CancellationToken cancellationToken)
	{
		// Simulate minimal processing (same as Dispatch)
		_ = command.Value * 2;
		WolverineBenchmarkCompletionTracker.Signal(command.BenchmarkId);
		return Task.CompletedTask;
	}
}

/// <summary>
/// Test event message for Wolverine benchmarks.
/// </summary>
public record WolverineEventMessage
{
	public string Message { get; set; } = string.Empty;
	public Guid BenchmarkId { get; set; }
}

/// <summary>
/// Wolverine handler for WolverineEventMessage (convention-based, auto-discovered).
/// </summary>
public static class WolverineEventHandler
{
	public static Task Handle(WolverineEventMessage @event, CancellationToken cancellationToken)
	{
		// Simulate minimal processing (same as Dispatch)
		WolverineBenchmarkCompletionTracker.Signal(@event.BenchmarkId);
		return Task.CompletedTask;
	}
}

/// <summary>
/// Second Wolverine handler for WolverineEventMessage to match Dispatch 2-handler fan-out.
/// </summary>
public static class WolverineEventHandler2
{
	public static Task Handle(WolverineEventMessage @event, CancellationToken cancellationToken)
	{
		// Simulate minimal processing (same as Dispatch)
		WolverineBenchmarkCompletionTracker.Signal(@event.BenchmarkId);
		return Task.CompletedTask;
	}
}

/// <summary>
/// Test query message for Wolverine benchmarks.
/// </summary>
public record WolverineQueryMessage
{
	public int Id { get; set; }
}

/// <summary>
/// Wolverine handler for WolverineQueryMessage with return value (convention-based, auto-discovered).
/// </summary>
public static class WolverineQueryHandler
{
	public static Task<int> Handle(WolverineQueryMessage query, CancellationToken cancellationToken)
	{
		// Simulate query processing (same as Dispatch)
		return Task.FromResult(query.Id * 2);
	}
}

internal static class WolverineBenchmarkCompletionTracker
{
	private sealed class PendingCompletion
	{
		private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _remainingSignals;

		public PendingCompletion(int expectedSignals)
		{
			_remainingSignals = expectedSignals;
		}

		public Task CompletionTask => _completion.Task;

		public bool Signal()
		{
			if (Interlocked.Decrement(ref _remainingSignals) <= 0)
			{
				_ = _completion.TrySetResult(true);
				return true;
			}

			return false;
		}
	}

	private static readonly ConcurrentDictionary<Guid, PendingCompletion> Pending = new();

	public static Task Register(Guid benchmarkId, int expectedSignals)
	{
		var pending = new PendingCompletion(expectedSignals);
		if (!Pending.TryAdd(benchmarkId, pending))
		{
			throw new InvalidOperationException($"Duplicate benchmark completion id '{benchmarkId}'.");
		}

		return pending.CompletionTask;
	}

	public static void Signal(Guid benchmarkId)
	{
		if (benchmarkId == Guid.Empty)
		{
			return;
		}

		if (Pending.TryGetValue(benchmarkId, out var pending))
		{
			if (pending.Signal())
			{
				_ = Pending.TryRemove(benchmarkId, out _);
			}
		}
	}

	public static void Reset()
	{
		Pending.Clear();
	}
}

#pragma warning restore SA1402 // File may only contain a single type
