// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Data;
using System.Data.Common;

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.SqlServer.Requests;

/// <summary>
/// Data request to load events for an aggregate from the event store.
/// </summary>
public sealed class LoadEventsRequest : DataRequestBase<IDbConnection, IReadOnlyList<StoredEvent>>
{
	/// <summary>
	/// Initializes a new instance of the <see cref="LoadEventsRequest"/> class.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="fromVersion">Load events after this version (-1 for all events).</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <param name="scope">
	/// The tenant scope. The event store is a <strong>keyed</strong> tenant table, so the query is
	/// always partitioned by a non-null tenant term: the resolved tenant when scoped, or the reserved
	/// <c>__untenanted__</c> sentinel when unscoped — routed through <see cref="KeyedTenantPartition"/>,
	/// which has no empty inhabitant. A predicate-less all-tenants query is therefore unrepresentable.
	/// </param>
	/// <param name="schema">The schema name for the event store table. Default: "dbo".</param>
	/// <param name="table">The event store table name. Default: "EventStoreEvents".</param>
	public LoadEventsRequest(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		TenantScope scope,
		CancellationToken cancellationToken,
		string schema = "dbo",
		string table = "EventStoreEvents")
		: this(aggregateId, aggregateType, fromVersion, KeyedTenantPartition.FromScope(scope), long.MaxValue, schema, table,
			static request => async connection =>
			{
				using var rows = await connection.ExecuteReaderAsync(request.Command).ConfigureAwait(false);
				return await ReadEventsAsync((DbDataReader)rows, request.Command.CancellationToken).ConfigureAwait(false);
			}, cancellationToken)
	{
	}

	internal LoadEventsRequest(
		string aggregateId, string aggregateType, long fromVersion, KeyedTenantPartition partition,
		long upToVersion, string schema, string table, CancellationToken cancellationToken)
		: this(aggregateId, aggregateType, fromVersion, partition, upToVersion, schema, table,
			static request => async connection =>
			{
				using var command = ((SqlServerParameterSet)request.Parameters).CreateCommand(connection, request.Command);
				using var rows = await command.ExecuteReaderAsync(request.Command.CancellationToken).ConfigureAwait(false);
				return await ReadEventsAsync(rows, request.Command.CancellationToken).ConfigureAwait(false);
			}, cancellationToken)
	{
	}

	internal static LoadEventsRequest CreateTyped(string aggregateId, string aggregateType, long fromVersion,
		TenantScope scope, CancellationToken cancellationToken, string schema = "dbo", string table = "EventStoreEvents") =>
		new(aggregateId, aggregateType, fromVersion, KeyedTenantPartition.FromScope(scope), long.MaxValue, schema, table, cancellationToken);

	private LoadEventsRequest(string aggregateId, string aggregateType, long fromVersion, KeyedTenantPartition partition,
		long upToVersion, string schema, string table,
		Func<LoadEventsRequest, Func<IDbConnection, Task<IReadOnlyList<StoredEvent>>>> execute, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(partition);
		ArgumentOutOfRangeException.ThrowIfNegative(upToVersion);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);

		var qualifiedTable = SqlTableName.Format(schema, table);
		// The event store is a KEYED tenant table: the read is ALWAYS partitioned by a non-null tenant
		// term. Routing through KeyedTenantPartition binds the resolved tenant when scoped, or the reserved
		// __untenanted__ sentinel when unscoped — so an un-partitioned (all-tenants) read is unconstructable
		// (no empty predicate can be emitted). COALESCE folds a legacy NULL tenant (a pre-migration
		// untenanted row not yet backfilled) to the sentinel, matching the erase/IsErased siblings; a bare
		// `= @TenantId` would miss those rows during the migration window.
		const string tenantPredicate = " AND COALESCE(TenantId, @UntenantedSentinel) = @TenantId AND DATALENGTH(COALESCE(TenantId, @UntenantedSentinel)) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), COALESCE(TenantId, @UntenantedSentinel)) = CONVERT(VARBINARY(128), @TenantId)";

#pragma warning disable CA2100 // Schema and table validated by SqlIdentifierValidator in SqlTableName.Format
		var sql = $"""
			SELECT EventId, AggregateId, AggregateType, EventType, EventData, Metadata, Version, Timestamp, ArchivedAt,
			       Position AS GlobalPosition, COALESCE(TenantId, @UntenantedSentinel) AS TenantId
			FROM {qualifiedTable}
			WHERE AggregateId = @AggregateId AND DATALENGTH(AggregateId) = DATALENGTH(@AggregateId) AND AggregateType = @AggregateType AND DATALENGTH(AggregateType) = DATALENGTH(@AggregateType) AND Version > @FromVersion AND Version <= @UpToVersion{tenantPredicate}
			ORDER BY Version ASC
			""";
#pragma warning restore CA2100

		var parameters = new SqlServerParameterSet();
		parameters.Add("@AggregateId", aggregateId);
		parameters.Add("@AggregateType", aggregateType);
		parameters.Add("@FromVersion", fromVersion);
		parameters.Add("@UpToVersion", upToVersion);
		parameters.Add("@TenantId", partition.TenantId);
		parameters.Add("@UntenantedSentinel", KeyedTenantPartition.Untenanted.TenantId);

		Command = CreateCommand(sql, parameters, cancellationToken: cancellationToken);

		ResolveAsync = execute(this);
	}

    private static async Task<IReadOnlyList<StoredEvent>> ReadEventsAsync(DbDataReader rows, CancellationToken cancellationToken)
    {
        var events = new List<StoredEvent>();
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(await ReadEventAsync(rows, cancellationToken).ConfigureAwait(false));
        }
        return events;
    }

    internal static async ValueTask<StoredEvent> ReadEventAsync(DbDataReader rows, CancellationToken cancellationToken) =>
        new StoredEvent(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
            await rows.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : (byte[])rows.GetValue(4),
            await rows.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : (byte[])rows.GetValue(5),
            rows.GetInt64(6), (DateTimeOffset)rows.GetValue(7))
        {
            ArchivedAt = await rows.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false) ? null : (DateTimeOffset)rows.GetValue(8),
            GlobalPosition = rows.GetInt64(9),
            TenantId = rows.GetString(10),
        };

}

/// <summary>
/// Row mapping for Dapper query results.
/// </summary>
/// <remarks>
/// <see cref="StoredEvent"/> cannot be materialized directly once the SELECT carries
/// <c>ArchivedAt</c>: that member is an <c>init</c> property declared OUTSIDE the positional
/// constructor, and Dapper matches a result set to a CONSTRUCTOR. Selecting the column without this row
/// type fails at runtime with "a parameterless default constructor or one matching signature ... is
/// required", which no compiler can see.
/// </remarks>
internal sealed record LoadedEventRow(
	string EventId,
	string AggregateId,
	string AggregateType,
	string EventType,
	byte[]? EventData,
	byte[]? Metadata,
	long Version,
	DateTimeOffset Timestamp,
	DateTimeOffset? ArchivedAt,
	long GlobalPosition,
	string TenantId);
