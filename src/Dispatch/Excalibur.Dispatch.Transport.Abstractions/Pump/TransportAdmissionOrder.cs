// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Orders dispatch and settlement at single concurrency while allowing bounded preparation to overlap.
/// Only the first active admission owns the turn. A lost non-head can retire without opening the turn
/// for its successor, and without retaining a chain of already-retired deliveries.
/// </summary>
internal sealed class TransportAdmissionOrder
{
	private readonly Lock _gate = new();
	private readonly LinkedList<TaskCompletionSource> _active = new();

	internal LinkedListNode<TaskCompletionSource> Admit()
	{
		var ticket = new LinkedListNode<TaskCompletionSource>(new(TaskCreationOptions.RunContinuationsAsynchronously));
		lock (_gate)
		{
			_active.AddLast(ticket);
			if (ReferenceEquals(_active.First, ticket))
			{
				ticket.Value.SetResult();
			}
		}
		return ticket;
	}

	/// <summary>Retires an admission before its buffer slot is released; only head retirement opens a turn.</summary>
	internal void Complete(LinkedListNode<TaskCompletionSource> ticket)
	{
		TaskCompletionSource? next = null;
		lock (_gate)
		{
			var wasHead = ReferenceEquals(_active.First, ticket);
			_active.Remove(ticket);
			if (wasHead)
			{
				next = _active.First?.Value;
			}
		}
		_ = next?.TrySetResult();
	}
}
