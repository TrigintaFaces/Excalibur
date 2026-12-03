// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// An in-process wake for the outbox drain: a writer that has just staged a message in this process signals
/// it, so the drain runs now instead of waiting out its polling interval. Polling remains the recovery path
/// for anything staged elsewhere, or staged inside a transaction that had not committed when the signal fired.
/// </summary>
/// <remarks>
/// Signals coalesce: any number of notifications before the drain next waits wake it once. The signal says
/// only "look now", never what to look at, so a lost or early signal costs at most one polling interval.
/// The framework registers one instance per container; an outbox provider that learns of a staged message by
/// other means (a database notification, a change feed) resolves it and calls <see cref="Notify"/>.
/// </remarks>
public sealed class OutboxDispatchSignal : IDisposable
{
	private readonly SemaphoreSlim _pending = new(0, 1);

	internal OutboxDispatchSignal()
	{
	}

	/// <summary>Requests a drain pass. Never blocks and never throws while the signal is live.</summary>
	public void Notify()
	{
		try
		{
			if (_pending.CurrentCount == 0)
			{
				_ = _pending.Release();
			}
		}
		catch (SemaphoreFullException)
		{
			// A concurrent notification already set it; signals coalesce.
		}
		catch (ObjectDisposedException)
		{
			// The host is shutting down; there is no drain left to wake.
		}
	}

	/// <summary>Waits until a notification arrives or <paramref name="timeout"/> elapses, whichever is first.</summary>
	/// <returns><see langword="true"/> when woken by a notification; <see langword="false"/> on timeout.</returns>
	internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
		_pending.WaitAsync(timeout, cancellationToken);

	/// <inheritdoc />
	public void Dispose() => _pending.Dispose();
}
