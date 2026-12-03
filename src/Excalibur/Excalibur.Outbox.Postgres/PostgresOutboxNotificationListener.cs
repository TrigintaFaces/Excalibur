// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Outbox;
using Excalibur.Outbox.Postgres.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// Holds one dedicated connection that <c>LISTEN</c>s on <see cref="PostgresOutboxStoreOptions.NotificationChannel"/>
/// and wakes this host's outbox drain on every notification. Polling stays the recovery path: on connection loss
/// the listener reconnects with capped exponential backoff and wakes the drain once after each (re)subscribe, so a
/// stage committed while it was not listening waits at most until then, and never longer than one polling interval.
/// </summary>
internal sealed partial class PostgresOutboxNotificationListener : BackgroundService
{
	private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

	private readonly IServiceProvider _services;
	private readonly IOptions<PostgresOutboxStoreOptions> _options;
	private readonly ILogger<PostgresOutboxNotificationListener> _logger;
	private readonly OutboxDispatchSignal? _signal;
	private readonly TimeProvider _timeProvider;

	public PostgresOutboxNotificationListener(
		IServiceProvider services,
		IOptions<PostgresOutboxStoreOptions> options,
		ILogger<PostgresOutboxNotificationListener> logger,
		OutboxDispatchSignal? signal = null,
		TimeProvider? timeProvider = null)
	{
		_services = services ?? throw new ArgumentNullException(nameof(services));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_signal = signal;
		_timeProvider = timeProvider ?? TimeProvider.System;
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		var channel = _options.Value.NotificationChannel;
		if (channel is null || _signal is null)
		{
			return;
		}

		var signal = _signal;
		var backoff = InitialBackoff;
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				// Resolved only when the channel is set, so a host that never opts in never constructs the store here;
				// inside the loop, so a store that cannot be built yet is retried with the same backoff.
				var store = _services.GetRequiredService<PostgresOutboxStore>();
				await using var connection = store.CreateDedicatedConnection();
				connection.Notification += (_, _) => signal.Notify();
				await connection.OpenAsync(stoppingToken).ConfigureAwait(false);

				// The channel was validated as a plain identifier at startup; LISTEN takes no parameter.
#pragma warning disable CA2100 // Validated identifier, quoted.
				await using (var listen = new NpgsqlCommand($"LISTEN \"{channel}\"", connection))
#pragma warning restore CA2100
				{
					_ = await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
				}

				LogListening(channel);
				backoff = InitialBackoff;

				// Anything committed while this host was not subscribed is drained now rather than on the next poll.
				signal.Notify();

				while (true)
				{
					await connection.WaitAsync(stoppingToken).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				LogListenerFailed(ex, channel, backoff);
				try
				{
					await Task.Delay(backoff, _timeProvider, stoppingToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					return;
				}

				backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
			}
		}
	}

	[LoggerMessage(OutboxPostgresEventId.OutboxNotificationListening, LogLevel.Information,
		"Listening for outbox notifications on Postgres channel {Channel}")]
	private partial void LogListening(string channel);

	[LoggerMessage(OutboxPostgresEventId.OutboxNotificationListenerFailed, LogLevel.Warning,
		"Outbox notification listener on Postgres channel {Channel} lost its connection; polling continues and it reconnects in {Backoff}")]
	private partial void LogListenerFailed(Exception exception, string channel, TimeSpan backoff);
}
