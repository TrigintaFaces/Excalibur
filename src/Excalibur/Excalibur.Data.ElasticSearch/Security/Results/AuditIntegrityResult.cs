// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Represents the result of an audit log integrity validation operation.
/// </summary>
/// <remarks>
/// The verdict is not an input. <see cref="IsValid" /> is derived from what the validation counted and
/// reported, so a result cannot claim validity beside a corrupted event or an error.
/// </remarks>
public sealed class AuditIntegrityResult
{
	/// <summary>
	/// Initializes a new instance of the <see cref="AuditIntegrityResult" /> class.
	/// </summary>
	/// <param name="validationId"> The unique identifier for this validation operation. </param>
	/// <param name="totalEventsValidated"> The total number of events validated. </param>
	/// <param name="corruptedEvents"> The number of corrupted events found. </param>
	/// <exception cref="ArgumentOutOfRangeException">
	/// Thrown when a count is negative, or when more events are reported corrupted than were validated.
	/// </exception>
	public AuditIntegrityResult(Guid validationId, long totalEventsValidated, long corruptedEvents)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(totalEventsValidated);
		ArgumentOutOfRangeException.ThrowIfNegative(corruptedEvents);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(corruptedEvents, totalEventsValidated);

		ValidationId = validationId;
		TotalEventsValidated = totalEventsValidated;
		CorruptedEvents = corruptedEvents;
	}

	/// <summary>
	/// Gets the unique identifier for this validation operation.
	/// </summary>
	/// <value>
	/// The unique identifier for this validation operation.
	/// </value>
	public Guid ValidationId { get; }

	/// <summary>
	/// Gets a value indicating whether the audit logs passed integrity validation.
	/// </summary>
	/// <value>
	/// <see langword="true" /> only when no corrupted event was counted, no corrupted event is listed in
	/// <see cref="CorruptedEventIds" />, and <see cref="Errors" /> is empty. A validation that reported
	/// an error has not established that the log is intact, so it does not read as valid.
	/// </value>
	public bool IsValid => CorruptedEvents == 0 && CorruptedEventIds.Count == 0 && Errors.Count == 0;

	/// <summary>
	/// Gets the total number of events validated.
	/// </summary>
	/// <value>
	/// The total number of events validated.
	/// </value>
	public long TotalEventsValidated { get; }

	/// <summary>
	/// Gets the number of corrupted events found.
	/// </summary>
	/// <value>
	/// The number of corrupted events found.
	/// </value>
	public long CorruptedEvents { get; }

	/// <summary>
	/// Gets the timestamp when this validation was performed.
	/// </summary>
	/// <value>
	/// The timestamp when this validation was performed.
	/// </value>
	public DateTimeOffset ValidatedAt { get; } = DateTimeOffset.UtcNow;

	/// <summary>
	/// Gets the validation execution time in milliseconds.
	/// </summary>
	/// <value>
	/// The validation execution time in milliseconds.
	/// </value>
	public long ExecutionTimeMs { get; init; }

	/// <summary>
	/// Gets the detailed validation message.
	/// </summary>
	/// <value>
	/// The detailed validation message.
	/// </value>
	public string? Message { get; init; }

	/// <summary>
	/// Gets the list of corrupted event IDs.
	/// </summary>
	/// <value>
	/// The list of corrupted event IDs.
	/// </value>
	public IReadOnlyList<string> CorruptedEventIds { get; init; } = Array.Empty<string>();

	/// <summary>
	/// Gets additional validation details.
	/// </summary>
	/// <value>
	/// Additional validation details.
	/// </value>
	public IReadOnlyDictionary<string, object> Details { get; init; } = new Dictionary<string, object>(StringComparer.Ordinal);

	/// <summary>
	/// Gets any errors encountered during validation.
	/// </summary>
	/// <value>
	/// Any errors encountered during validation.
	/// </value>
	public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}
