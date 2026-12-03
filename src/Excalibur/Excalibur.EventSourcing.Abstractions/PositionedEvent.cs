// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.EventSourcing;

/// <summary>
/// A stored event together with the store-wide append position the store allocated for it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A global position is a measurement, and only a store that allocated one can report it.</b> This
/// envelope is what the global-stream read returns. Its constructor rejects a position below 1, so a store
/// with no global order cannot implement that read by supplying a placeholder: <c>0</c> is the cursor value
/// meaning "nothing delivered yet", and one number cannot also mean "I did not look".
/// </para>
/// <para>
/// Consumers that fold, order or checkpoint by global position can therefore treat every position they
/// receive from the global stream as measured, without consulting the provider or its registration.
/// </para>
/// </remarks>
public sealed record PositionedEvent
{
	/// <summary>
	/// Initializes a new instance of the <see cref="PositionedEvent"/> class.
	/// </summary>
	/// <param name="globalPosition">
	/// The 1-based, store-wide append position allocated for <paramref name="storedEvent"/>.
	/// </param>
	/// <param name="storedEvent">The stored event this position was allocated for.</param>
	/// <exception cref="ArgumentNullException"><paramref name="storedEvent"/> is null.</exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// <paramref name="globalPosition"/> is less than 1. Allocation is 1-based, so <c>0</c> is not a position
	/// a store can have assigned.
	/// </exception>
	public PositionedEvent(long globalPosition, StoredEvent storedEvent)
	{
		ArgumentNullException.ThrowIfNull(storedEvent);
		ArgumentOutOfRangeException.ThrowIfLessThan(globalPosition, 1);

		GlobalPosition = globalPosition;
		Event = storedEvent;
	}

	/// <summary>
	/// Gets the store-wide append position of this event across all aggregates.
	/// </summary>
	/// <value>
	/// A 1-based position, always measured. Distinct from <see cref="StoredEvent.Version"/>, which is the
	/// per-aggregate version.
	/// </value>
	public long GlobalPosition { get; }

	/// <summary>
	/// Gets the stored event this position was allocated for.
	/// </summary>
	/// <value>The stored event. Never null.</value>
	public StoredEvent Event { get; }
}
