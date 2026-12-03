// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using BenchmarkDotNet.Attributes;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Benchmarks.Diagnostics.Support;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Benchmarks.Diagnostics;

/// <summary>
/// Splits transport concurrency penalty into publish-only, receive-only, and combined paths.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(DiagnosticsBenchmarkConfig))]
public class TransportConcurrencyBreakdownBenchmarks
{
	private ServiceProvider? _provider;
	private IDispatcher? _dispatcher;
	private InMemoryTransportAdapter? _adapter;
	private IMessageContext? _messageContext;
	private TransportConcurrencyCommand _command = null!;

	[Params(256, 4096)]
	public int PayloadSizeBytes { get; set; }

	[Params(1, 2, 4, 8, 16)]
	public int Concurrency { get; set; }

	[GlobalSetup]
	public void GlobalSetup()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddBenchmarkDispatch();
		_ = services.AddTransient<IActionHandler<TransportConcurrencyCommand>, TransportConcurrencyCommandHandler>();

		_provider = services.BuildServiceProvider();
		_dispatcher = _provider.GetRequiredService<IDispatcher>();
		_adapter = new InMemoryTransportAdapter(
			NullLogger<InMemoryTransportAdapter>.Instance,
			new InMemoryTransportOptions { ChannelCapacity = 2048 });
		_adapter.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

		var payload = new string('x', PayloadSizeBytes);
		_command = new TransportConcurrencyCommand(payload);
		_messageContext = new MessageContext(_command, _provider!);
	}

	[IterationSetup]
	public void IterationSetup()
	{
		_adapter?.ClearSentMessages();
	}

	// Awaited write batches finish before this untimed cleanup can release their retained messages.
	[IterationCleanup(Targets = new[] { nameof(PublishPathConcurrent), nameof(PublishReceiveCombinedConcurrent) })]
	public void CleanupPublishIteration() => _adapter!.ClearSentMessages();

	[GlobalCleanup]
	public void GlobalCleanup()
	{
		if (_adapter is not null)
		{
			_adapter.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
			_adapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
		}

		_provider?.Dispose();
	}

	[InvocationCount(1, 1)]
	[Benchmark(Baseline = true, Description = "Transport publish path concurrent")]
	public async Task<int> PublishPathConcurrent()
	{
		var tasks = new Task[Concurrency];
		for (var i = 0; i < tasks.Length; i++)
		{
			tasks[i] = _adapter!.SendAsync(_command, "local", _messageContext!, CancellationToken.None);
		}

		await Task.WhenAll(tasks).ConfigureAwait(false);
		return _adapter!.SentMessages.Count;
	}

	[Benchmark(Description = "Transport receive path concurrent")]
	public async Task<int> ReceivePathConcurrent()
	{
		var tasks = new Task<IMessageResult>[Concurrency];
		for (var i = 0; i < tasks.Length; i++)
		{
			tasks[i] = _adapter!.ReceiveAsync(_command, _dispatcher!, CancellationToken.None);
		}

		var results = await Task.WhenAll(tasks).ConfigureAwait(false);
		return results.Count(static result => result.Succeeded);
	}

	[InvocationCount(1, 1)]
	[Benchmark(Description = "Transport publish+receive combined concurrent")]
	public async Task<int> PublishReceiveCombinedConcurrent()
	{
		var tasks = new Task<IMessageResult>[Concurrency];
		for (var i = 0; i < tasks.Length; i++)
		{
			tasks[i] = PublishThenReceiveAsync();
		}

		var results = await Task.WhenAll(tasks).ConfigureAwait(false);
		return results.Count(static result => result.Succeeded);
	}

	private async Task<IMessageResult> PublishThenReceiveAsync()
	{
		await _adapter!.SendAsync(_command, "local", _messageContext!, CancellationToken.None).ConfigureAwait(false);
		return await _adapter.ReceiveAsync(_command, _dispatcher!, CancellationToken.None).ConfigureAwait(false);
	}

	private sealed record TransportConcurrencyCommand(string Payload) : IDispatchAction;

	private sealed class TransportConcurrencyCommandHandler : IActionHandler<TransportConcurrencyCommand>
	{
		public ValueTask HandleAsync(TransportConcurrencyCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = action.Payload.Length;
			return ValueTask.CompletedTask;
		}
	}
}
