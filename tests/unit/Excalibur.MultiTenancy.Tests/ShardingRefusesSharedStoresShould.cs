// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;

using Microsoft.Extensions.Hosting;

using static Excalibur.MultiTenancy.Tests.TestDoubles;

namespace Excalibur.MultiTenancy.Tests;

/// <summary>
/// Holds the sharding strategy to its own promise: each tenant's rows live in the store of that tenant's shard.
/// </summary>
/// <remarks>
/// A tenant-owned store that keeps every tenant in one shared database satisfies the row-level capability
/// gate, so before this arm a sharded host started with its inbox, outbox, snapshots and the rest commingled
/// in one database while its event store was physically separated. These arms require that host to be
/// refused, and require a host whose every tenant-owned store routes by shard to start.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class ShardingRefusesSharedStoresShould
{
	private const string UnusedSqlServer = "Server=localhost;Database=unused;User Id=unused;Password=unused;TrustServerCertificate=true";

	/// <summary>SAFETY: a shared inbox under sharding is refused, naming the contract and the store.</summary>
	[Fact]
	public async Task RefuseASharedInboxStore()
	{
		var services = ShardedHost();
		_ = services.AddInMemoryInboxStore();
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.Sharding);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));
		ex.Message.ShouldContain(nameof(IInboxStore));
		ex.Message.ShouldContain("shard");
	}

	/// <summary>SAFETY: a shared relational outbox under sharding is refused.</summary>
	[Fact]
	public async Task RefuseASharedOutboxStore()
	{
		var services = ShardedHost();
		_ = services.AddExcalibur(static x => x.AddOutbox(static o => o.UseSqlServer(static q => q.ConnectionString(UnusedSqlServer))));
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.Sharding);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));
		ex.Message.ShouldContain(nameof(IOutboxStore));
		ex.Message.ShouldContain("shard");
	}

	/// <summary>SAFETY: a shared snapshot store under sharding is refused.</summary>
	[Fact]
	public async Task RefuseASharedSnapshotStore()
	{
		var services = ShardedHost();
		_ = services.AddInMemorySnapshotStore();
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.Sharding);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));
		ex.Message.ShouldContain(nameof(ISnapshotStore));
	}

	/// <summary>SAFETY: row discrimination still admits the same shared inbox, so the refusal is sharding's alone.</summary>
	[Fact]
	public async Task StillStartASharedInboxUnderRowDiscrimination()
	{
		var services = ShardedHost();
		_ = services.AddInMemoryInboxStore();
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);

		await using var provider = services.BuildServiceProvider();

		await Should.NotThrowAsync(() => StartGateAsync(provider));
	}

	/// <summary>LIVENESS: a sharded host whose only tenant-owned store is the routed event store starts.</summary>
	[Fact]
	public async Task StartWhenEveryTenantOwnedStoreRoutesByShard()
	{
		var services = ShardedHost();
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.Sharding);

		await using var provider = services.BuildServiceProvider();

		await Should.NotThrowAsync(() => StartGateAsync(provider));
	}

	/// <summary>LIVENESS: a consumer's own inbox that declares shard routing is admitted under sharding.</summary>
	[Fact]
	public async Task StartWhenAnInboxDeclaresShardRouting()
	{
		var services = ShardedHost();
		_ = services.AddTenantAwareStore<IInboxStore, ShardRoutedInboxStore>(
			static sp => new ShardRoutedInboxStore(sp.GetRequiredService<ITenantContext>()));
		_ = services.AddSingleton<IInboxStore>(static sp => sp.GetRequiredService<ShardRoutedInboxStore>());
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.Sharding);

		await using var provider = services.BuildServiceProvider();

		await Should.NotThrowAsync(() => StartGateAsync(provider));
	}

	private static ServiceCollection ShardedHost()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddTenantAwareStore<IEventStore, NoopEventStore>(
			static sp => new NoopEventStore(sp.GetRequiredService<ITenantContext>()));
		_ = services.AddSingleton<IEventStore>(static sp => sp.GetRequiredService<NoopEventStore>());
		_ = services.AddSingleton(A.Fake<ITenantStoreResolver<IEventStore>>());
		return services;
	}

	private static Task StartGateAsync(IServiceProvider provider) =>
		provider.GetServices<IHostedService>()
			.OfType<TenantOwnedCapabilityStartupValidator>()
			.Single()
			.StartAsync(CancellationToken.None);

	/// <summary>A consumer inbox that routes by shard; its behaviour is irrelevant to the gate.</summary>
	private sealed class ShardRoutedInboxStore(ITenantContext tenantContext) : IInboxStore, ITenantShardRoutedStore
	{
		private readonly NoopInboxStore _inner = new(tenantContext);

		public ValueTask<InboxEntry> CreateEntryAsync(
			string messageId, string handlerType, string messageType, byte[] payload,
			IDictionary<string, object> metadata, CancellationToken cancellationToken) =>
			_inner.CreateEntryAsync(messageId, handlerType, messageType, payload, metadata, cancellationToken);

		public ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			_inner.MarkProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			_inner.TryMarkAsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			_inner.IsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			_inner.GetEntryAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken) =>
			_inner.MarkFailedAsync(messageId, handlerType, errorMessage, cancellationToken);
	}
}
