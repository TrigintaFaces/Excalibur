// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Npgsql;

namespace Excalibur.Cdc.Postgres;

/// <summary>
/// Detects a replication slot that was lost after the processor saved a position.
/// </summary>
internal static class PostgresLostReplicationSlot
{
	/// <summary>
	/// Returns the refusal to throw when the slot is missing, or <see langword="null"/> when it exists.
	/// </summary>
	/// <param name="options">The processor options naming the slot and the connection.</param>
	/// <param name="savedPosition">The processor's saved position; the caller has established it is valid.</param>
	/// <param name="cancellationToken">Cancels the catalog read.</param>
	/// <returns>A <see cref="CdcStalePositionException"/> describing the lost slot, or <see langword="null"/>.</returns>
	public static async Task<Exception?> DetectAsync(
		PostgresCdcOptions options,
		PostgresCdcPosition savedPosition,
		CancellationToken cancellationToken)
	{
		// A replication connection cannot run an ordinary query, so the catalog is read on a regular one.
		var connection = new NpgsqlConnection(options.ConnectionString);
		await using (connection.ConfigureAwait(false))
		{
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
			var command = new NpgsqlCommand(
				"SELECT EXISTS (SELECT 1 FROM pg_replication_slots WHERE slot_name = $1)",
				connection);
			await using (command.ConfigureAwait(false))
			{
				_ = command.Parameters.AddWithValue(options.ReplicationSlotName);
				if ((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
				{
					return null;
				}
			}
		}

		return new CdcStalePositionException(new CdcPositionResetEventArgs
		{
			ProcessorId = options.ProcessorId,
			ProviderType = "Postgres",
			CaptureInstance = options.ReplicationSlotName,
			ReasonCode = PostgresStalePositionReasonCodes.ReplicationSlotInvalid,
			ReasonMessage =
				$"Replication slot '{options.ReplicationSlotName}' does not exist, but processor " +
				$"'{options.ProcessorId}' has a saved position at {savedPosition.LsnString}. Re-creating the slot " +
				"would start at the current WAL position and skip every change committed while it was missing. " +
				"Restore the slot, or clear this processor's state in the CDC state store to accept the gap and " +
				"start again.",
			StalePosition = Encoding.ASCII.GetBytes(savedPosition.LsnString),
			Strategy = StalePositionRecoveryStrategy.Throw,
		});
	}
}
