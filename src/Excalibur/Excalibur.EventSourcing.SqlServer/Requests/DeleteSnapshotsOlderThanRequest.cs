// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Data;

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.SqlServer.Requests;

/// <summary>
/// Data request to delete snapshots older than a specific version.
/// </summary>
public sealed class DeleteSnapshotsOlderThanRequest : DataRequestBase<IDbConnection, int>
{
	/// <summary>
	/// Initializes a new instance of the <see cref="DeleteSnapshotsOlderThanRequest"/> class.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="olderThanVersion">Delete snapshots with version less than this value.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <param name="scope">
	/// The tenant scope. The tenant predicate is emitted unconditionally — an untenanted scope binds the
	/// reserved sentinel rather than omitting the term — so the prune is restricted to one partition's rows
	/// (<c>AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)</c>), so one tenant's retention policy cannot prune another tenant's
	/// snapshots of the same aggregate identifier.
	/// </param>
	/// <param name="schema">The schema name for the snapshot store table. Default: "dbo".</param>
	/// <param name="table">The snapshot store table name. Default: "EventStoreSnapshots".</param>
	public DeleteSnapshotsOlderThanRequest(
		string aggregateId,
		string aggregateType,
		long olderThanVersion,
		TenantScope scope,
		CancellationToken cancellationToken,
		string schema = "dbo",
        string table = "EventStoreSnapshots")
        : this(aggregateId, aggregateType, olderThanVersion, scope, schema, table,
            static request => connection => connection.ExecuteAsync(request.Command), cancellationToken)
    {
    }

    internal static DeleteSnapshotsOlderThanRequest CreateTyped(string aggregateId, string aggregateType, long olderThanVersion, TenantScope scope, CancellationToken cancellationToken,
        string schema = "dbo", string table = "EventStoreSnapshots") =>
        new(aggregateId, aggregateType, olderThanVersion, scope, schema, table,
            static request => connection => SqlServerParameterSet.ExecuteNonQueryAsync(connection, request.Command), cancellationToken);

    private DeleteSnapshotsOlderThanRequest(string aggregateId, string aggregateType, long olderThanVersion, TenantScope scope, string schema, string table,
        Func<DeleteSnapshotsOlderThanRequest, Func<IDbConnection, Task<int>>> execute, CancellationToken cancellationToken)
    {
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);

		var qualifiedTable = SqlTableName.Format(schema, table);
		// UNCONDITIONAL: the DDL keys on (AggregateId, AggregateType, TenantId), so a prune with no
		// tenant filter matches only a SUBSET of the key and can DELETE another tenant's rows. The
		// predicate is therefore always present — there is no unscoped form of this prune.
		//
		// Two layers, and they are easy to conflate:
		//   * TYPE layer — KeyedTenantPartition has no empty inhabitant. An untenanted purge binds the
		//     reserved untenanted partition, never an empty tenant term. An empty term is not
		//     constructable here.
		//   * STORAGE layer — that reserved partition is ENCODED as '' in this provider's column. The
		//     encoding is an implementation detail of the column, not a scope value callers can pass.
		//
		// This is the higher-consequence half of the pair: an empty tenant term on an age-predicated
		// DELETE is precisely how one tenant's retention sweep would reach every tenant's snapshots.
		// The partition type makes that statement unconstructable rather than merely discouraged.
		const string tenantPredicate = " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)";

#pragma warning disable CA2100 // Schema and table validated by SqlIdentifierValidator in SqlTableName.Format
		var sql = $"""
			DELETE FROM {qualifiedTable}
			WHERE AggregateId = @AggregateId AND DATALENGTH(AggregateId) = DATALENGTH(@AggregateId)
			  AND AggregateType = @AggregateType AND DATALENGTH(AggregateType) = DATALENGTH(@AggregateType)
			  AND Version < @Version{tenantPredicate}
			""";
#pragma warning restore CA2100

		var parameters = new SqlServerParameterSet();
		parameters.Add("@AggregateId", aggregateId);
		parameters.Add("@AggregateType", aggregateType);
		parameters.Add("@Version", olderThanVersion);
		parameters.Add("@TenantId", KeyedTenantPartition.FromScope(scope).TenantId);
		Command = CreateCommand(sql, parameters, cancellationToken: cancellationToken);

		ResolveAsync = execute(this);
	}
}
