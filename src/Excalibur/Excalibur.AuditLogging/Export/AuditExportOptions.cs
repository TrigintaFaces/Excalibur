// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.AuditLogging;

/// <summary>
/// Configures durable delivery of stored audit events to every registered <c>IAuditLogExporter</c>, for an
/// audit store that supports it (SQL Server and Postgres).
/// </summary>
/// <remarks>
/// An export intent is written in the same transaction as the audit row, one per registered exporter, and a
/// background forwarder delivers it with retry. A failing exporter never affects the audit write or another
/// exporter's delivery; after <see cref="MaxAttempts"/> its intent is dead-lettered and kept for inspection.
/// Delivery is at-least-once and unordered, so an exporter may see an event more than once, or after a later
/// one, and should treat <c>AuditEvent.EventId</c> as its idempotency key.
/// </remarks>
public sealed class AuditExportOptions
{
	/// <summary>
	/// Gets or sets the name of the export outbox table, in the audit store's schema.
	/// </summary>
	/// <value>
	/// <see langword="null"/> (the default) uses the name the provider's shipped script creates:
	/// <c>AuditExportOutbox</c> on SQL Server, <c>audit_export_outbox</c> on Postgres.
	/// </value>
	public string? TableName { get; set; }

	/// <summary>
	/// Gets or sets how many delivery attempts an intent gets before it is dead-lettered. Every claim counts,
	/// including one whose delivery never finished.
	/// </summary>
	/// <value>Defaults to 10.</value>
	public int MaxAttempts { get; set; } = 10;

	/// <summary>
	/// Gets or sets how many intents the forwarder claims per pass.
	/// </summary>
	/// <value>Defaults to 100.</value>
	public int BatchSize { get; set; } = 100;

	/// <summary>
	/// Gets or sets how long the forwarder waits after a pass that found nothing to deliver.
	/// </summary>
	/// <value>Defaults to 5 seconds.</value>
	public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(5);

	/// <summary>
	/// Gets or sets the delay before the first retry; each later retry doubles it, capped at one hour.
	/// </summary>
	/// <value>Defaults to 5 seconds. Must be positive; a delay above one hour is capped at one hour.</value>
	public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

	/// <summary>
	/// Gets or sets how long a claimed intent is reserved for the forwarder that claimed it, and how long one
	/// exporter call may run before it is abandoned and counted as a failed attempt.
	/// </summary>
	/// <value>Defaults to 5 minutes. Must exceed the slowest exporter call.</value>
	public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);
}
