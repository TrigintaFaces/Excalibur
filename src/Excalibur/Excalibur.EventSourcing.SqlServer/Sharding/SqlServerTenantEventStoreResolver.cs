// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Data.Sharding;
using Excalibur.EventSourcing.Sharding;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.SqlServer.DependencyInjection;
using Excalibur.EventSourcing.SqlServer.Requests;
using MsOptions = Microsoft.Extensions.Options.Options;
using Excalibur.Dispatch;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.SqlServer.Sharding;

/// <summary>
/// Resolves <see cref="IEventStore"/> instances per tenant shard for SQL Server.
/// </summary>
/// <remarks>
/// <para>
/// Store instances are cached per shard ID using a <see cref="ConcurrentDictionary{TKey,TValue}"/>.
/// ADO.NET handles per-connection-string pooling, so creating one
/// <see cref="SqlServerEventStore"/> per shard is safe and lightweight.
/// </para>
/// </remarks>
internal sealed class SqlServerTenantEventStoreResolver : ITenantStoreResolver<IEventStore>, ITenantShardReadinessProbe, IDisposable
{
	private readonly ITenantShardMap _shardMap;
	private readonly TenantShardBindingCache _bindings = new();
	private readonly Func<ShardInfo, ShardReadinessBinding> _bindingFactory;
	private readonly ILoggerFactory _loggerFactory;
	private readonly ITenantContext _tenantContext;

	internal SqlServerTenantEventStoreResolver(
		ITenantShardMap shardMap,
		ILoggerFactory loggerFactory,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(shardMap);
		ArgumentNullException.ThrowIfNull(loggerFactory);
		ArgumentNullException.ThrowIfNull(tenantContext);

		_shardMap = shardMap;
		_bindingFactory = CreateBinding;
		_loggerFactory = loggerFactory;
		_tenantContext = tenantContext;
	}

	/// <inheritdoc />
	public IEventStore Resolve(string tenantId)
	{
		var shardInfo = _shardMap.GetShardInfo(tenantId);
		return GetBinding(shardInfo).Store;
	}

	/// <inheritdoc />
	public void Dispose() => _bindings.Dispose();

	/// <inheritdoc />
	public Task ProbeShardAsync(string shardId, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		return GetBinding(_shardMap.GetShardById(shardId)).Probe(cancellationToken);
	}

	private ShardReadinessBinding GetBinding(ShardInfo shardInfo) => _bindings.Get(shardInfo, _bindingFactory);


	private ShardReadinessBinding CreateBinding(ShardInfo shardInfo) => ShardReadinessBinding.Construct(resources =>
	{
		var schema = shardInfo.RequireCoordinate(shardInfo.SchemaName, nameof(ShardInfo.SchemaName));
		var connectionString = shardInfo.ConnectionString;
		_ = SqlTableName.Format(schema, "EventStoreEvents");
		_ = new SqlConnectionStringBuilder(connectionString);

		var reader = new SqlServerGlobalStreamQuery(() => new SqlConnection(connectionString),
			MsOptions.Create(new SqlServerEventSourcingOptions { EventStoreSchema = schema, EventStoreTable = "EventStoreEvents" }));
		// ShardInfo declares this endpoint as the shard's primary. Every operation owns a fresh
		// closed connection to that captured endpoint, including independent authoritative reads.
		var store = SqlServerEventStore.CreateWithOwnedPrimaryConnectionFactory(
				() => new SqlConnection(connectionString),
				_loggerFactory.CreateLogger<SqlServerEventStore>(),
				tenantContext: _tenantContext,
				schema: schema);

		return resources.Complete(store, async token =>
		{
			_ = await reader.ReadAllAsync(GlobalStreamPosition.Start, 1, token).ConfigureAwait(false);
		});
	});
}
