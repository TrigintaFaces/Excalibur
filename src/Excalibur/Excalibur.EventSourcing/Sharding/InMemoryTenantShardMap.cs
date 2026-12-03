// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;

namespace Excalibur.EventSourcing.Sharding;

/// <summary>
/// In-memory dictionary-based implementation of <see cref="ITenantShardMap"/>.
/// </summary>
/// <remarks>
/// <para>
/// Mapped tenants use an ordinal dictionary lookup without evaluating options.
/// </para>
/// <para>
/// When <see cref="ShardMapOptions.DefaultShardId"/> is configured, unknown tenants
/// route to the default shard. When null, unknown tenants throw
/// <see cref="TenantShardNotFoundException"/>.
/// </para>
/// </remarks>
internal sealed class InMemoryTenantShardMap : ITenantShardMap
{
	private readonly Dictionary<string, ShardInfo> _tenantToShard;
	private readonly Dictionary<string, ShardInfo> _shards;
	private readonly Lazy<ShardInfo?> _defaultShard;

	internal InMemoryTenantShardMap(
		Dictionary<string, ShardInfo> shards,
		Dictionary<string, string> tenantMappings,
		Func<string?> defaultShardId)
	{
		ArgumentNullException.ThrowIfNull(shards);
		ArgumentNullException.ThrowIfNull(tenantMappings);
		ArgumentNullException.ThrowIfNull(defaultShardId);

		_shards = new Dictionary<string, ShardInfo>(shards, StringComparer.Ordinal);
		foreach (var (key, shard) in _shards)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(key);
			if (shard is null || !string.Equals(key, shard.ShardId, StringComparison.Ordinal))
			{
				throw new ArgumentException("Each shard dictionary key must exactly match its ShardInfo.ShardId.", nameof(shards));
			}
		}

		// Build tenant -> shard lookup
		_tenantToShard = new Dictionary<string, ShardInfo>(
			tenantMappings.Count, StringComparer.Ordinal);

		foreach (var (tenantId, shardId) in tenantMappings)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
			if (!_shards.TryGetValue(shardId, out var shardInfo))
			{
				throw new InvalidOperationException(
					$"Tenant '{tenantId}' is mapped to shard '{shardId}' which does not exist.");
			}

			_tenantToShard[tenantId] = shardInfo;
		}

		// Do not resolve options while DI is constructing the map: the options validator depends on it.
		_defaultShard = new Lazy<ShardInfo?>(() =>
		{
			if (defaultShardId() is not { } id) { return null; }
			return _shards.TryGetValue(id, out var shard)
				? shard
				: throw new InvalidOperationException($"Default shard '{id}' does not exist in the shard map.");
		});
	}

	/// <inheritdoc />
	public ShardInfo GetShardInfo(string tenantId)
	{
		ArgumentNullException.ThrowIfNull(tenantId);

		if (_tenantToShard.TryGetValue(tenantId, out var shardInfo))
		{
			return shardInfo;
		}

		// Registry inspection must not evaluate options: options validation itself inspects this map.
		if (_defaultShard.Value is { } defaultShard)
		{
			return defaultShard;
		}

		throw new TenantShardNotFoundException(tenantId);
	}

	/// <inheritdoc />
	public ShardInfo GetShardById(string shardId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
		return _shards.TryGetValue(shardId, out var shard)
			? shard
			: throw new KeyNotFoundException($"Physical shard '{shardId}' is not registered.");
	}

	/// <inheritdoc />
	public IReadOnlyCollection<string> GetRegisteredShardIds() =>
		_shards.Keys.ToArray();
}
