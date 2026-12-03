// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;

using Dapper;

using Microsoft.Extensions.Options;

using Microsoft.Data.SqlClient;

namespace Excalibur.Compliance.SqlServer.Erasure;

/// <summary>
/// Withdraws a SQL Server-recorded retention declaration, tombstoning it rather than deleting it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A type of its own, and that is the whole point of the contract being separate.</b> Withdrawing a
/// declaration is an administrative act with an accountable actor; declaring one is a deployment. Keeping
/// them on separate types means the code that deploys cannot withdraw, because it holds no reference that
/// can. Putting both on one object would have left two interfaces over something every erasure path
/// already has, which is a separation in name only.
/// </para>
/// <para>
/// It is deliberately NOT registered by the erasure store's own registration. A consumer that needs to
/// withdraw a declaration registers this itself, which keeps the capability out of the default graph.
/// </para>
/// </remarks>
public sealed class SqlServerErasureRetentionWithdrawalAuthority : IErasureRetentionWithdrawalAuthority
{
	private readonly SqlServerErasureStoreOptions _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerErasureRetentionWithdrawalAuthority"/> class.
	/// </summary>
	/// <param name="options">The erasure store options, whose table name and timeout this shares.</param>
	/// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
	public SqlServerErasureRetentionWithdrawalAuthority(IOptions<SqlServerErasureStoreOptions> options)
	{
		ArgumentNullException.ThrowIfNull(options);
		_options = options.Value;
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// A withdrawal TOMBSTONES the row rather than deleting it, so the pair stays distinguishable from one
	/// this deployment never recorded, and the advance path — which contains no update — cannot re-create
	/// it.
	/// </para>
	/// <para>
	/// <b>The <c>withdrawn_at IS NULL</c> term is what makes a repeat withdrawal a no-op that PRESERVES the
	/// first withdrawal's actor, reason and instant.</b> Without it a second call would overwrite the audit
	/// facts of the first, and the record an auditor reads would name whoever withdrew it last rather than
	/// who decided.
	/// </para>
	/// <para>
	/// A serializable transaction holds update and key-range locks through classification. The
	/// update reports whether it tombstoned the row; a count in the same transaction reports whether the row
	/// exists at all, which is what separates "already withdrawn" from "never recorded".
	/// </para>
	/// </remarks>
	public async Task<RetentionWithdrawalOutcome> WithdrawDeclaredRetentionAsync(
		DeclaredRetentionKey declaration,
		string actor,
		string reason,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(declaration.TenantId);
		ArgumentException.ThrowIfNullOrWhiteSpace(declaration.AggregateType);
		ArgumentException.ThrowIfNullOrWhiteSpace(actor);
		ArgumentException.ThrowIfNullOrWhiteSpace(reason);

		var sql = $@"
			UPDATE {_options.FullRetentionDeclarationsTableName} WITH (UPDLOCK, HOLDLOCK)
			SET [WithdrawnAt] = @Now, [WithdrawnBy] = @Actor, [WithdrawalReason] = @Reason
			WHERE [TenantId] = @TenantId
				AND DATALENGTH([TenantId]) = DATALENGTH(@TenantId)
				AND CONVERT(VARBINARY(128), [TenantId]) = CONVERT(VARBINARY(128), @TenantId)
				AND [AggregateType] = @AggregateType
				AND DATALENGTH([AggregateType]) = DATALENGTH(@AggregateType)
				AND CONVERT(VARBINARY(1024), [AggregateType]) = CONVERT(VARBINARY(1024), @AggregateType) AND [WithdrawnAt] IS NULL;

			SELECT
				CAST(@@ROWCOUNT AS BIGINT) AS withdrawn_now,
				(SELECT COUNT_BIG(*) FROM {_options.FullRetentionDeclarationsTableName}
					WHERE [TenantId] = @TenantId
				AND DATALENGTH([TenantId]) = DATALENGTH(@TenantId)
				AND CONVERT(VARBINARY(128), [TenantId]) = CONVERT(VARBINARY(128), @TenantId)
				AND [AggregateType] = @AggregateType
				AND DATALENGTH([AggregateType]) = DATALENGTH(@AggregateType)
				AND CONVERT(VARBINARY(1024), [AggregateType]) = CONVERT(VARBINARY(1024), @AggregateType)) AS recorded_rows";

		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);

		var result = await connection.QuerySingleAsync<WithdrawalOutcomeRow>(new CommandDefinition(
			sql,
			new
			{
				declaration.TenantId,
				declaration.AggregateType,
				Actor = actor,
				Reason = reason,
				Now = DateTimeOffset.UtcNow
			},
			transaction: transaction,
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

		return result.withdrawn_now > 0
			? RetentionWithdrawalOutcome.Withdrawn
			: result.recorded_rows > 0
				? RetentionWithdrawalOutcome.AlreadyWithdrawn
				: RetentionWithdrawalOutcome.NotDeclared;
	}

	/// <summary>The two counts that together decide a withdrawal's outcome.</summary>
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class WithdrawalOutcomeRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public long withdrawn_now { get; init; }

		public long recorded_rows { get; init; }

		// ReSharper restore InconsistentNaming
	}
}
