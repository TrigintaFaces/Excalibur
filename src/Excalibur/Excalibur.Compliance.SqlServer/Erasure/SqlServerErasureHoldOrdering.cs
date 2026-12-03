// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Compliance.Erasure;

using Microsoft.Data.SqlClient;

namespace Excalibur.Compliance.SqlServer.Erasure;

/// <summary>
/// The lock that orders a legal hold coming into force against a key's destruction decision in one SQL
/// Server database, and the only object in this provider that can name that database as an ordering domain.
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
/// tenant, so a per-subject resource would have to be derived identically by two stores from different
/// inputs. One fixed resource cannot be derived wrongly, and hold writes are rare enough that waiting for
/// the key decisions in flight costs nothing measurable.
/// </para>
/// </remarks>
internal sealed class SqlServerErasureHoldOrdering : IErasureHoldOrdering
{
	// Fixed; shared by the erasure store and the legal-hold store of this provider. An application lock is
	// scoped to the database it is taken in.
	private const string LockResource = "Excalibur.Compliance.ErasureHoldOrder";

	private const string TakeSql =
		"""
		DECLARE @Granted INT;
		EXEC @Granted = sp_getapplock
			@Resource = @LockResource,
			@LockMode = @LockMode,
			@LockOwner = N'Transaction',
			@LockTimeout = @LockTimeoutMilliseconds;
		IF @Granted < 0 AND @FailWhenNotGranted = 1
			THROW 51020, N'The lock that orders a legal-hold write against a key destruction decision could not be taken.', 1;
		SELECT @Granted;
		""";

	private SqlServerErasureHoldOrdering(string orderingDomain) => OrderingDomain = orderingDomain;

	/// <inheritdoc />
	public string OrderingDomain { get; }

	/// <summary>
	/// Makes the lock for a connection, or nothing when the connection string does not name its database.
	/// </summary>
	/// <remarks>
	/// A connection with no initial catalog lands in the login's default database, so two stores given the
	/// same string under different logins are in different databases while their strings compare equal. The
	/// domain is therefore stated only for a database that is written down.
	/// </remarks>
	public static SqlServerErasureHoldOrdering? TryCreate(string connectionString)
	{
		var builder = new SqlConnectionStringBuilder(connectionString);

		return string.IsNullOrWhiteSpace(builder.InitialCatalog) || string.IsNullOrWhiteSpace(builder.DataSource)
			? null
			: new($"sqlserver://{builder.DataSource.ToUpperInvariant()}/{builder.InitialCatalog.ToUpperInvariant()}");
	}

	/// <summary>Takes the lock shared, for a key's destruction decision, until the transaction ends.</summary>
	public Task TakeSharedAsync(
		SqlConnection connection,
		SqlTransaction transaction,
		int commandTimeoutSeconds,
		CancellationToken cancellationToken) =>
		TakeAsync(connection, transaction, "Shared", commandTimeoutSeconds * 1000, commandTimeoutSeconds, cancellationToken);

	/// <summary>Takes the lock exclusively, for a hold write, until the transaction ends.</summary>
	/// <returns>
	/// <see langword="true"/> when the lock was not free and the write had to wait: a key's destruction
	/// decision, or another hold write, was open in this database.
	/// </returns>
	public async Task<bool> TakeExclusiveAsync(
		SqlConnection connection,
		SqlTransaction transaction,
		int commandTimeoutSeconds,
		CancellationToken cancellationToken)
	{
		// A zero timeout asks without waiting, so a refusal here is the observation that something held it.
		if (await TakeAsync(connection, transaction, "Exclusive", 0, commandTimeoutSeconds, cancellationToken)
			.ConfigureAwait(false) >= 0)
		{
			return false;
		}

		_ = await TakeAsync(
			connection, transaction, "Exclusive", commandTimeoutSeconds * 1000, commandTimeoutSeconds, cancellationToken)
			.ConfigureAwait(false);

		return true;
	}

	private static Task<int> TakeAsync(
		SqlConnection connection,
		SqlTransaction transaction,
		string lockMode,
		int lockTimeoutMilliseconds,
		int commandTimeoutSeconds,
		CancellationToken cancellationToken) =>
		connection.ExecuteScalarAsync<int>(new CommandDefinition(
			TakeSql,
			new
			{
				LockResource,
				LockMode = lockMode,
				LockTimeoutMilliseconds = lockTimeoutMilliseconds,
				FailWhenNotGranted = lockTimeoutMilliseconds > 0,
			},
			transaction,
			commandTimeout: commandTimeoutSeconds,
			cancellationToken: cancellationToken));
}
