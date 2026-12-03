// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing;

/// <summary>
/// Test-side conversion of fixture events into the global-stream page shape.
/// </summary>
public static class PositionedEventFixtureExtensions
{
	/// <summary>
	/// Wraps each event at the global position the fixture gave it.
	/// </summary>
	/// <param name="events">Fixture events, each carrying the position its scenario intends.</param>
	/// <returns>The page a global-stream read returns for those events.</returns>
	/// <exception cref="InvalidOperationException">
	/// A fixture event has no position. A global-stream page cannot carry one, so the fixture must state the
	/// position its scenario intends rather than inherit a default.
	/// </exception>
	public static IReadOnlyList<PositionedEvent> AtTheirPositions(this IEnumerable<StoredEvent> events) =>
		[.. events.Select(e => new PositionedEvent(
			e.GlobalPosition ?? throw new InvalidOperationException(
				$"Fixture event '{e.EventId}' has no GlobalPosition; give it the position the scenario intends."),
			e))];

	/// <summary>Wraps each event a pending fixture read completes with at the position the fixture gave it.</summary>
	/// <param name="events">A pending fixture read.</param>
	/// <returns>The page a global-stream read returns once the fixture read completes.</returns>
	public static async Task<IReadOnlyList<PositionedEvent>> AtTheirPositions(this Task<IReadOnlyList<StoredEvent>> events) =>
		(await events.ConfigureAwait(false)).AtTheirPositions();

	/// <summary>Wraps one event at the global position the fixture gave it.</summary>
	/// <param name="storedEvent">A fixture event carrying the position its scenario intends.</param>
	/// <returns>The global-stream item for that event.</returns>
	public static PositionedEvent AtItsPosition(this StoredEvent storedEvent) => new[] { storedEvent }.AtTheirPositions()[0];
}
