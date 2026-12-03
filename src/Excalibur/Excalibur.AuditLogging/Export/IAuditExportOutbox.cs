// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Compliance;

namespace Excalibur.AuditLogging;

/// <summary>
/// A relational audit store's export outbox, as <see cref="AuditExportForwarder"/> drives it.
/// </summary>
/// <remarks>
/// <para>
/// Each implementation writes intents in its store's own transaction and owes the same claim protocol: a claim
/// sets a lease and a fresh token and counts as an attempt; it takes only due, live, undelivered intents for the
/// exporters this process has, after dead-lettering any whose attempts are spent; and every renew, complete and
/// fail matches the token the intent was claimed under, so a claimant whose lease lapsed cannot act on it.
/// </para>
/// <para>
/// The integration suite that pins this protocol runs the same arms against every implementation.
/// </para>
/// </remarks>
internal interface IAuditExportOutbox
{
	/// <summary>Gets the exporters every stored event is queued for, and the only ones this process delivers to.</summary>
	IReadOnlyList<string> ExporterNames { get; }

	/// <summary>Refuses with a message naming the table and its script when the outbox table does not exist.</summary>
	Task EnsureTableExistsAsync(CancellationToken cancellationToken);

	/// <summary>Claims due intents; see the remarks on this interface for the protocol.</summary>
	Task<IReadOnlyList<ExportIntent>> ClaimAsync(CancellationToken cancellationToken);

	/// <summary>Extends the lease of an intent this claim still holds and whose lease is live.</summary>
	/// <returns><see langword="true"/> if the claim still holds the intent; otherwise it must not be delivered.</returns>
	Task<bool> RenewAsync(ExportIntent intent, CancellationToken cancellationToken);

	/// <summary>Removes a delivered intent, if this claim still holds it.</summary>
	/// <returns>The number of intents removed: 1, or 0 if the claim no longer held it.</returns>
	Task<int> CompleteAsync(ExportIntent intent, CancellationToken cancellationToken);

	/// <summary>
	/// Records a failed attempt, if this claim still holds the intent: schedules the retry with exponential
	/// backoff, or dead-letters it once it has used <see cref="AuditExportOptions.MaxAttempts"/> or when
	/// <paramref name="permanent"/>.
	/// </summary>
	/// <returns>Whether the intent was dead-lettered, or <see langword="null"/> if the claim no longer held it.</returns>
	Task<bool?> FailAsync(ExportIntent intent, string error, bool permanent, CancellationToken cancellationToken);
}

/// <summary>One claimed export intent.</summary>
internal sealed class ExportIntent
{
	public long OutboxId { get; init; }

	public string EventId { get; init; } = string.Empty;

	public string ExporterName { get; init; } = string.Empty;

	public string Payload { get; init; } = string.Empty;

	/// <summary>Gets the attempt number this claim is, counting from 1.</summary>
	public int Attempts { get; init; }

	public Guid ClaimToken { get; init; }
}

/// <summary>What every outbox shares: the exporter set, the payload encoding and the backoff.</summary>
internal static class AuditExport
{
	/// <summary>The width of the exporter-name column in every shipped outbox script.</summary>
	internal const int MaxExporterNameLength = 200;

	/// <summary>
	/// The distinct exporter names, refusing at startup a name the outbox column cannot hold: otherwise every
	/// audit write would fail its transaction on it.
	/// </summary>
	public static IReadOnlyList<string> ExporterNames(IEnumerable<IAuditLogExporter> exporters)
	{
		string[] names = [.. exporters.Select(e => e.Name).Distinct(StringComparer.Ordinal)];
		foreach (var name in names)
		{
			if (string.IsNullOrWhiteSpace(name) || name.Length > MaxExporterNameLength)
			{
				throw new InvalidOperationException(
					$"An audit exporter's Name must be 1 to {MaxExporterNameLength} characters to be exported durably; " +
					$"'{(name.Length > 40 ? name[..40] + "..." : name)}' is not.");
			}
		}

		return names;
	}

	/// <summary>Encodes the event an intent carries.</summary>
	public static string Serialize(AuditEvent auditEvent) =>
		JsonSerializer.Serialize(auditEvent, AuditExportJsonContext.Default.AuditEvent);

	/// <summary>Reads the audit event an intent carries.</summary>
	/// <exception cref="JsonException">The payload is not an audit event.</exception>
	public static AuditEvent ReadEvent(ExportIntent intent) =>
		JsonSerializer.Deserialize(intent.Payload, AuditExportJsonContext.Default.AuditEvent)
		?? throw new JsonException($"Export intent {intent.OutboxId} carries no audit event.");

	/// <summary>The retry delay after attempt <paramref name="attempt"/>: doubling, capped at one hour.</summary>
	public static TimeSpan RetryDelay(AuditExportOptions options, int attempt) =>
		TimeSpan.FromTicks((long)Math.Min(
			options.RetryBaseDelay.Ticks * Math.Pow(2, Math.Min(Math.Max(attempt - 1, 0), 20)),
			TimeSpan.FromHours(1).Ticks));

	/// <summary>The lease, in milliseconds, as the outbox statements bind it.</summary>
	public static int LeaseMilliseconds(AuditExportOptions options) =>
		(int)Math.Min(options.LeaseDuration.TotalMilliseconds, int.MaxValue);

	/// <summary>The error text an outbox stores, truncated to its column.</summary>
	public static string StoredError(string error) => error.Length > 2000 ? error[..2000] : error;
}

[JsonSerializable(typeof(AuditEvent))]
internal sealed partial class AuditExportJsonContext : JsonSerializerContext
{
}
