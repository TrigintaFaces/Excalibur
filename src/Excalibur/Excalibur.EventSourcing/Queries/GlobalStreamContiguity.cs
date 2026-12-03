// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Queries;

/// <summary>
/// The one contiguity rule every global-stream checkpoint write depends on.
/// </summary>
/// <remarks>
/// A checkpoint at position P claims every position at or below P was delivered. A page read past a
/// missing position breaks that claim, and the missing event is never redelivered. The decorator
/// <see cref="ContiguousGlobalStreamQuery"/> applies this rule at the read; each projection host applies
/// it again where it writes its checkpoint, because the decorator is registered with TryAdd on a public
/// interface and an earlier registration displaces it.
/// </remarks>
internal static class GlobalStreamContiguity
{
	/// <summary>
	/// Returns how many events, from the start of <paramref name="events"/>, form the contiguous run that
	/// begins immediately after <paramref name="position"/>.
	/// </summary>
	/// <param name="position">The caller's last delivered position.</param>
	/// <param name="events">The page as returned by the query, in ascending position order.</param>
	/// <param name="source">Names the query in the exception message.</param>
	/// <returns>The length of the contiguous prefix; less than the page length when the page has a gap.</returns>
	/// <exception cref="InvalidOperationException">The page is not strictly ascending from <paramref name="position"/>.</exception>
	public static int ContiguousPrefixLength(long position, IReadOnlyList<PositionedEvent> events, string source)
	{
		var expectedNext = position + 1;
		for (var i = 0; i < events.Count; i++)
		{
			var actual = events[i].GlobalPosition;
			if (actual == expectedNext)
			{
				expectedNext++;
				continue;
			}

			if (actual < expectedNext)
			{
				// A position BELOW the expected one is the provider breaking the ascending-order contract,
				// not a gap. Treated as a gap it would stall every subscriber forever at a position that
				// never fills, quietly.
				throw new InvalidOperationException(
					$"Global-stream provider {source} returned position {actual} at index {i} "
					+ $"when {expectedNext} or higher was required. ReadAllAsync must return positions in "
					+ "strictly ascending order with no duplicates; contiguity cannot be established over an "
					+ "unordered read, and treating this as a gap would stall every subscriber permanently.");
			}

			return i;
		}

		return events.Count;
	}

	/// <summary>
	/// Returns the contiguous prefix of <paramref name="events"/> that begins immediately after
	/// <paramref name="position"/>, or the page itself when it has no gap.
	/// </summary>
	/// <param name="position">The caller's last delivered position.</param>
	/// <param name="events">The page as returned by the query, in ascending position order.</param>
	/// <param name="source">Names the query in the exception message.</param>
	/// <param name="missingPosition">The first missing position, or <see langword="null"/> when the page is contiguous.</param>
	/// <returns>The events a checkpoint may be advanced over.</returns>
	public static IReadOnlyList<PositionedEvent> TakeContiguous(
		long position, IReadOnlyList<PositionedEvent> events, string source, out long? missingPosition)
	{
		var contiguous = ContiguousPrefixLength(position, events, source);
		if (contiguous == events.Count)
		{
			missingPosition = null;
			return events;
		}

		missingPosition = position + contiguous + 1;
		return [.. events.Take(contiguous)];
	}
}
