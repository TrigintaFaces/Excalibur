// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Owns one delivery's preparation/processing budget and its dispatch/settlement permit.
/// The pump owns this session until settlement finishes; the processor only enters its processing phase.
/// </summary>
internal sealed class TransportProcessingSession : IDisposable
{
	private readonly SemaphoreSlim _permits;
	private readonly Task _admissionTurn;
	private readonly TimeSpan _processingTimeout;
	private readonly CancellationToken _stoppingToken;
	private readonly CancellationToken _lostToken;
	private readonly long _preparationStarted;
	private readonly CancellationTokenSource _preparationCancellation;
	private CancellationTokenSource? _processingCancellation;
	private bool _ownsPermit;

	/// <summary>Starts the preparation budget, linked to shutdown and delivery loss.</summary>
	internal TransportProcessingSession(
		SemaphoreSlim permits,
		TimeSpan processingTimeout,
		CancellationToken stoppingToken,
		CancellationToken lostToken,
		Task? admissionTurn = null)
	{
		_permits = permits;
		_admissionTurn = admissionTurn ?? Task.CompletedTask;
		_processingTimeout = processingTimeout;
		_stoppingToken = stoppingToken;
		_lostToken = lostToken;
		_preparationStarted = Stopwatch.GetTimestamp();
		_preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lostToken);
		try
		{
			_preparationCancellation.CancelAfter(processingTimeout);
		}
		catch
		{
			_preparationCancellation.Dispose();
			throw;
		}
	}

	/// <summary>Gets the current phase's token, never a retired preparation token.</summary>
	internal CancellationToken Token => (_processingCancellation ?? _preparationCancellation).Token;

	/// <summary>Gets whether the current phase was cancelled.</summary>
	internal bool IsCancellationRequested => (_processingCancellation ?? _preparationCancellation).IsCancellationRequested;

	/// <summary>
	/// Acquires processing ownership without charging its queue to the cumulative budget, then resumes
	/// only the budget left after preparation. Called once, before payload extraction and deserialization.
	/// </summary>
	internal async ValueTask<CancellationToken> EnterDispatchAsync()
	{
		_preparationCancellation.Token.ThrowIfCancellationRequested();
		var remaining = _processingTimeout - Stopwatch.GetElapsedTime(_preparationStarted);
		if (remaining <= TimeSpan.Zero)
		{
			// The monotonic deadline can precede the timer callback. Set the cancellation state too,
			// so the pump recognizes this as its processing timeout rather than an unrelated exception.
			await _preparationCancellation.CancelAsync().ConfigureAwait(false);
			_preparationCancellation.Token.ThrowIfCancellationRequested();
		}

		if (_admissionTurn.IsCompletedSuccessfully && _permits.Wait(0))
		{
			_ownsPermit = true;
			var preparationToken = _preparationCancellation.Token;
			preparationToken.ThrowIfCancellationRequested();
			// No queue time needs excluding. Keep the original deadline armed rather than creating
			// another source or extending the deadline with a remaining duration sampled earlier.
			return preparationToken;
		}

		// A queued timer callback cannot be recalled by CancelAfter(Infinite). Give the waiting/resumed
		// phase a fresh source so the retired timer cannot cancel it; shutdown/loss stay linked throughout.
		var processingCancellation = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken, _lostToken);
		_processingCancellation = processingCancellation;
		_preparationCancellation.Dispose();
		var token = processingCancellation.Token;
		// Preparation may finish out of order. Wait for this admission's turn before taking a permit;
		// queue time consumes neither preparation nor processing budget. Delivery loss still retires it.
		await _admissionTurn.WaitAsync(token).ConfigureAwait(false);
		await _permits.WaitAsync(token).ConfigureAwait(false);
		_ownsPermit = true;
		token.ThrowIfCancellationRequested();
		processingCancellation.CancelAfter(remaining);
		return token;
	}

	/// <summary>
	/// Bounds settlement even when admission returned before processing. Shutdown must not cancel this
	/// wait: the known outcome still needs settlement. Delivery loss retires the waiter without settlement;
	/// the pump also rechecks loss after acquisition.
	/// </summary>
	internal async ValueTask EnsureSettlementPermitAsync()
	{
		if (!_ownsPermit)
		{
			await _admissionTurn.WaitAsync(_lostToken).ConfigureAwait(false);
			await _permits.WaitAsync(_lostToken).ConfigureAwait(false);
			_ownsPermit = true;
		}
	}

	/// <summary>Releases only an acquired permit and disposes both phase sources.</summary>
	public void Dispose()
	{
		try
		{
			if (_ownsPermit)
			{
				_ownsPermit = false;
				_ = _permits.Release();
			}
		}
		finally
		{
			_processingCancellation?.Dispose();
			_preparationCancellation.Dispose();
		}

		GC.SuppressFinalize(this);
	}
}
