// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging;

/// <summary>
/// Delivers export intents from the outbox to the exporter each one names, with retry and dead-letter.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is at-least-once: an intent is removed only after its exporter reports success, so a crash between
/// the export and the removal delivers it again.
/// </para>
/// <para>
/// Each exporter's intents are delivered on their own sequence, concurrently with every other exporter's, so a
/// slow or hung exporter delays only itself. Before each call the intent's lease is renewed under its claim
/// token, and an intent whose claim has lapsed is skipped rather than delivered; the call is then abandoned before
/// the renewed lease ends (its budget is measured from before the renew, less a margin) even if the exporter
/// ignores cancellation. An exporter that keeps running after it was abandoned can still deliver once more
/// alongside whichever forwarder claims the intent next, which is the at-least-once duplicate and nothing worse:
/// its late settlement is fenced out.
/// </para>
/// </remarks>
internal sealed partial class AuditExportForwarder : BackgroundService
{
	private readonly IAuditExportOutbox _outbox;
	private readonly Dictionary<string, IAuditLogExporter> _exporters;
	private readonly AuditExportOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger<AuditExportForwarder> _logger;

	public AuditExportForwarder(
		IAuditExportOutbox outbox,
		IEnumerable<IAuditLogExporter> exporters,
		IOptions<AuditExportOptions> options,
		ILogger<AuditExportForwarder> logger,
		TimeProvider? timeProvider = null)
	{
		_outbox = outbox;
		_exporters = new Dictionary<string, IAuditLogExporter>(StringComparer.Ordinal);
		foreach (var exporter in exporters)
		{
			_ = _exporters.TryAdd(exporter.Name, exporter);
		}

		_options = options.Value;
		_logger = logger;
		_timeProvider = timeProvider ?? TimeProvider.System;
	}

	/// <summary>
	/// Refuses to start when the outbox table is absent: every audit write would otherwise fail its transaction.
	/// </summary>
	/// <param name="cancellationToken">Cancels the check.</param>
	/// <returns>A task that completes when the forwarder has started.</returns>
	public override async Task StartAsync(CancellationToken cancellationToken)
	{
		await _outbox.EnsureTableExistsAsync(cancellationToken).ConfigureAwait(false);
		await base.StartAsync(cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Claims and delivers one batch.</summary>
	/// <param name="cancellationToken">Stops the pass.</param>
	/// <returns>How many intents the pass claimed.</returns>
	internal async Task<int> RunOnceAsync(CancellationToken cancellationToken)
	{
		var intents = await _outbox.ClaimAsync(cancellationToken).ConfigureAwait(false);
		await Task.WhenAll(intents
				.GroupBy(i => i.ExporterName, StringComparer.Ordinal)
				.Select(group => DeliverSequenceAsync(group, cancellationToken)))
			.ConfigureAwait(false);
		return intents.Count;
	}

	/// <inheritdoc />
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		while (!stoppingToken.IsCancellationRequested)
		{
			var claimed = 0;
			try
			{
				claimed = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				// The store is unreachable; intents stay queued and the next pass retries them.
				LogPassFailed(ex);
			}

			if (claimed == 0)
			{
				try
				{
					await Task.Delay(_options.PollingInterval, _timeProvider, stoppingToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					return;
				}
			}
		}
	}

	private async Task DeliverSequenceAsync(IEnumerable<ExportIntent> intents, CancellationToken cancellationToken)
	{
		foreach (var intent in intents)
		{
			cancellationToken.ThrowIfCancellationRequested();
			try
			{
				await DeliverAsync(intent, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				// A settlement that could not be written leaves the intent leased; it is claimed again when the
				// lease lapses, and the claim counts the attempt. The rest of this exporter's batch proceeds.
				LogPassFailed(ex);
			}
		}
	}

	private async Task DeliverAsync(ExportIntent intent, CancellationToken cancellationToken)
	{
		// The fence immediately before the side effect: a claim whose lease lapsed while earlier intents in the
		// batch were delivered may now belong to another forwarder, and delivering it here would be a second
		// concurrent delivery.
		//
		// The call's budget is measured from BEFORE the renew, so it ends before the lease the renew set: the database
		// computes that lease from its own clock after receiving the renew, which is no earlier than this instant.
		var renewedFrom = _timeProvider.GetTimestamp();
		if (!await _outbox.RenewAsync(intent, cancellationToken).ConfigureAwait(false))
		{
			return;
		}

		var exporter = _exporters[intent.ExporterName];
		AuditEvent auditEvent;
		try
		{
			auditEvent = AuditExport.ReadEvent(intent);
		}
		catch (System.Text.Json.JsonException ex)
		{
			_ = await _outbox.FailAsync(intent, ex.Message, permanent: true, cancellationToken).ConfigureAwait(false);
			LogDeadLettered(intent.EventId, intent.ExporterName);
			return;
		}

		var budget = _options.LeaseDuration - LeaseMargin(_options.LeaseDuration) - _timeProvider.GetElapsedTime(renewedFrom);
		var error = budget <= TimeSpan.Zero
			? "The exporter call could not start with any of its lease left."
			: await ExportWithinLeaseAsync(exporter, auditEvent, budget, cancellationToken).ConfigureAwait(false);
		if (error is null)
		{
			_ = await _outbox.CompleteAsync(intent, cancellationToken).ConfigureAwait(false);
			return;
		}

		var deadLettered = await _outbox.FailAsync(intent, error, permanent: false, cancellationToken).ConfigureAwait(false);
		if (deadLettered == true)
		{
			LogDeadLettered(intent.EventId, intent.ExporterName);
		}
		else
		{
			LogDeliveryFailed(intent.EventId, intent.ExporterName, intent.Attempts, error);
		}
	}

	/// <summary>
	/// The part of the lease a call never uses: a tenth, at most five seconds, so a call abandoned at the end of
	/// its budget has finished before another forwarder can claim the intent, allowing for clock rate drift.
	/// </summary>
	internal static TimeSpan LeaseMargin(TimeSpan lease) =>
		TimeSpan.FromTicks(Math.Min(lease.Ticks / 10, TimeSpan.FromSeconds(5).Ticks));

	/// <summary>Runs one exporter call, abandoning it when <paramref name="budget"/> runs out.</summary>
	/// <returns><see langword="null"/> on success; otherwise the failure to record.</returns>
	private async Task<string?> ExportWithinLeaseAsync(
		IAuditLogExporter exporter,
		AuditEvent auditEvent,
		TimeSpan budget,
		CancellationToken cancellationToken)
	{
		using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		call.CancelAfter(budget);
		Task<AuditExportResult> export;
		try
		{
			export = exporter.ExportAsync(auditEvent, call.Token);
		}
#pragma warning disable CA1031 // An exporter fault of any kind is a failed attempt, never a forwarder crash.
		catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
		{
			return ex.Message;
		}

		using var abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var deadline = Task.Delay(budget, _timeProvider, abandon.Token);
		if (await Task.WhenAny(export, deadline).ConfigureAwait(false) != export)
		{
			cancellationToken.ThrowIfCancellationRequested();

			// The exporter ignored cancellation. Observe its eventual fault so it is not unobserved, and move on.
			_ = export.ContinueWith(
				static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
			return "The exporter did not finish within the lease.";
		}

		await abandon.CancelAsync().ConfigureAwait(false);
		try
		{
			var result = await export.ConfigureAwait(false);
			return result.Success ? null : result.ErrorMessage ?? "The exporter reported failure without a message.";
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return "The exporter did not finish within the lease.";
		}
#pragma warning disable CA1031 // An exporter fault of any kind is a failed attempt, never a forwarder crash.
		catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
		{
			return ex.Message;
		}
	}

	[LoggerMessage(LogLevel.Warning, "Audit export of event {EventId} to {Exporter} failed on attempt {Attempt}: {Error}")]
	private partial void LogDeliveryFailed(string eventId, string exporter, int attempt, string error);

	[LoggerMessage(LogLevel.Error, "Audit export of event {EventId} to {Exporter} was dead-lettered and will not be retried")]
	private partial void LogDeadLettered(string eventId, string exporter);

	[LoggerMessage(LogLevel.Warning, "An audit export pass or settlement failed; undelivered intents remain queued")]
	private partial void LogPassFailed(Exception exception);
}
