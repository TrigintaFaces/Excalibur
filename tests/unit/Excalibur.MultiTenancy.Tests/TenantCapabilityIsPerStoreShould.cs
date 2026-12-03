// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Data.CloudNative;
using Excalibur.Data.InMemory.Snapshots;
using Excalibur.Data.Sharding;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.EventSourcing.Decorators;
using Excalibur.Workflows;

using Microsoft.Extensions.Hosting;

using static Excalibur.MultiTenancy.Tests.TestDoubles;

namespace Excalibur.MultiTenancy.Tests;

/// <summary>
/// Holds the tenant-capability gate to the STORE a contract resolves to, not to the contract as a whole.
/// </summary>
/// <remarks>
/// <para>
/// A capability marker is emitted once per contract. A gate that asks only "did some provider of this
/// contract attest?" therefore starts a host holding two stores of one contract, one attested and one
/// tenant-unaware, and the unaware one then reads and writes across tenants. These arms register exactly
/// that pair, in both orders relative to <c>AddMultiTenancy</c> and under both isolation strategies, and
/// require the host start to be refused naming the contract and the unattested store's type.
/// </para>
/// <para>
/// Each contract's refusal arms are paired with a start arm over the same attested store alone, so a gate
/// that refused every host fails here as well.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class TenantCapabilityIsPerStoreShould
{
	private const string UnusedPostgres = "Host=localhost;Port=5432;Database=unused;Username=unused;Password=unused";
	private const string UnusedSqlServer = "Server=localhost;Database=unused;User Id=unused;Password=unused;TrustServerCertificate=true";
	private const string UnusedCosmos = "AccountEndpoint=https://localhost:8081/;AccountKey=dGVzdA==";

	public enum Order
	{
		Before,
		After,
	}

	public static TheoryData<string, TenantIsolationStrategy, Order> RefusalCases()
	{
		var data = new TheoryData<string, TenantIsolationStrategy, Order>();
		foreach (var (name, @case) in Cases)
		{
			foreach (var strategy in new[] { TenantIsolationStrategy.RowDiscriminator, TenantIsolationStrategy.Sharding })
			{
				// Under sharding a contract whose store does not route by shard is refused whatever its siblings
				// attest, so the per-store question only arises for the contracts sharding routes. The others are
				// held by RefuseUnderShardingAnAttestedStoreThatDoesNotRouteByShard.
				if (strategy == TenantIsolationStrategy.Sharding && !@case.ReplacedBySharding)
				{
					continue;
				}

				foreach (var order in new[] { Order.Before, Order.After })
				{
					// Sharding replaces every prior event and saga store with its routing store, so an unaware
					// one registered first is removed rather than started. That arm is held separately below.
					if (strategy == TenantIsolationStrategy.Sharding && order == Order.Before && @case.ReplacedBySharding)
					{
						continue;
					}

					data.Add(name, strategy, order);
				}
			}
		}

		return data;
	}

	public static TheoryData<string, TenantIsolationStrategy> StartCases()
	{
		var data = new TheoryData<string, TenantIsolationStrategy>();
		foreach (var (name, @case) in Cases)
		{
			data.Add(name, TenantIsolationStrategy.RowDiscriminator);
			if (@case.ReplacedBySharding)
			{
				data.Add(name, TenantIsolationStrategy.Sharding);
			}
		}

		return data;
	}

	public static TheoryData<string> UnroutedUnderShardingCases()
	{
		var data = new TheoryData<string>();
		foreach (var (name, @case) in Cases)
		{
			if (!@case.ReplacedBySharding)
			{
				data.Add(name);
			}
		}

		return data;
	}

	/// <summary>
	/// SAFETY: under sharding, the same attested store that starts under row discrimination is refused, because it
	/// keeps every tenant in one database rather than in each tenant's shard. Its row-discrimination start arm above
	/// is the liveness half.
	/// </summary>
	[Theory]
	[MemberData(nameof(UnroutedUnderShardingCases))]
	public async Task RefuseUnderShardingAnAttestedStoreThatDoesNotRouteByShard(string contract)
	{
		var @case = Cases[contract];
		var services = Compose(@case, TenantIsolationStrategy.Sharding, before: null, after: null);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));
		ex.Message.ShouldContain("route by shard");

		// The relational dead-letter queue registers only alongside its outbox, and the gate refuses on the first
		// unrouted store it reaches, which may be that outbox.
		var named = @case.Contract.Name.Split('`')[0];
		(ex.Message.Contains(named, StringComparison.Ordinal)
			|| (@case.Contract == typeof(IDeadLetterQueue) && ex.Message.Contains(nameof(IOutboxStore), StringComparison.Ordinal)))
			.ShouldBeTrue(ex.Message);
	}

	/// <summary>
	/// SAFETY: a tenant-unaware store of a contract another provider attested is refused at start.
	/// </summary>
	[Theory]
	[MemberData(nameof(RefusalCases))]
	public async Task RefuseAnUnattestedStoreBesideAnAttestedProviderOfTheSameContract(
		string contract, TenantIsolationStrategy strategy, Order order)
	{
		var @case = Cases[contract];
		var unaware = @case.Unaware();
		var services = Compose(@case, strategy, order == Order.Before ? unaware : null, order == Order.After ? unaware : null);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));

		ex.Message.ShouldContain(@case.Contract.Name.Split('`')[0]);
		if (order == Order.Before)
		{
			// Registered before AddMultiTenancy, nothing about ordering refuses it: only the per-store check
			// can, and its refusal names the concrete store a consumer has to fix.
			ex.Message.ShouldContain(unaware.GetType().Name);
		}
	}

	/// <summary>
	/// LIVENESS: the same attested provider alone starts, under each strategy it is gated under.
	/// </summary>
	[Theory]
	[MemberData(nameof(StartCases))]
	public async Task StartWhenEveryStoreOfTheContractIsAttested(string contract, TenantIsolationStrategy strategy)
	{
		var services = Compose(Cases[contract], strategy, before: null, after: null);

		await using var provider = services.BuildServiceProvider();

		await Should.NotThrowAsync(() => StartGateAsync(provider));
	}

	/// <summary>
	/// Sharding removes an unaware event or saga store registered first and routes through its own store.
	/// </summary>
	[Theory]
	[InlineData(nameof(IEventStore))]
	[InlineData(nameof(ISagaStore))]
	public async Task StartAShardingHostWhoseRoutingStoreReplacedAnEarlierUnawareStore(string contract)
	{
		var @case = Cases[contract];
		var services = Compose(@case, TenantIsolationStrategy.Sharding, before: @case.Unaware(), after: null);

		await using var provider = services.BuildServiceProvider();
		await Should.NotThrowAsync(() => StartGateAsync(provider));

		using var scope = provider.CreateScope();
		var resolved = scope.ServiceProvider.GetRequiredService(@case.Contract);
		resolved.GetType().Name.ShouldStartWith("TenantRouting");
	}

	/// <summary>
	/// SAFETY: an unaware registration shadowed by a later attested one is still refused.
	/// </summary>
	/// <remarks>
	/// The contract resolves to the later registration, but the earlier one is still served to everything that
	/// enumerates the contract, so the gate builds it from its own descriptor rather than through the container.
	/// </remarks>
	[Fact]
	public async Task RefuseAnUnawareRegistrationShadowedByALaterAttestedOne()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		var unaware = A.Fake<IInboxStore>();
		_ = services.AddSingleton(unaware);
		_ = services.AddTenantAwareStore<IInboxStore, NoopInboxStore>(
			static sp => new NoopInboxStore(sp.GetRequiredService<ITenantContext>()));
		_ = services.AddSingleton<IInboxStore>(static sp => sp.GetRequiredService<NoopInboxStore>());
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));
		ex.Message.ShouldContain(unaware.GetType().Name);
	}

	/// <summary>
	/// LIVENESS: a consumer decorator on the framework's delegating base is unwrapped to the attested store.
	/// </summary>
	[Fact]
	public async Task StartWhenADelegatingDecoratorWrapsAnAttestedStore()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddTenantAwareStore<IEventStore, NoopEventStore>(
			static sp => new NoopEventStore(sp.GetRequiredService<ITenantContext>()));
		_ = services.AddSingleton<IEventStore>(
			static sp => new ConsumerDelegatingEventStore(sp.GetRequiredService<NoopEventStore>()));
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);

		await using var provider = services.BuildServiceProvider();
		await Should.NotThrowAsync(() => StartGateAsync(provider));

		// Two layers stand between the contract and the attested store: the framework's tenant decorator and
		// the consumer's. The gate looked through both.
		var resolved = provider.GetRequiredService<IEventStore>().ShouldBeOfType<TenantScopedEventStore>();
		resolved.ShouldNotBeNull();
	}

	/// <summary>
	/// SAFETY: a decorator that hides its inner store is judged as the store, and is refused by name.
	/// </summary>
	[Fact]
	public async Task RefuseAnOpaqueDecoratorEvenWhenItWrapsAnAttestedStore()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddTenantAwareStore<IEventStore, NoopEventStore>(
			static sp => new NoopEventStore(sp.GetRequiredService<ITenantContext>()));
		_ = services.AddSingleton<IEventStore>(
			static sp => new OpaqueEventStoreDecorator(sp.GetRequiredService<NoopEventStore>()));
		_ = services.AddMultiTenancy(static o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartGateAsync(provider));
		ex.Message.ShouldContain(nameof(IEventStore));
		ex.Message.ShouldContain(nameof(OpaqueEventStoreDecorator));
	}

	/// <summary>
	/// SAFETY: the host-less path (<see cref="IStartupPrerequisiteValidator.Validate"/>) asks the same question.
	/// </summary>
	[Fact]
	public void RefuseFromTheHostlessValidationPathToo()
	{
		var @case = Cases[nameof(IInboxStore)];
		var unaware = @case.Unaware();
		var services = Compose(@case, TenantIsolationStrategy.RowDiscriminator, before: unaware, after: null);

		using var provider = services.BuildServiceProvider();

		var ex = Should.Throw<InvalidOperationException>(
			() => provider.GetRequiredService<TenantOwnedCapabilityStartupValidator>().Validate());
		ex.Message.ShouldContain(unaware.GetType().Name);
	}

	private static IServiceCollection Compose(
		ContractCase @case,
		TenantIsolationStrategy strategy,
		object? before,
		object? after)
	{
		IServiceCollection services = new ServiceCollection();
		_ = services.AddLogging();

		// A capable event store, so a row-discriminator composition always has something to scope and a
		// refusal below cannot be the "no tenant-owned store" guard.
		_ = services.AddTenantAwareStore<IEventStore, NoopEventStore>(
			static sp => new NoopEventStore(sp.GetRequiredService<ITenantContext>()));
		services.AddSingleton<IEventStore>(static sp => sp.GetRequiredService<NoopEventStore>());

		@case.AddAttested(services);

		if (before is not null)
		{
			services.Add(ServiceDescriptor.Singleton(@case.Contract, before));
		}

		_ = services.AddMultiTenancy(o => o.Strategy = strategy);

		if (strategy == TenantIsolationStrategy.Sharding)
		{
			_ = services.AddSingleton(A.Fake<ITenantStoreResolver<IEventStore>>());
			_ = services.AddSingleton(A.Fake<ITenantStoreResolver<ISagaStore>>());
		}

		if (after is not null)
		{
			services.Add(ServiceDescriptor.Singleton(@case.Contract, after));
		}

		return services;
	}

	private static Task StartGateAsync(IServiceProvider provider) =>
		provider.GetServices<IHostedService>()
			.OfType<TenantOwnedCapabilityStartupValidator>()
			.Single()
			.StartAsync(CancellationToken.None);

	// The erasure and inventory stores pseudonymize data-subject ids with a keyed hash that refuses to start
	// without a pepper.
	private static void AddPepper(IServiceCollection services) =>
		services.Configure<Excalibur.Compliance.Erasure.DataSubjectHashingOptions>(
			static o => o.Pepper = new string('p', Excalibur.Compliance.Erasure.DataSubjectHashingOptions.MinimumPepperLength));

	private static void Forward<TContract, TStore>(IServiceCollection services)
		where TContract : class
		where TStore : class, TContract =>
		services.AddSingleton<TContract>(static sp => sp.GetRequiredService<TStore>());

	private sealed record ContractCase(
		Type Contract,
		Action<IServiceCollection> AddAttested,
		Func<object> Unaware,
		bool RowDiscriminatorOnly = false,
		bool ReplacedBySharding = false);

	// One entry per tenant-owned contract the registration seam attests. Each attested store is the shipped
	// provider where one constructs without infrastructure; the saga, inbox and projection entries use a store
	// registered through the same seam, which is the property under test.
	private static readonly Dictionary<string, ContractCase> Cases = new()
	{
		[nameof(IEventStore)] = new(
			typeof(IEventStore),
			static s => s.AddInMemoryEventStore("inmemory"),
			static () => A.Fake<IEventStore>(),
			ReplacedBySharding: true),
		[nameof(ISnapshotStore)] = new(
			typeof(ISnapshotStore),
			static s => s.AddInMemorySnapshotStore(),
			static () => A.Fake<ISnapshotStore>()),
		[nameof(ISagaStore)] = new(
			typeof(ISagaStore),
			static s =>
			{
				_ = s.AddTenantAwareStore<ISagaStore, NoopSagaStore>(
					static sp => new NoopSagaStore(sp.GetRequiredService<ITenantContext>()));
				Forward<ISagaStore, NoopSagaStore>(s);
			},
			static () => A.Fake<ISagaStore>(),
			ReplacedBySharding: true),
		[nameof(IProjectionStore<>)] = new(
			typeof(IProjectionStore<TestProjection>),
			static s => s.AddTenantScopedProjectionStore<IProjectionStore<TestProjection>, TenantReadingProjectionStore<TestProjection>, IProjectionStore<object>>(
				static sp => new TenantReadingProjectionStore<TestProjection>(sp.GetRequiredService<ITenantContext>())),
			static () => A.Fake<IProjectionStore<TestProjection>>()),
		[nameof(IInboxStore)] = new(
			typeof(IInboxStore),
			static s => s.AddInMemoryInboxStore(),
			static () => A.Fake<IInboxStore>()),
		[nameof(IOutboxStore)] = new(
			typeof(IOutboxStore),
			// The IDb-factory shape: the connection-string shape opens a connection when its IDb is first
			// resolved, and the gate builds the store at start.
			static s =>
			{
				_ = s.AddSingleton(A.Fake<Excalibur.Data.IDb>());
				_ = s.AddExcalibur(static x => x.AddOutbox(static o => o.UsePostgres(
					static p => p.ConnectionFactory(static sp => sp.GetRequiredService<Excalibur.Data.IDb>()))));
			},
			static () => A.Fake<IOutboxStore>(),
			RowDiscriminatorOnly: true),
		[nameof(ICloudNativeOutboxStore)] = new(
			typeof(ICloudNativeOutboxStore),
			static s => s.AddExcalibur(static x => x.AddOutbox(static o => o.UseCosmosDb(static c => c
				.ConnectionString(UnusedCosmos).DatabaseName("outbox_unused")))),
			static () => A.Fake<ICloudNativeOutboxStore>()),
		[nameof(IErasureStore)] = new(
			typeof(IErasureStore),
			static s =>
			{
				AddPepper(s);
				_ = s.AddPostgresErasureStore(static o => o.ConnectionString = UnusedPostgres);
			},
			static () => A.Fake<IErasureStore>()),
		[nameof(ILegalHoldStore)] = new(
			typeof(ILegalHoldStore),
			static s => s.AddPostgresLegalHoldStore(static o => o.ConnectionString = UnusedPostgres),
			static () => A.Fake<ILegalHoldStore>()),
		[nameof(IDataInventoryStore)] = new(
			typeof(IDataInventoryStore),
			static s =>
			{
				AddPepper(s);
				_ = s.AddPostgresDataInventoryStore(static o => o.ConnectionString = UnusedPostgres);
			},
			static () => A.Fake<IDataInventoryStore>()),
		[nameof(IComplianceStore)] = new(
			typeof(IComplianceStore),
			static s => s.AddPostgresComplianceStore(static o => o.ConnectionString = UnusedPostgres),
			static () => A.Fake<IComplianceStore>()),
		[nameof(IAuditStore)] = new(
			typeof(IAuditStore),
			static s => s.AddAuditLogging(),
			static () => A.Fake<IAuditStore>()),
		[nameof(IDeadLetterStore)] = new(
			typeof(IDeadLetterStore),
			static s => s.AddInMemoryDeadLetterStore(),
			static () => A.Fake<IDeadLetterStore>()),
		[nameof(IDeadLetterQueue)] = new(
			typeof(IDeadLetterQueue),
			static s => s.AddExcalibur(static x => x.AddOutbox(static o => o
				.UseSqlServer(static q => q.ConnectionString(UnusedSqlServer))
				.WithSqlServerDeadLetterQueue(static d => d.ConnectionString = UnusedSqlServer))),
			static () => A.Fake<IDeadLetterQueue>()),
		[nameof(IWorkflowSignalInbox)] = new(
			typeof(IWorkflowSignalInbox),
			static s => s.AddWorkflows(),
			static () => A.Fake<IWorkflowSignalInbox>()),
	};

	/// <summary>A consumer decorator built on the framework's delegating base.</summary>
	private sealed class ConsumerDelegatingEventStore(IEventStore inner) : DelegatingEventStore(inner);

	/// <summary>A consumer decorator that does not expose the store it wraps.</summary>
	private sealed class OpaqueEventStoreDecorator(IEventStore inner) : IEventStore
	{
		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			inner.LoadAsync(aggregateId, aggregateType, cancellationToken);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken) =>
			inner.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken);

		public ValueTask<AppendResult> AppendAsync(
			string aggregateId, string aggregateType, IEnumerable<EventData> events,
			long expectedVersion, CancellationToken cancellationToken) =>
			inner.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken);
	}
}
