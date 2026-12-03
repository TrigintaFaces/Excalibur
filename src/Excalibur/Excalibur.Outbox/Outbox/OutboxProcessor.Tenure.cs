// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Outbox;
using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Delivery;

public sealed partial class OutboxProcessor
{
	[LoggerMessage(131005, LogLevel.Warning,
		"Outbox drain stopped admitting work for captured tenure {FencingToken}. Already admitted operations have been joined; unattempted claims remain recoverable. The accepted dispatch count does not report queue exhaustion or durable completion.")]
	private partial void LogTenureStopped(long? fencingToken);

	[LoggerMessage(131006, LogLevel.Warning,
		"Outbox fencing refused tenure {FencingToken} while the leader gate still reports it as current; relinquishing so the next acquisition mints a fresh token.")]
	private partial void LogRelinquishingRefusedTenure(long? fencingToken);

	/// <summary>
	/// Gives up a tenure the fence has refused while the gate still reports it as current. Renewing a lease
	/// keeps its token, so without this a leader whose token fell behind the durable high-water (an
	/// election-store failover, a restored counter) is refused on every poll forever and the outbox never
	/// sends. Each new acquisition mints a higher token, so leadership converges above the high-water.
	/// </summary>
	private async Task RelinquishIfRefusedWhileLeadingAsync(ProcessorTenure tenure, CancellationToken cancellationToken)
	{
		if (_leaderGate is null || !tenure.IsRefusedWhileLeading) { return; }
		LogRelinquishingRefusedTenure(tenure.Token);
		var highWater = await OutboxTenureAdmission.ReadObservedHighWaterAsync(_outboxStore, cancellationToken).ConfigureAwait(false);
		await _leaderGate.RelinquishAsync(highWater, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Owns one captured authority and the channel-only stop signal for a complete drain.</summary>
	internal sealed class ProcessorTenure : IDisposable
	{
		private readonly OutboxTenureAdmission _admission;
		private readonly CancellationToken _runToken;
		private readonly CancellationTokenSource _stop;
		private readonly CancellationTokenSource _queueCancellation;
		private int _stopped;

		internal ProcessorTenure(bool fencingActive, ILeaderProcessingGate? gate, CancellationToken runToken)
		{
			_admission = new OutboxTenureAdmission(fencingActive, gate);
			Token = _admission.Capture();
			_runToken = runToken;
			_stop = new CancellationTokenSource();
			try { _queueCancellation = CancellationTokenSource.CreateLinkedTokenSource(runToken, _stop.Token); }
			catch { _stop.Dispose(); throw; }
		}

		internal long? Token { get; }
		internal CancellationToken QueueToken => _queueCancellation.Token;
		internal bool IsStopped => Volatile.Read(ref _stopped) != 0;
		internal bool IsRefusedWhileLeading => _admission.IsRefusedWhileLeading(Token);

		internal bool TryAdmit()
		{
			_runToken.ThrowIfCancellationRequested();
			if (!IsStopped && _admission.TryAdmit(Token)) { return true; }
			Stop();
			return false;
		}

		internal void Refuse(Exception? failure = null)
		{
			if (failure is not OutboxFencingTokenUnavailableException) { _admission.Reject(Token); }
			Stop();
		}

		internal void Stop()
		{
			if (Interlocked.Exchange(ref _stopped, 1) == 0)
			{
				// Only channel operations receive this token; actual store/transport calls retain
				// the caller's run token and must settle before their owner returns.
				_stop.Cancel();
			}
		}

		public void Dispose()
		{
			_queueCancellation.Dispose();
			_stop.Dispose();
		}
	}
}
