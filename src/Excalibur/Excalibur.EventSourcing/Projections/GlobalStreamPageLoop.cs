// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Queries;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// The page loop every global-stream reader that writes a position shares: contiguity, the erasure
/// tombstone, the apply step, and the poison halt.
/// </summary>
/// <remarks>
/// <para>
/// The caller reads the page and writes its own checkpoint; this loop decides how far that checkpoint may
/// go. <see cref="GlobalStreamPageWalk.DeliveredThrough"/> is the one value a checkpoint may advance to:
/// every position from the read position up to it was either applied, passed over by the caller's filter,
/// or is an erasure tombstone. No position above a gap, above the caller's bound, or at or above a poison
/// event is ever covered.
/// </para>
/// <para>
/// An unordered or repeating page throws <see cref="InvalidOperationException"/> before any event is applied.
/// Every other exception from <c>apply</c> halts the walk at that event and is returned, never thrown, so each
/// caller decides whether a poison event stops its replay or holds its subscription. Only cancellation of the
/// walk's own token propagates; a cancellation the apply step raised for itself is a poison event.
/// </para>
/// </remarks>
internal static class GlobalStreamPageLoop
{
	/// <summary>Walks one page read from <paramref name="position"/>.</summary>
	/// <param name="position">The position the page was read after.</param>
	/// <param name="page">The page as the query returned it.</param>
	/// <param name="source">The query that produced it, named in diagnostics.</param>
	/// <param name="through">An inclusive upper bound, or <see langword="null"/> for none.</param>
	/// <param name="include">Returns <see langword="false"/> for an event the caller passes over unapplied.</param>
	/// <param name="tombstone">Called for each erasure tombstone covered; it is never applied.</param>
	/// <param name="apply">Resolves and applies one event. A throw is a poison event.</param>
	/// <param name="cancellationToken">Cancellation token, observed before each event.</param>
	/// <returns>How far the page was covered, and why it stopped.</returns>
	public static async ValueTask<GlobalStreamPageWalk> WalkAsync(
		long position,
		IReadOnlyList<PositionedEvent> page,
		string source,
		long? through,
		Func<PositionedEvent, bool>? include,
		Action<PositionedEvent>? tombstone,
		Func<PositionedEvent, CancellationToken, ValueTask> apply,
		CancellationToken cancellationToken)
	{
		var contiguous = GlobalStreamContiguity.ContiguousPrefixLength(position, page, source);
		long? missing = contiguous < page.Count ? position + contiguous + 1 : null;
		if (missing > through)
		{
			// A gap above the bound is not this walk's: the bound stops it first, so the page is not held.
			missing = null;
		}

		PositionedEvent? last = null;
		var covered = 0;

		for (var i = 0; i < contiguous; i++)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var stored = page[i];
			if (through is { } bound && stored.GlobalPosition > bound)
			{
				// The bound stops the walk before any gap, so the page is not held by it.
				missing = null;
				break;
			}

			if (include is null || include(stored))
			{
				if (ErasedEventMarker.IsErased(stored.Event.EventType))
				{
					// Recognised structurally, before any resolution: a tombstone is a permanent part of the
					// stream, so treating it as poison would halt every reader at the first erasure.
					tombstone?.Invoke(stored);
				}
				else
				{
					try
					{
						await apply(stored, cancellationToken).ConfigureAwait(false);
					}
					catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
					{
						// Only the caller's cancellation is a shutdown. A cancellation the apply raised itself -- an
						// HTTP client timing out inside a projection -- is a failed apply: read as a shutdown, it
						// ended a polling host for good while the application still reported healthy.
						return new GlobalStreamPageWalk(covered, last, missing, stored, ex);
					}
				}
			}

			last = stored;
			covered++;
		}

		return new GlobalStreamPageWalk(covered, last, missing, null, null);
	}

	/// <summary>
	/// Walks one page and resolves each applicable event into <paramref name="batch"/>, for a caller that
	/// dispatches the batch after the walk. A null resolution is a poison event, never an empty batch.
	/// </summary>
	/// <param name="position">The position the page was read after.</param>
	/// <param name="page">The page as the query returned it.</param>
	/// <param name="source">The query that produced it, named in diagnostics.</param>
	/// <param name="through">An inclusive upper bound, or <see langword="null"/> for none.</param>
	/// <param name="resolver">The resolver every reader uses.</param>
	/// <param name="batch">Receives one projection event per resolved event, in stream order.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>How far the page was covered, and why it stopped.</returns>
	public static ValueTask<GlobalStreamPageWalk> ResolveIntoAsync(
		long position,
		IReadOnlyList<PositionedEvent> page,
		string source,
		long? through,
		StoredEventResolver resolver,
		List<ProjectionEvent> batch,
		CancellationToken cancellationToken) =>
		WalkAsync(position, page, source, through, include: null, tombstone: null, (stored, _) =>
		{
			var domainEvent = resolver.Resolve(stored.Event)
				?? throw new InvalidOperationException(
					$"Event '{stored.Event.EventId}' is an erasure tombstone and cannot be folded.");
			batch.Add(new ProjectionEvent(domainEvent, stored.Event.AggregateId, stored.GlobalPosition, stored.Event.TenantId)
			{ Envelope = stored.Event });
			return ValueTask.CompletedTask;
		}, cancellationToken);
}

/// <summary>The result of <see cref="GlobalStreamPageLoop.WalkAsync"/>.</summary>
/// <param name="Covered">How many events the walk covered.</param>
/// <param name="DeliveredThrough">The last covered event, which a checkpoint may advance to; <see langword="null"/> when none was.</param>
/// <param name="MissingPosition">The first absent position when the page was cut at a gap.</param>
/// <param name="PoisonEvent">The event the walk halted at, if any.</param>
/// <param name="PoisonError">Why <paramref name="PoisonEvent"/> could not be applied.</param>
internal readonly record struct GlobalStreamPageWalk(
	int Covered,
	PositionedEvent? DeliveredThrough,
	long? MissingPosition,
	PositionedEvent? PoisonEvent,
	Exception? PoisonError)
{
	/// <summary>Gets a value indicating whether the walk halted at a poison event.</summary>
	public bool Poisoned => PoisonEvent is not null;

	/// <summary>
	/// Gets a value indicating whether re-reading at once would return the same stop, so a polling reader
	/// should wait one idle interval first: a poison event or a gap.
	/// </summary>
	public bool BackOff => Poisoned || MissingPosition is not null;
}
