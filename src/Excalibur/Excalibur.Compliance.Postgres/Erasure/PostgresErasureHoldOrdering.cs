// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Compliance.Erasure;

using Npgsql;

namespace Excalibur.Compliance.Postgres.Erasure;

/// <summary>
/// The lock that orders a legal hold coming into force against a key's destruction decision in one
/// PostgreSQL database, and the only object in this provider that can name that database as an ordering
/// domain.
/// </summary>
/// <remarks>
/// <para>
/// A key decision takes the lock SHARED for the length of its transaction; a hold write takes it EXCLUSIVE.
/// Decisions therefore never wait for each other, and a hold write waits for every decision already in
/// flight and holds back every decision that starts after it until it commits.
/// </para>
/// <para>
/// <b>The capability and the lock are one object.</b> A store presents <see cref="IErasureHoldOrdering"/> by
/// handing out the instance it takes the lock through, and an instance exists only for a connection string
/// that names its database. There is no way to state a domain without holding the means to lock it.
/// </para>
/// <para>
/// Database-wide rather than per data subject on purpose: a hold names a subject by a keyed hash or by a
/// tenant, so a per-subject key would have to be derived identically by two stores from different inputs.
/// One fixed key cannot be derived wrongly, and hold writes are rare enough that waiting for the key
/// decisions in flight costs nothing measurable.
/// </para>
/// </remarks>
internal sealed class PostgresErasureHoldOrdering : IErasureHoldOrdering
{
	// Fixed and arbitrary; shared by the erasure store and the legal-hold store of this provider. "EXLHOLD1".
	private const long LockKey = 0x4558_4C48_4F4C_4431;

	private PostgresErasureHoldOrdering(string orderingDomain) => OrderingDomain = orderingDomain;

	/// <inheritdoc />
	public string OrderingDomain { get; }

	/// <summary>
	/// Makes the lock for a connection, or nothing when the connection string does not name its database.
	/// </summary>
	/// <remarks>
	/// A connection with no database lands in the one named after its user, so two stores given the same
	/// string under different logins are in different databases while their strings compare equal. The
	/// domain is therefore stated only for a database that is written down.
	/// </remarks>
	public static PostgresErasureHoldOrdering? TryCreate(string connectionString)
	{
		var builder = new NpgsqlConnectionStringBuilder(connectionString);

		return string.IsNullOrWhiteSpace(builder.Database) || string.IsNullOrWhiteSpace(builder.Host)
			? null
			: new(string.Create(
				System.Globalization.CultureInfo.InvariantCulture,
				$"postgres://{builder.Host.ToUpperInvariant()}:{builder.Port}/{builder.Database}"));
	}

	/// <summary>Takes the lock shared, for a key's destruction decision, until the transaction ends.</summary>
	public Task TakeSharedAsync(
		NpgsqlConnection connection,
		NpgsqlTransaction transaction,
		int commandTimeoutSeconds,
		CancellationToken cancellationToken) =>
		connection.ExecuteAsync(new CommandDefinition(
			"SELECT pg_advisory_xact_lock_shared(@LockKey)",
			new { LockKey },
			transaction,
			commandTimeout: commandTimeoutSeconds,
			cancellationToken: cancellationToken));

	/// <summary>Takes the lock exclusively, for a hold write, until the transaction ends.</summary>
	/// <returns>
	/// <see langword="true"/> when the lock was not free and the write had to wait: a key's destruction
	/// decision, or another hold write, was open in this database.
	/// </returns>
	public async Task<bool> TakeExclusiveAsync(
		NpgsqlConnection connection,
		NpgsqlTransaction transaction,
		int commandTimeoutSeconds,
		CancellationToken cancellationToken)
	{
		if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
			"SELECT pg_try_advisory_xact_lock(@LockKey)",
			new { LockKey },
			transaction,
			commandTimeout: commandTimeoutSeconds,
			cancellationToken: cancellationToken)).ConfigureAwait(false))
		{
			return false;
		}

		_ = await connection.ExecuteAsync(new CommandDefinition(
			"SELECT pg_advisory_xact_lock(@LockKey)",
			new { LockKey },
			transaction,
			commandTimeout: commandTimeoutSeconds,
			cancellationToken: cancellationToken)).ConfigureAwait(false);

		return true;
	}
}
