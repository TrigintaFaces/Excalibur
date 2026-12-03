// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0




namespace Excalibur.Compliance;

/// <summary>
/// Represents query parameters for searching audit events.
/// </summary>
public sealed record AuditQuery
{
	/// <summary>
	/// Gets or sets the start of the time range (inclusive).
	/// </summary>
	public DateTimeOffset? StartDate { get; init; }

	/// <summary>
	/// Gets or sets the end of the time range (inclusive).
	/// </summary>
	public DateTimeOffset? EndDate { get; init; }

	/// <summary>
	/// Gets or sets the event types to filter by.
	/// </summary>
	public IReadOnlyList<AuditEventType>? EventTypes { get; init; }

	/// <summary>
	/// Gets or sets the outcomes to filter by.
	/// </summary>
	public IReadOnlyList<AuditOutcome>? Outcomes { get; init; }

	/// <summary>
	/// Gets or sets the actor ID to filter by.
	/// </summary>
	public string? ActorId { get; init; }

	/// <summary>
	/// Gets or sets the resource ID to filter by.
	/// </summary>
	public string? ResourceId { get; init; }

	/// <summary>
	/// Gets or sets the resource type to filter by.
	/// </summary>
	public string? ResourceType { get; init; }

	/// <summary>
	/// Gets or sets the minimum classification level to filter by.
	/// </summary>
	public DataClassification? MinimumClassification { get; init; }

	/// <summary>
	/// Gets or sets the application name to filter by.
	/// </summary>
	public string? ApplicationName { get; init; }

	/// <summary>
	/// Gets or sets the correlation ID to filter by.
	/// </summary>
	public string? CorrelationId { get; init; }

	/// <summary>
	/// Gets or sets the action to filter by (exact match).
	/// </summary>
	public string? Action { get; init; }

	/// <summary>
	/// Gets or sets the IP address to filter by.
	/// </summary>
	public string? IpAddress { get; init; }

	/// <summary>
	/// Gets the maximum number of records to return in one page. Default is 100.
	/// </summary>
	/// <value>A page size; a store may return fewer, and a short page does not end an enumeration.</value>
	public int MaxResults { get; init; } = 100;

	/// <summary>
	/// Gets the opaque token that continues a previous enumeration, or <see langword="null"/> to begin one.
	/// </summary>
	/// <value>A token a store previously returned, or <see langword="null"/>.</value>
	/// <remarks>
	/// <para>
	/// Keep the token and present it; do not parse or construct one. It binds the store, this query, the
	/// direction and the caller's partition, so a token presented to a different enumeration is REFUSED
	/// rather than silently answered — including one carried across a change of the caller's own
	/// authorization, which can narrow the query a store actually serves.
	/// </para>
	/// <para>
	/// <b>This replaced a skip count, and the replacement is not cosmetic.</b> An offset is a number of
	/// rows to step over, so a record inserted or deleted below the cursor between pages shifts every
	/// later row and the enumeration silently returns one record twice or not at all — in whichever
	/// direction the sort runs. A token names a POSITION, which nothing else can move. The old property
	/// was unsound in every store that implemented it, which is why it was removed rather than
	/// deprecated: no caller could have been using it correctly.
	/// </para>
	/// </remarks>
	public string? PageToken { get; init; }

	/// <summary>
	/// Gets or sets a value indicating whether to sort by timestamp descending. Default is true (newest first).
	/// </summary>
	public bool OrderByDescending { get; init; } = true;
}
