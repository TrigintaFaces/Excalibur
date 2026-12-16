// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>Stops new operations, cancels entered work, and drains its method bodies.</summary>
internal sealed partial class KafkaReceiveLifetime : IAsyncDisposable
{
	private readonly Lock _gate = new();
	private readonly CancellationTokenSource _stop = new();
	private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly ILogger _logger;
	private readonly string _source;
	private TaskCompletionSource? _completion;
	private int _active;

	public KafkaReceiveLifetime(ILogger logger, string source)
	{
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_source = source ?? throw new ArgumentNullException(nameof(source));
		StoppingToken = _stop.Token;
	}

	public CancellationToken StoppingToken { get; }

	public IDisposable Enter()
	{
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_completion is not null, this);
			var operation = new Operation(this);
			_active++;
			return operation;
		}
	}

	public Task StopAsync()
	{
		TaskCompletionSource completion;
		bool drained;
		lock (_gate)
		{
			if (_completion is not null)
			{
				return _completion.Task;
			}

			completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_completion = completion;
			drained = _active == 0;
		}

		if (drained)
		{
			_drained.TrySetResult();
		}

		// Neither cancellation callbacks nor an async continuation run under the registration gate.
		_ = CompleteStopAsync(completion);
		return completion.Task;
	}

	public ValueTask DisposeAsync() => new(StopAsync());

	private async Task CompleteStopAsync(TaskCompletionSource completion)
	{
		try
		{
			try
			{
				await _stop.CancelAsync().ConfigureAwait(false);
			}
			catch (Exception exception)
			{
				try
				{
					LogCancellationFailed(_logger, _source, exception);
				}
				catch (Exception)
				{
					// A failing logger must not bypass draining or prevent the container's native cleanup.
				}
			}

			await _drained.Task.ConfigureAwait(false);
		}
		finally
		{
			_stop.Dispose();
			completion.TrySetResult();
		}
	}

	private void Exit()
	{
		bool drained;
		lock (_gate)
		{
			_active--;
			drained = _active == 0 && _completion is not null;
		}

		if (drained)
		{
			_drained.TrySetResult();
		}
	}

	private sealed class Operation(KafkaReceiveLifetime owner) : IDisposable
	{
		[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
			Justification = "The operation borrows its lifetime; releasing this registration calls Exit, while the adapter or session owns lifetime disposal.")]
		private KafkaReceiveLifetime? _owner = owner;

		public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Exit();
	}

	[LoggerMessage(KafkaEventId.ReceiveCancellationFailed, LogLevel.Error,
		"Kafka receive shutdown for {Source} observed a cancellation callback failure; entered operations are still drained.")]
	private static partial void LogCancellationFailed(ILogger logger, string source, Exception exception);
}
