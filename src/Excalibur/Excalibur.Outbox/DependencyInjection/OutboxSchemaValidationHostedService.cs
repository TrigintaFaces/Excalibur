// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Outbox.DependencyInjection;

/// <summary>
/// Checks, once at host start-up, that the configured outbox table carries the columns its statements bind,
/// so a table provisioned before a column existed stops the host with the remedy instead of failing on the
/// message it was most important not to lose.
/// </summary>
/// <remarks>
/// <para>
/// Start-up is the only moment at which this can be honest. A health check cannot close the gap: the host is
/// already accepting work by the time the first probe returns. Automatic migration is opt-in, so a consumer
/// who applies DDL by hand gets neither migration nor verification.
/// </para>
/// <para>
/// A stale outbox schema is the worst case this check covers, because the outbox is where a failure is
/// quietest. A column missing from the enqueue statement fails loudly, in the caller's transaction. A column
/// missing from the completion statement does not: the message is delivered and the row is never marked, so
/// it is delivered again, and nothing downstream reports anything.
/// </para>
/// <para>
/// Three outcomes. A table carrying every required column starts silently. A table that exists and is
/// missing one throws, naming the table, every missing column and the script that declares them. Anything
/// undetermined starts and is reported at error level: a table the catalog does not show, because no store
/// creates its own outbox table and one created by a later start-up step cannot be told apart here from one
/// never provisioned; and a catalog query that fails, because an unreachable database says nothing about the
/// schema. Only a definite answer refuses, so the check cannot stop a host that works. Cancellation of the
/// host's own start still propagates.
/// </para>
/// </remarks>
internal sealed partial class OutboxSchemaValidationHostedService(
	IServiceProvider services,
	OutboxSchemaProbeSource source,
	ILogger<OutboxSchemaValidationHostedService> logger) : IHostedService
{
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		if (source.Resolve(services) is not { } probe)
		{
			return;
		}

		var requirement = probe.SchemaRequirement;
		OutboxSchemaState state;
		try
		{
			state = await probe.ProbeSchemaAsync(cancellationToken).ConfigureAwait(false);
		}
#pragma warning disable CA1031 // Any failure to ask leaves the schema undetermined; only a definite answer may refuse.
		catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
		{
			// Type and message only: an exception's text carries no connection string.
			LogSchemaUnchecked(requirement.Table, failure.GetType().Name, failure.Message, requirement.Script);
			return;
		}

		if (!state.TableExists)
		{
			LogTableAbsent(requirement.Table, requirement.Script);
			return;
		}

		if (state.MissingColumns.Count > 0)
		{
			throw new InvalidOperationException(
				$"The outbox table {requirement.Table} exists but is missing "
				+ $"{string.Join(", ", state.MissingColumns)}, which its statements bind. The table was "
				+ $"provisioned before those columns were introduced. Apply {requirement.Script} to a "
				+ "database at this schema version, or add the columns exactly as it declares them, then "
				+ "restart.");
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	[LoggerMessage(LogLevel.Error,
		"The outbox table {Table} was not found at start-up, so its schema was not verified. If a later "
		+ "start-up step creates it, no action is needed; otherwise create it from {Script}. Every enqueue "
		+ "and every drain fails until the table exists.")]
	private partial void LogTableAbsent(string table, string script);

	[LoggerMessage(LogLevel.Error,
		"The outbox table {Table} could not be checked at start-up ({ErrorType}: {ErrorMessage}), so its "
		+ "schema was not verified. It must carry every column the store's statements bind; if it does not, "
		+ "apply {Script} to a database at this schema version and restart.")]
	private partial void LogSchemaUnchecked(string table, string errorType, string errorMessage, string script);
}
