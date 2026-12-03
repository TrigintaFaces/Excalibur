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
/// In-process parity benchmarks: Dispatch vs Wolverine (InvokeAsync/local in-process only).
/// </summary>
/// <remarks>
/// Dispatch uses lean AddDispatch() (no cache/dedupe/outbox middleware).
/// The fixture compares disclosed configurations; APIs and result shapes differ.
/// Fresh context per invocation, with the fixture’s explicit cache warmup and freeze settings.
/// </remarks>
/// ComparativeBenchmarkConfig does not enable a memory diagnoser; its base-class results
/// provide no allocation measurement. The separately configured WarmPath subclass enables
/// memory diagnostics. Interpret its allocation results with that workload and configuration.
[Config(typeof(ComparativeBenchmarkConfig))]
public class WolverineInProcessComparisonBenchmarks
{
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

	[GlobalSetup]
	public async Task GlobalSetup()
	{
		WolverineInProcessCompletionTracker.Reset();

		// Setup Excalibur — lean default (no cache/dedupe/outbox)
		var dispatchServices = new ServiceCollection();
		_ = dispatchServices.AddLogging();
		_ = dispatchServices.AddDispatch();
		_ = dispatchServices.AddTransient<IActionHandler<WolverineInProcessDispatchCommand>, WolverineInProcessDispatchCommandHandler>();
		_ = dispatchServices.AddTransient<IEventHandler<WolverineInProcessDispatchEvent>, WolverineInProcessDispatchEventHandler1>();
		_ = dispatchServices.AddTransient<IEventHandler<WolverineInProcessDispatchEvent>, WolverineInProcessDispatchEventHandler2>();
		_ = dispatchServices.AddTransient<IActionHandler<WolverineInProcessDispatchQuery, int>, WolverineInProcessDispatchQueryHandler>();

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
		_ = directDispatchServices.AddTransient<IActionHandler<WolverineInProcessDispatchCommand>, WolverineInProcessDispatchCommandHandler>();
		_ = directDispatchServices.AddTransient<IEventHandler<WolverineInProcessDispatchEvent>, WolverineInProcessDispatchEventHandler1>();
		_ = directDispatchServices.AddTransient<IEventHandler<WolverineInProcessDispatchEvent>, WolverineInProcessDispatchEventHandler2>();
		_ = directDispatchServices.AddTransient<IActionHandler<WolverineInProcessDispatchQuery, int>, WolverineInProcessDispatchQueryHandler>();

		_dispatchDirectServiceProvider = directDispatchServices.BuildServiceProvider();
		_contextLessDispatcher = _dispatchDirectServiceProvider.GetRequiredService<IDispatcher>();

		_wolverineHost = await Host.CreateDefaultBuilder()
			// Host.CreateDefaultBuilder installs Console, Debug and EventSource logging providers. The
			// Dispatch side of every comparison is a bare ServiceCollection with no provider, so leaving
			// these on measures Wolverine's logging pipeline against our silence — a per-message console
			// write inside the measured region, biasing the result in our favour. Clear them so both
			// sides log nothing and the comparison is of dispatch overhead.
			.ConfigureLogging(logging => logging.ClearProviders())
			.UseWolverine(opts =>
			{
				opts.Discovery.IncludeAssembly(typeof(WolverineInProcessComparisonBenchmarks).Assembly);
				opts.Discovery.IncludeType(typeof(WolverineInProcessCommandHandler));
				opts.Discovery.IncludeType(typeof(WolverineInProcessEventHandler1));
				opts.Discovery.IncludeType(typeof(WolverineInProcessEventHandler2));
				opts.Discovery.IncludeType(typeof(WolverineInProcessQueryHandler));
			})
			.StartAsync()
			.ConfigureAwait(false);

		_wolverineBus = _wolverineHost.Services.GetRequiredService<IMessageBus>();

		await VerifyFanOutCompletion().ConfigureAwait(false);

		// Warm and freeze Dispatch caches so benchmark reflects optimized production mode.
		WarmupAndFreezeDispatchCaches();
	}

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

		if (_wolverineHost is not null)
		{
			await _wolverineHost.StopAsync().ConfigureAwait(false);
			_wolverineHost.Dispose();
		}

		WolverineInProcessCompletionTracker.Reset();
	}

	// ============================================================================
	// Single Command
	// ============================================================================

	[Benchmark(Baseline = true, Description = "Dispatch (local): Single command")]
	public ValueTask<IMessageResult> Dispatch_SingleCommand()
	{
		var command = new WolverineInProcessDispatchCommand { Value = 42 };
		return DispatchWithFreshContextAsync(command);
	}

	[Benchmark(Description = "Dispatch (context-less 2-arg): Single command")]
	public ValueTask<IMessageResult> Dispatch_SingleCommand_UltraLocal()
	{
		var command = new WolverineInProcessDispatchCommand { Value = 42 };
		return _contextLessDispatcher!.DispatchAsync(command, CancellationToken.None);
	}

	[Benchmark(Description = "Wolverine (in-process): Single command InvokeAsync")]
	public Task Wolverine_SingleCommandInvoke()
	{
		var command = new WolverineInProcessCommand { Value = 42 };
		return _wolverineBus.InvokeAsync(command, CancellationToken.None);
	}

	// ============================================================================
	// Notification / Event Fan-Out
	// ============================================================================

	[Benchmark(Description = "Dispatch (local): Notification to 2 handlers")]
	public ValueTask<IMessageResult> Dispatch_NotificationTwoHandlers()
	{
		var evt = new WolverineInProcessDispatchEvent { Message = "test" };
		return DispatchWithFreshContextAsync(evt);
	}

	/// <summary>
	/// Invokes a notification configured with two Wolverine handlers.
	/// </summary>
	/// <returns>The task returned by Wolverine InvokeAsync.</returns>
	/// <remarks>
	/// The earlier <c>PublishAsync</c> plus completion-tracker workload used a local queue.
	/// Its results are historical and are not interchangeable with this <c>InvokeAsync</c> row.
	/// Neither workload isolates a single scheduling or dispatch component.
	/// The fixture registers two non-sticky handlers and invokes the notification with InvokeAsync;
	/// startup requires two completion signals via <see cref="VerifyFanOutCompletion"/>, without proving thread affinity or distinct handler identities.
	/// </remarks>
	[Benchmark(Description = "Wolverine (in-process): Notification to 2 handlers (InvokeAsync)")]
	public Task Wolverine_NotificationTwoHandlers()
	{
		var evt = new WolverineInProcessEvent
		{
			Message = "test",
			BenchmarkId = Guid.Empty,
		};

		return _wolverineBus.InvokeAsync(evt);
	}

	// ============================================================================
	// Query with Return Value
	// ============================================================================

	[Benchmark(Description = "Dispatch (local): Query with return")]
	public ValueTask<MessageResult<int>> Dispatch_QueryWithReturn()
	{
		var query = new WolverineInProcessDispatchQuery { Id = 123 };
		return DispatchWithFreshContextTypedAsync<WolverineInProcessDispatchQuery, int>(query);
	}

	[Benchmark(Description = "Wolverine (in-process): Query with return InvokeAsync")]
	public Task<int> Wolverine_QueryWithReturn()
	{
		var query = new WolverineInProcessQuery { Id = 123 };
		return _wolverineBus.InvokeAsync<int>(query, CancellationToken.None);
	}

	// ============================================================================
	// Concurrent Commands
	// ============================================================================

	[Benchmark(Description = "Dispatch (local): 10 concurrent commands")]
	public Task Dispatch_ConcurrentCommands10()
	{
		var tasks = new Task<IMessageResult>[10];
		for (int i = 0; i < 10; i++)
		{
			tasks[i] = DispatchWithFreshContextAsync(
				new WolverineInProcessDispatchCommand { Value = i }).AsTask();
		}

		return Task.WhenAll(tasks);
	}

	[Benchmark(Description = "Wolverine (in-process): 10 concurrent commands")]
	public Task Wolverine_ConcurrentCommands10()
	{
		var tasks = new List<Task>(10);
		for (int i = 0; i < 10; i++)
		{
			tasks.Add(_wolverineBus.InvokeAsync(new WolverineInProcessCommand { Value = i }, CancellationToken.None));
		}

		return Task.WhenAll(tasks);
	}

	[Benchmark(Description = "Dispatch (local): 100 concurrent commands")]
	public Task Dispatch_ConcurrentCommands100()
	{
		var tasks = new Task<IMessageResult>[100];
		for (int i = 0; i < 100; i++)
		{
			tasks[i] = DispatchWithFreshContextAsync(
				new WolverineInProcessDispatchCommand { Value = i }).AsTask();
		}

		return Task.WhenAll(tasks);
	}

	[Benchmark(Description = "Wolverine (in-process): 100 concurrent commands")]
	public Task Wolverine_ConcurrentCommands100()
	{
		var tasks = new List<Task>(100);
		for (int i = 0; i < 100; i++)
		{
			tasks.Add(_wolverineBus.InvokeAsync(new WolverineInProcessCommand { Value = i }, CancellationToken.None));
		}

		return Task.WhenAll(tasks);
	}

	// ============================================================================
	// Helper Methods
	// ============================================================================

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
		var bothHandlersSignalled = WolverineInProcessCompletionTracker.Register(probeId, expectedSignals: 2);
		try
		{
			await BenchmarkCompletionGuard.VerifyCompletedAsync(
				_wolverineBus!.InvokeAsync(new WolverineInProcessEvent { Message = "fanout-probe", BenchmarkId = probeId }),
				bothHandlersSignalled).ConfigureAwait(false);
		}
		finally
		{
			WolverineInProcessCompletionTracker.Reset();
		}
	}

	private void WarmupAndFreezeDispatchCaches()
	{
		_ = DispatchWithFreshContextAsync(new WolverineInProcessDispatchCommand { Value = 1 })
			.GetAwaiter().GetResult();
		_ = DispatchWithFreshContextAsync(new WolverineInProcessDispatchEvent { Message = "warmup" })
			.GetAwaiter().GetResult();

		if (_contextLessDispatcher is not null)
		{
			_ = _contextLessDispatcher.DispatchAsync(new WolverineInProcessDispatchCommand { Value = 1 }, CancellationToken.None)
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

#pragma warning disable SA1402 // File may only contain a single type

public record WolverineInProcessDispatchCommand : IDispatchAction
{
	public int Value { get; init; }
}

public class WolverineInProcessDispatchCommandHandler : IActionHandler<WolverineInProcessDispatchCommand>
{
	public ValueTask HandleAsync(WolverineInProcessDispatchCommand message, IMessageContext context, CancellationToken cancellationToken)
	{
		_ = message.Value * 2;
		return ValueTask.CompletedTask;
	}
}

public record WolverineInProcessDispatchEvent : IDispatchEvent
{
	public string Message { get; init; } = string.Empty;
}

public class WolverineInProcessDispatchEventHandler1 : IEventHandler<WolverineInProcessDispatchEvent>
{
	public ValueTask HandleAsync(WolverineInProcessDispatchEvent message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public class WolverineInProcessDispatchEventHandler2 : IEventHandler<WolverineInProcessDispatchEvent>
{
	public ValueTask HandleAsync(WolverineInProcessDispatchEvent message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public record WolverineInProcessDispatchQuery : IDispatchAction<int>
{
	public int Id { get; init; }
}

public class WolverineInProcessDispatchQueryHandler : IActionHandler<WolverineInProcessDispatchQuery, int>
{
	public ValueTask<int> HandleAsync(WolverineInProcessDispatchQuery message, IMessageContext context, CancellationToken cancellationToken)
		=> ValueTask.FromResult(message.Id * 2);
}

public record WolverineInProcessCommand
{
	public int Value { get; set; }
}

public static class WolverineInProcessCommandHandler
{
	public static Task Handle(WolverineInProcessCommand command, CancellationToken cancellationToken)
	{
		_ = command.Value * 2;
		return Task.CompletedTask;
	}
}

public record WolverineInProcessEvent
{
	public string Message { get; set; } = string.Empty;
	public Guid BenchmarkId { get; set; }
}

public static class WolverineInProcessEventHandler1
{
	public static Task Handle(WolverineInProcessEvent evt, CancellationToken cancellationToken)
	{
		WolverineInProcessCompletionTracker.Signal(evt.BenchmarkId);
		return Task.CompletedTask;
	}
}

public static class WolverineInProcessEventHandler2
{
	public static Task Handle(WolverineInProcessEvent evt, CancellationToken cancellationToken)
	{
		WolverineInProcessCompletionTracker.Signal(evt.BenchmarkId);
		return Task.CompletedTask;
	}
}

public record WolverineInProcessQuery
{
	public int Id { get; set; }
}

public static class WolverineInProcessQueryHandler
{
	public static Task<int> Handle(WolverineInProcessQuery query, CancellationToken cancellationToken)
		=> Task.FromResult(query.Id * 2);
}

internal static class WolverineInProcessCompletionTracker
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
