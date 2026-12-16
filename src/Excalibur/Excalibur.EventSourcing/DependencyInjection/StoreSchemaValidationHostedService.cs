// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing;

/// <summary>
/// Checks, once at host start-up, that every store whose schema validation a consumer opted into carries the
/// columns its statements bind, so a table provisioned before a column existed stops the host with the
/// remedy instead of failing every write with the provider's own missing-column error.
/// </summary>
/// <remarks>
/// <para>
/// Start-up is the only moment at which this can be honest. A health check cannot close the gap: the host is
/// already serving by the time the first probe returns, which is how an application came to start, report
/// healthy and serve traffic against a stale event-store schema. Automatic migration is opt-in, so a
/// consumer who applies DDL by hand gets neither migration nor verification.
/// </para>
/// <para>
/// Three outcomes. A table carrying every required column starts silently. A table that exists and is
/// missing one throws, naming the store, the table, every missing column and the script that declares them —
/// the remedy is a migration, and a message that does not name the gap costs the operator the diagnosis.
/// Anything undetermined starts and is reported at error level: a table the catalog does not show, because
/// no relational store creates its own table and one created by a later start-up step — a migrator hosted
/// service ordered after this one — cannot be told apart here from one never provisioned; and a catalog query
/// that fails, because an unreachable database says nothing about the schema. Only a definite answer refuses,
/// so the check cannot stop a host that works. Cancellation of the host's own start still propagates.
/// </para>
/// </remarks>
internal sealed partial class StoreSchemaValidationHostedService(
	IServiceProvider services,
	IEnumerable<StoreSchemaProbeSource> sources,
	ILogger<StoreSchemaValidationHostedService> logger) : IHostedService
{
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		foreach (var source in sources)
		{
			if (source.Resolve(services) is not { } probe)
			{
				continue;
			}

			var requirement = probe.SchemaRequirement;
			StoreSchemaState state;
			try
			{
				state = await probe.ProbeSchemaAsync(cancellationToken).ConfigureAwait(false);
			}
#pragma warning disable CA1031 // Any failure to ask leaves the schema undetermined; only a definite answer may refuse.
			catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
			{
				// Type and message only: an exception's text carries no connection string.
				LogSchemaUnchecked(
					requirement.Store, requirement.Table, failure.GetType().Name, failure.Message, requirement.Script);
				continue;
			}

			if (!state.TableExists)
			{
				LogTableAbsent(requirement.Store, requirement.Table, requirement.Script);
				continue;
			}

			if (state.MissingColumns.Count > 0)
			{
				throw new InvalidOperationException(
					$"The {requirement.Store} table {requirement.Table} exists but is missing "
					+ $"{string.Join(", ", state.MissingColumns)}, which its statements bind. The table was "
					+ $"provisioned before those columns were introduced. Apply {requirement.Script} to a "
					+ "database at this schema version, or add the columns exactly as it declares them, then "
					+ "restart.");
			}
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	[LoggerMessage(LogLevel.Error,
		"The {Store} table {Table} was not found at start-up, so its schema was not verified. If a later "
		+ "start-up step creates it, no action is needed; otherwise create it from {Script}. Every read and "
		+ "write against this store fails until the table exists.")]
	private partial void LogTableAbsent(string store, string table, string script);

	[LoggerMessage(LogLevel.Error,
		"The {Store} table {Table} could not be checked at start-up ({ErrorType}: {ErrorMessage}), so its "
		+ "schema was not verified. It must carry every column the store's statements bind; if it does not, "
		+ "apply {Script} to a database at this schema version and restart.")]
	private partial void LogSchemaUnchecked(string store, string table, string errorType, string errorMessage, string script);
}
