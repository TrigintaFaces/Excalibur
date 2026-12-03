// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Compliance;

/// <summary>
/// Represents the result of an audit log integrity verification.
/// </summary>
/// <remarks>
/// <para>
/// Audit logs are hash-chained for tamper detection. Regular integrity verification should be performed as
/// part of ongoing compliance monitoring.
/// </para>
/// <para>
/// Read <see cref="Outcome"/> to interpret the result. It carries three states, because verification has
/// three: the chain was checked and held, the chain was checked and did not hold, or there was nothing in
/// the window to check. The third case establishes nothing and must not be reported as a pass. A
/// verification that examined no events is not evidence that the audit log is intact.
/// </para>
/// <para>
/// Instances are produced only by <see cref="Verified"/>, <see cref="ViolationsDetected"/>, and
/// <see cref="NoEventsInScope"/>. Those three cover every representable result, and each rejects the
/// arguments that would describe an impossible one, notably a claim of successful verification over zero
/// events, which no caller can construct.
/// </para>
/// </remarks>
public sealed record AuditIntegrityResult
{
	// Construction is closed. The three factories are the only way to obtain an instance, so every
	// representable result has been through the guard that rejects an impossible one -- most importantly a
	// claim of successful verification over zero events, which is what this type exists to prevent.
	private AuditIntegrityResult()
	{
	}

	/// <summary>
	/// Gets what the verification established.
	/// </summary>
	/// <value>
	/// <see cref="AuditIntegrityOutcome.Verified"/> when every event in the window was examined and the
	/// chain held; <see cref="AuditIntegrityOutcome.ViolationsDetected"/> when at least one event failed;
	/// <see cref="AuditIntegrityOutcome.NoEventsInScope"/> when the window contained no events at all.
	/// </value>
	public AuditIntegrityOutcome Outcome { get; private init; }

	/// <summary>
	/// Gets the total number of events examined.
	/// </summary>
	/// <value>
	/// The number of audit events read and checked. Always zero when <see cref="Outcome"/> is
	/// <see cref="AuditIntegrityOutcome.NoEventsInScope"/>, and always greater than zero otherwise.
	/// </value>
	public long EventsVerified { get; private init; }

	/// <summary>
	/// Gets the start of the verification period.
	/// </summary>
	/// <value>The inclusive start of the window that was examined.</value>
	public DateTimeOffset StartDate { get; private init; }

	/// <summary>
	/// Gets the end of the verification period.
	/// </summary>
	/// <value>The inclusive end of the window that was examined.</value>
	public DateTimeOffset EndDate { get; private init; }

	/// <summary>
	/// Gets the timestamp when verification was performed.
	/// </summary>
	/// <value>The instant the verification ran.</value>
	public DateTimeOffset VerifiedAt { get; private init; }

	/// <summary>
	/// Gets the first event ID with an integrity violation.
	/// </summary>
	/// <value>
	/// The identifier of the earliest failing event, or <see langword="null"/> unless <see cref="Outcome"/>
	/// is <see cref="AuditIntegrityOutcome.ViolationsDetected"/>.
	/// </value>
	public string? FirstViolationEventId { get; private init; }

	/// <summary>
	/// Gets a description of the integrity violation.
	/// </summary>
	/// <value>
	/// A description of the earliest failure, or <see langword="null"/> unless <see cref="Outcome"/> is
	/// <see cref="AuditIntegrityOutcome.ViolationsDetected"/>.
	/// </value>
	public string? ViolationDescription { get; private init; }

	/// <summary>
	/// Gets the number of the store's chaining units that failed verification.
	/// </summary>
	/// <value>
	/// The count of compromised chains, or zero unless <see cref="Outcome"/> is
	/// <see cref="AuditIntegrityOutcome.ViolationsDetected"/>.
	/// </value>
	/// <remarks>
	/// A chaining unit is the grouping the store's write path chains over, and each compromised unit counts
	/// once however many of its records are affected: once a chain breaks, the records after the break are
	/// unverifiable rather than independently sound, so counting them would report the consequences of a
	/// single break as separate findings. When <see cref="IsHashChained"/> is <see langword="false"/> the
	/// store chains nothing and each record is its own unit, so this is a count of records that failed
	/// content verification. Read it together with <see cref="IsHashChained"/>, which says which of the two
	/// it is.
	/// </remarks>
	public int CompromisedChainCount { get; private init; }

	/// <summary>
	/// Gets a value indicating whether the store's write path hash-chained the records that were verified.
	/// </summary>
	/// <value>
	/// <see langword="true"/> when the records were chained, so deletion, insertion and reordering were
	/// tested; otherwise <see langword="false"/>, meaning only each record's own content integrity was
	/// tested and deletion, insertion and reordering were not.
	/// </value>
	/// <remarks>
	/// This is what makes <see cref="CompromisedChainCount"/> readable. Without it the same field carries
	/// two different units depending on a store setting the reader cannot see.
	/// </remarks>
	public bool IsHashChained { get; private init; }

	/// <summary>
	/// Gets the write position of the earliest record this verification examined.
	/// </summary>
	/// <value>
	/// The lowest <see cref="AuditEventId.SequenceNumber"/> among the records examined, or
	/// <see langword="null"/> when nothing was examined or the store does not report positions.
	/// </value>
	/// <remarks>
	/// Read together with <see cref="LastSequenceNumber"/> and <see cref="CoveredAsOf"/>. The three state
	/// what the result attests to, which is narrower than the window that was asked for: see
	/// <see cref="WithCoverage"/>.
	/// </remarks>
	public long? FirstSequenceNumber { get; private init; }

	/// <summary>
	/// Gets the write position of the latest record this verification examined.
	/// </summary>
	/// <value>
	/// The highest <see cref="AuditEventId.SequenceNumber"/> among the records examined, or
	/// <see langword="null"/> when nothing was examined or the store does not report positions.
	/// </value>
	/// <remarks>
	/// A record at a later position was not examined, whatever its timestamp. On a log that is being
	/// written, records are appended behind this position while the verification runs; they belong to the
	/// next verification, not to this one.
	/// </remarks>
	public long? LastSequenceNumber { get; private init; }

	/// <summary>
	/// Gets the instant as of which the examined range is complete.
	/// </summary>
	/// <value>
	/// The instant, by the verifying process's clock, at which the verification began reading the store, or
	/// <see langword="null"/> when nothing was examined or the store does not report it.
	/// </value>
	/// <remarks>
	/// Every record that had been committed before this instant, at a position from
	/// <see cref="FirstSequenceNumber"/> to <see cref="LastSequenceNumber"/>, in the chains the store
	/// verifies, was examined. A record committed after it was not necessarily examined even when its
	/// position lies inside that range: positions are assigned when a record is written and a record
	/// becomes visible when it is committed, so a write in progress can hold a position the verification
	/// passed over.
	/// </remarks>
	public DateTimeOffset? CoveredAsOf { get; private init; }

	/// <summary>
	/// Returns this result with a statement of which records it examined.
	/// </summary>
	/// <param name="firstSequenceNumber">The write position of the earliest record examined.</param>
	/// <param name="lastSequenceNumber">The write position of the latest record examined.</param>
	/// <param name="coveredAsOf">The instant at which the verification began reading the store.</param>
	/// <returns>A copy of this result carrying the three values.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when <see cref="Outcome"/> is <see cref="AuditIntegrityOutcome.NoEventsInScope"/>. A
	/// verification that examined nothing has no range to state.
	/// </exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// Thrown when <paramref name="firstSequenceNumber"/> is greater than
	/// <paramref name="lastSequenceNumber"/>.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Called by an audit store once it knows what it read. A result is evidence, and evidence must say what
	/// it is evidence of: the window a caller asks for is a request, and on a log that is being written the
	/// records actually examined are a subset of it. A clean result attests that no record in the stated
	/// range, committed before the stated instant, was altered, removed, inserted or reordered.
	/// </para>
	/// <para>
	/// It does not attest to records appended after the verification began, and it cannot attest that the
	/// stated last position is still the end of the log: the newest records of a chain, removed together
	/// with nothing written after them, leave nothing behind for a later verification to find. Detecting
	/// that takes a copy of the log's head kept where its writer cannot reach.
	/// </para>
	/// </remarks>
	public AuditIntegrityResult WithCoverage(
		long firstSequenceNumber,
		long lastSequenceNumber,
		DateTimeOffset coveredAsOf)
	{
		if (Outcome == AuditIntegrityOutcome.NoEventsInScope)
		{
			throw new InvalidOperationException(
				"A verification that examined no audit events has no examined range to state.");
		}

		ArgumentOutOfRangeException.ThrowIfGreaterThan(firstSequenceNumber, lastSequenceNumber);

		return this with
		{
			FirstSequenceNumber = firstSequenceNumber,
			LastSequenceNumber = lastSequenceNumber,
			CoveredAsOf = coveredAsOf
		};
	}

	/// <summary>
	/// Creates a result recording that every event in the window was examined and the hash chain held.
	/// </summary>
	/// <param name="eventsVerified">
	/// The number of events examined. May be zero: a violation can be found in a record that lies OUTSIDE the
	/// examined range. The right-edge pin verifies the record immediately following the range, and it fails
	/// precisely when records have been deleted from the end — a range truncated to nothing still has a
	/// successor to check, so the count examined is zero and the finding is real.
	/// </param>
	/// <param name="startDate"> The start of the verification period. </param>
	/// <param name="endDate"> The end of the verification period. </param>
	/// <param name="isHashChained"> Whether the store's write path chained the records that were verified. </param>
	/// <returns> A result whose <see cref="Outcome"/> is <see cref="AuditIntegrityOutcome.Verified"/>. </returns>
	/// <exception cref="ArgumentOutOfRangeException">
	/// Thrown when <paramref name="eventsVerified"/> is less than one. Verification that examined no events
	/// establishes nothing and cannot be reported as a successful verification; use
	/// <see cref="NoEventsInScope"/> for an empty window.
	/// </exception>
	public static AuditIntegrityResult Verified(
		long eventsVerified,
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		bool isHashChained)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(eventsVerified, 1L);

		return Create(
			AuditIntegrityOutcome.Verified,
			eventsVerified,
			startDate,
			endDate,
			firstViolationEventId: null,
			violationDescription: null,
			compromisedChainCount: 0,
			isHashChained);
	}

	/// <summary>
	/// Creates a result recording that the window contained no audit events, so integrity was not exercised.
	/// </summary>
	/// <param name="startDate"> The start of the verification period. </param>
	/// <param name="endDate"> The end of the verification period. </param>
	/// <returns>
	/// A result whose <see cref="Outcome"/> is <see cref="AuditIntegrityOutcome.NoEventsInScope"/> and whose
	/// <see cref="EventsVerified"/> is zero.
	/// </returns>
	/// <remarks>
	/// This is not a pass. Callers producing compliance evidence must report it as an unexamined window
	/// rather than as a successful verification.
	/// </remarks>
	public static AuditIntegrityResult NoEventsInScope(
		DateTimeOffset startDate,
		DateTimeOffset endDate) =>
		Create(
			AuditIntegrityOutcome.NoEventsInScope,
			eventsVerified: 0,
			startDate,
			endDate,
			firstViolationEventId: null,
			violationDescription: null,
			compromisedChainCount: 0,
			isHashChained: false);

	/// <summary>
	/// Creates a result recording that at least one event in the window failed verification.
	/// </summary>
	/// <param name="eventsVerified"> The number of events examined. Must be greater than zero. </param>
	/// <param name="startDate"> The start of the verification period. </param>
	/// <param name="endDate"> The end of the verification period. </param>
	/// <param name="firstViolationEventId"> The identifier of the earliest failing event. </param>
	/// <param name="violationDescription"> A description of the earliest failure. </param>
	/// <param name="compromisedChainCount">
	/// The number of the store's chaining units that failed. Must be greater than zero.
	/// </param>
	/// <param name="isHashChained"> Whether the store's write path chained the records that were verified. </param>
	/// <returns> A result whose <see cref="Outcome"/> is <see cref="AuditIntegrityOutcome.ViolationsDetected"/>. </returns>
	/// <exception cref="ArgumentOutOfRangeException">
	/// Thrown when <paramref name="eventsVerified"/> is negative or <paramref name="compromisedChainCount"/> is
	/// less than one. A reported violation always compromises at least one of the store's chaining units, but
	/// it need not have examined anything: the record whose link is broken may be the one just outside the
	/// range, which is the case a truncated tail produces and the case this detection exists for.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="firstViolationEventId"/> or <paramref name="violationDescription"/> is
	/// null, empty, or whitespace. A reported violation must identify and describe itself.
	/// </exception>
	public static AuditIntegrityResult ViolationsDetected(
		long eventsVerified,
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		string firstViolationEventId,
		string violationDescription,
		int compromisedChainCount,
		bool isHashChained)
	{
		// NOT `>= 1`. That guard read "a violation cannot be detected in an event that was never examined",
		// which the right-edge pin refutes: it verifies the record immediately FOLLOWING the range, so a range
		// emptied by a deletion still yields a real finding with nothing examined. Requiring a positive count
		// made the honest result unconstructible, so the only reachable answer for a fully truncated range was
		// to report nothing wrong — the guarantee's own detection refused by the type that reports it.
		ArgumentOutOfRangeException.ThrowIfNegative(eventsVerified);
		ArgumentException.ThrowIfNullOrWhiteSpace(firstViolationEventId);
		ArgumentException.ThrowIfNullOrWhiteSpace(violationDescription);
		ArgumentOutOfRangeException.ThrowIfLessThan(compromisedChainCount, 1);

		return Create(
			AuditIntegrityOutcome.ViolationsDetected,
			eventsVerified,
			startDate,
			endDate,
			firstViolationEventId,
			violationDescription,
			compromisedChainCount,
			isHashChained);
	}

	private static AuditIntegrityResult Create(
		AuditIntegrityOutcome outcome,
		long eventsVerified,
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		string? firstViolationEventId,
		string? violationDescription,
		int compromisedChainCount,
		bool isHashChained) =>
		new()
		{
			Outcome = outcome,
			EventsVerified = eventsVerified,
			StartDate = startDate,
			EndDate = endDate,
			VerifiedAt = DateTimeOffset.UtcNow,
			FirstViolationEventId = firstViolationEventId,
			ViolationDescription = violationDescription,
			CompromisedChainCount = compromisedChainCount,
			IsHashChained = isHashChained
		};
}
