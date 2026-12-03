// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Represents an audit log integrity result.
/// </summary>
/// <remarks>
/// The verdict is not an input. <see cref="IsValid" /> is derived from the corrupted-event count, so a
/// result cannot claim validity beside a corrupted event.
/// </remarks>
public sealed class AuditLogIntegrityResult
{
	/// <summary>
	/// Initializes a new instance of the <see cref="AuditLogIntegrityResult" /> class.
	/// </summary>
	/// <param name="totalEvents"> The total number of events checked. </param>
	/// <param name="corruptedEvents"> The number of corrupted events found. </param>
	/// <param name="message"> A descriptive message about the integrity check result. </param>
	/// <exception cref="ArgumentOutOfRangeException">
	/// Thrown when a count is negative, or when more events are reported corrupted than were checked.
	/// </exception>
	public AuditLogIntegrityResult(int totalEvents, int corruptedEvents, string message)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(totalEvents);
		ArgumentOutOfRangeException.ThrowIfNegative(corruptedEvents);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(corruptedEvents, totalEvents);

		TotalEvents = totalEvents;
		CorruptedEvents = corruptedEvents;
		Message = message;
	}

	/// <summary>
	/// Gets a value indicating whether the audit log integrity check passed.
	/// </summary>
	/// <value> <c> true </c> when no corrupted event was found; otherwise, <c> false </c>. </value>
	public bool IsValid => CorruptedEvents == 0;

	/// <summary>
	/// Gets the total number of events that were checked for integrity.
	/// </summary>
	/// <value> The total number of audit events checked. </value>
	public int TotalEvents { get; }

	/// <summary>
	/// Gets the number of corrupted events found during the integrity check.
	/// </summary>
	/// <value> The number of corrupted audit events. </value>
	public int CorruptedEvents { get; }

	/// <summary>
	/// Gets a descriptive message about the integrity check result.
	/// </summary>
	/// <value> A message describing the audit log integrity check outcome. </value>
	public string Message { get; }
}
