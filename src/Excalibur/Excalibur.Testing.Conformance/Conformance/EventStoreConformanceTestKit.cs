// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


#pragma warning disable IDE0007 // Use implicit type (var)
#pragma warning disable IDE0270 // Null check can be simplified

using System.Data;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Queries;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Abstract base class for IEventStore conformance testing.
/// </summary>
/// <remarks>
/// <para>
/// Inherit from this class and implement
/// <see cref="ConfigureProvider(IServiceCollection)"/> to verify that your event
/// store implementation conforms to the IEventStore contract.
/// </para>
/// <para>
/// The test kit uses the abstract class pattern to provide shared test helpers
/// while allowing each provider to supply its own store factory and cleanup logic.
/// </para>
/// <para>
/// <b>This kit is trim-excluded, not trim-safe, and that is a statement about the event-store contract
/// rather than about the kit.</b> The arms append serialized fixture events and read them back through the store, and a conformant store deserializes the event payload into the consumer's own event types. No annotation on this kit can reach
/// those types, so a deriving suite must itself carry
/// <see cref="System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute"/> — or suppress the
/// warning deliberately — when it is compiled with the trim analyzer enabled. Overriding an arm
/// rather than wrapping it requires the same annotation on the override. A trimmed test host is not
/// a supported configuration for this kit.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public class SqlServerEventStoreConformanceTests : EventStoreConformanceTestKit
/// {
///     private readonly SqlServerFixture _fixture;
///
///     protected override void ConfigureProvider(IServiceCollection services) =&gt;
///         services.AddExcalibur(x =&gt; x.AddEventSourcing(es =&gt; es.UseSqlServer(_fixture.ConnectionString)));
///
///     protected override async Task CleanupAsync() =>
///         await _fixture.CleanupAsync();
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
	Justification = "Test method naming convention")]
[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(
	"Event-store conformance arms append domain events and read them back through the store, which deserializes the payload into the consumer's own event types reflectively. A trimmed test host is not a supported configuration for this kit.")]
public abstract class EventStoreConformanceTestKit : ConformanceTestKit
{
	private const string DefaultAggregateType = "TestAggregate";

	/// <summary>
	/// Registers the provider under test into <paramref name="services"/> using the provider's OWN public
	/// registration extension.
	/// </summary>
	/// <param name="services">The service collection the provider registers itself into.</param>
	/// <remarks>
	/// <para>
	/// <strong>The kit never accepts a constructed store.</strong> It resolves
	/// <see cref="IEventStore"/> from a real container built from these registrations, so what every
	/// arm asserts against is <em>the object the provider's own registration actually produces</em> — the
	/// thing a consumer gets — rather than an instance a conformance-test author assembled by hand.
	/// </para>
	/// <para>
	/// That distinction is the whole point. A seam returning a store lets an author wrap a store which has
	/// no tenancy of its own in a scoping decorator and satisfy every isolation arm; the kit would then
	/// certify the composition while the reader believes it certified the provider. Because the kit
	/// resolves rather than receives, that is not expressible: if the registration wires a decorator, that
	/// is genuinely what a consumer gets and certifying it is correct; if it does not, the bare store is
	/// what gets tested.
	/// </para>
	/// <para>
	/// Implement this by calling the provider's shipped extension and nothing else, e.g.
	/// <c>services.AddExcalibur(x =&gt; x.AddEventSourcing(es =&gt; es.UseSqlServer(connectionString)))</c>.
	/// Registering the store by hand here reintroduces exactly the hole this seam closes.
	/// </para>
	/// <para>
	/// An <see cref="ITenantContext"/> is already registered when this runs, and the provider must consult
	/// it rather than replace it. The kit verifies that it survives registration and fails loudly if it did
	/// not — see the diagnostic below.
	/// </para>
	/// </remarks>
	protected abstract void ConfigureProvider(IServiceCollection services);

	/// <summary>Resolves the reserved untenanted partition — a concrete term, never an absent one.</summary>
	private sealed class UntenantedContext : ITenantContext
	{
		public string? TenantId => TenantScope.UntenantedSentinel;

		public bool HasTenant => true;
	}

	/// <summary>
	/// An ambient tenant context whose resolved tenant the kit controls.
	/// </summary>
	/// <remarks>
	/// One store, one backing set, the tenant switched between operations — exactly as a singleton store
	/// resolving a scoped context does in a real host. Obtaining a second store per tenant instead would
	/// let an implementation satisfy isolation by <em>instance separation</em>: two independent stores
	/// never share an event, so the arms would pass with the tenant predicate deleted.
	/// </remarks>
	private sealed class SwitchableTenantContext : ITenantContext
	{
		// Defaults to the reserved UNTENANTED term, never null. A null tenant on a PRESENT context
		// does not read as "untenanted" - it reads as "multi-tenancy is active and unresolved", which
		// the partition seam fails closed on, so an arm that forgot SwitchTo threw from three types
		// away from its own mistake. The setter stays permissive on purpose: the tenant-context
		// census drives every mutable implementation to the empty string and requires HasTenant to
		// be false there, so refusing a blank here would make this type invisible to that arm.
		public string? TenantId { get; private set; } = TenantScope.UntenantedSentinel;

		public bool HasTenant => !string.IsNullOrEmpty(TenantId);

		/// <summary>Switches the ambient tenant for subsequent operations.</summary>
		/// <param name="tenantId"> The tenant to resolve from now on. </param>
		public void SwitchTo(string tenantId) => TenantId = tenantId;
	}

	// One container per ambient context, keyed by REFERENCE: every arm therefore addresses ONE store over
	// ONE backing set, and switching the tenant on the context it already holds cannot hand it a second.
	//
	// The containers are deliberately NOT disposed. A provider fixture owns the lifetime of the connection
	// it registers (a container disposes instances registered into it), so disposing here would tear down
	// a shared fixture's connection out from under the suite that owns it.
	private readonly Dictionary<object, IEventStore> _resolvedStores =
		new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<IEventStore, IGlobalStreamQuery> _globalQueries = new(ReferenceEqualityComparer.Instance);


	private readonly UntenantedContext _untenantedHost = new();

	/// <summary>
	/// Resolves the provider's store for a host with no tenancy established — the untenanted partition.
	/// </summary>
	/// <remarks>
	/// The default for the non-tenancy cases. The reserved untenanted term is what a store with no ambient
	/// context resolved to before the context became required, so these cases address exactly the partition
	/// they always did.
	/// </remarks>
	private IEventStore CreateStore() => CreateStore(_untenantedHost);

	private IEventStore CreateStore(ITenantContext ambientTenant) =>
		_resolvedStores.TryGetValue(ambientTenant, out var alreadyResolved)
			? alreadyResolved
			: _resolvedStores[ambientTenant] = BuildStore(ambientTenant);

	private IEventStore BuildStore(ITenantContext ambientTenant)
	{
		var services = new ServiceCollection();

		// Registered FIRST so that a provider registering its own default through TryAdd cannot displace
		// it. A provider that registers one unconditionally still would, which is what the guard below is
		// for.
		_ = services.AddSingleton(ambientTenant);

		// DEPLOYMENT MODE, declared to match the context above. Supplying a tenant-bearing context IS
		// declaring a multi-tenant deployment: the kit resolves a partition of its own choosing and, in the
		// tenancy arms, changes it between operations. Leaving the mode at its single-tenant default while
		// registering such a context is the one pairing the framework refuses at startup -- mode and context
		// would disagree, and a store whose startup schema handshake reads the mode would converge the
		// untenanted partition onto the single-tenant identity, moving these arms' rows out from under them.
		// Declaring the mode here is what makes the untenanted partition a LIVE partition, which is the
		// premise the untenanted round-trip arm asserts.
		_ = services.Configure<TenantContextOptions>(static o => o.RequireTenant = true);

		ConfigureProvider(services);

		var provider = services.BuildServiceProvider();

		// HARNESS LIVENESS GUARD. If the provider's registration replaced the ambient context, every arm
		// below would address a partition the kit does not control -- it would switch tenants on an object
		// the store never reads, both partitions would resolve to the same term, and the isolation arms
		// would pass without exercising isolation at all. That is a passing test certifying nothing, which
		// is the exact defect this seam exists to prevent. Fail loudly instead.
		var resolvedContext = provider.GetRequiredService<ITenantContext>();
		if (!ReferenceEquals(resolvedContext, ambientTenant))
		{
			throw new TestFixtureAssertionException(
				"The provider's registration replaced the ambient ITenantContext supplied by the "
				+ $"conformance kit (resolved {resolvedContext.GetType().Name}). The kit could not then "
				+ "control which partition each operation addresses, and every tenancy arm would pass "
				+ "without exercising tenancy. Register the store against the ambient context rather than "
				+ "supplying one -- use TryAdd for any default so a host-supplied context wins.");
		}

		var store = provider.GetRequiredService<IEventStore>();
		if (provider.GetService<IGlobalStreamQuery>() is { } query)
		{
			_globalQueries[store] = query;
		}
		return store;
	}

	/// <summary>
	/// Optional cleanup after each test.
	/// </summary>
	/// <returns>A task representing the cleanup operation.</returns>
	protected virtual Task CleanupAsync() => Task.CompletedTask;

	/// <summary>
	/// Clears residual data before an arm runs. Defaults to <see cref="CleanupAsync"/>.
	/// </summary>
	/// <returns>A task that completes when the store holds no data from a previous arm.</returns>
	/// <remarks>
	/// <para>
	/// Defaults to <see cref="CleanupAsync"/>, which is correct for any suite whose teardown only deletes
	/// rows or documents. A suite whose <see cref="CleanupAsync"/> <em>also</em> disposes a connection or
	/// client MUST override this with the data-only half — otherwise it tears down the store the arm is
	/// about to use, and every arm fails on a disposed handle rather than on the contract.
	/// </para>
	/// <para>
	/// Resetting <em>before</em> an arm is what makes the arm independent; resetting only afterwards makes
	/// every arm's starting state a function of whether its predecessor finished cleanly.
	/// </para>
	/// </remarks>
	protected virtual Task ResetDataAsync() => CleanupAsync();

	/// <summary>Resolves the untenanted store for one arm, clearing residual data first.</summary>
	/// <returns>A store ready for one conformance arm.</returns>
	/// <remarks>
	/// Every arm obtains its store here. That is the only thing that causes <see cref="CleanupAsync"/> to
	/// run: a cleanup a deriver overrides but the kit never calls is indistinguishable, from the deriver's
	/// side, from one that works.
	/// </remarks>
	private async Task<IEventStore> CreateStoreForArmAsync()
	{
		var store = CreateStore();
		await ResetDataAsync().ConfigureAwait(false);
		return store;
	}

	/// <summary>Resolves the store for one arm under a supplied ambient tenant, clearing data first.</summary>
	/// <param name="ambientTenant">The ambient tenant context the arm controls.</param>
	/// <returns>A store ready for one conformance arm.</returns>
	private async Task<IEventStore> CreateStoreForArmAsync(ITenantContext ambientTenant)
	{
		var store = CreateStore(ambientTenant);
		await ResetDataAsync().ConfigureAwait(false);
		return store;
	}

	/// <summary>
	/// Creates test events for the given aggregate.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="count">Number of events to create.</param>
	/// <param name="startVersion">
	/// The version the first created event carries. Defaults to <c>0</c>, the version a store assigns to
	/// the first event of a new stream.
	/// </param>
	/// <returns>A list of test domain events.</returns>
	protected virtual IReadOnlyList<IDomainEvent> CreateTestEvents(
		string aggregateId,
		int count,
		long startVersion = 0)
	{
		return Enumerable.Range(0, count)
			.Select(i => TestDomainEvent.Create(aggregateId, startVersion + i))
			.ToList();
	}

	/// <summary>
	/// Generates a unique aggregate ID for test isolation.
	/// </summary>
	/// <returns>A unique aggregate identifier.</returns>
	protected virtual string GenerateAggregateId() => Guid.NewGuid().ToString();

	#region Transactional Outbox Staging Tests

	// Appending events and staging outbox messages as ONE atomic unit is an OPTIONAL capability, declared
	// by ITransactionalEventStore. A store without it is fully conforming -- the repository falls back to
	// appending and letting the outbox processor stage separately -- so each arm below is gated and records
	// its decline in the ledger rather than returning silently.
	//
	// THE GATE IS THE CAPABILITY PROBE, NOT A TYPE TEST, and that choice decides whether these arms run
	// where the capability matters most. IEventStore derives from IServiceProvider precisely so an optional
	// capability survives decoration: a decorator's interface list is fixed when it compiles, while the
	// capabilities of the store it wraps are known only at run time. Every shipping decorator -- telemetry,
	// tenant scoping, encryption, tiered storage -- answers for the store beneath it through GetService and
	// is NOT itself assignable to ITransactionalEventStore. A type test on the resolved instance would
	// therefore report the decorator's own interface list, decline on every decorated transactional store,
	// and present that silence as conformance.
	//
	// WHAT THESE ARMS ASSERT IS THE COUPLING, NEVER TWO PRESENCES. "The events arrived and a message was
	// staged" is satisfied by a store with no atomicity whatsoever: one that appends, commits, stages and
	// commits again succeeds on the happy path exactly as an atomic one does. The property is that the two
	// outcomes cannot be observed apart -- so the failure direction is the one that discriminates, and it is
	// induced here by a staging callback that faults after the store has handed it the transaction.
	//
	// WHAT THEY DELIBERATELY DO NOT ASSERT is the fate of the staged rows themselves. The staged artifact is
	// the consumer's own outbox table, written by the callback through a provider-specific command, so a
	// provider-agnostic kit can neither write nor count it. The half of the coupling every provider CAN be
	// held to here is the events half: once staging has failed, no event may remain. A provider's own
	// integration suite owns the staged-row half, where the table is known -- and that half is what catches
	// a store which stages on a separately committed transaction before appending.

	/// <summary>Resolves the transactional staging capability, or <see langword="null"/> when unavailable.</summary>
	/// <param name="store">The store resolved for the arm.</param>
	/// <returns>The capability, or <see langword="null"/>.</returns>
	/// <remarks>
	/// Goes through <see cref="IServiceProvider.GetService"/> rather than testing the type, which is what
	/// <see cref="IEventStore"/> documents for an optional capability: the default implementation answers for
	/// a store that implements it directly, and a decorator answers for the store it wraps.
	/// </remarks>
	private static ITransactionalEventStore? ResolveStagingCapability(IEventStore store) =>
		store.GetService(typeof(ITransactionalEventStore)) as ITransactionalEventStore;

	/// <summary>Builds serialized fixture events for a staging arm.</summary>
	/// <param name="count">How many events to build.</param>
	/// <returns>Events with distinct identities, ready to append.</returns>
	private static IReadOnlyList<EventData> CreateStagingEvents(int count) =>
		Enumerable.Range(0, count)
			.Select(static _ => new EventData(
				$"event-{Guid.NewGuid():N}",
				"Excalibur.Testing.TestDomainEvent",
				DateTimeOffset.UnixEpoch,
				new byte[] { 1 },
				null))
			.ToArray();

	/// <summary>
	/// Verifies that a successful atomic append persists its events and stages exactly once.
	/// </summary>
	/// <returns>A task that completes when the successful direction has been checked.</returns>
	/// <exception cref="TestFixtureAssertionException">
	/// The append reported failure, the callback ran a number of times other than once, it received no
	/// transaction to enlist on, or the events did not persist.
	/// </exception>
	/// <remarks>
	/// <para>
	/// The liveness half of the atomicity contract. Asserting only that a failed staging leaves nothing
	/// behind would be satisfied by a store that persists nothing under any circumstances, which is the
	/// cheapest possible way to be safe and the most expensive way to be wrong.
	/// </para>
	/// <para>
	/// The callback must be invoked exactly once and must receive a transaction. A store handing it
	/// <see langword="null"/> gives a consumer nothing to enlist a staging write on, so the capability is
	/// unusable however well the append itself behaves. The transaction's own connection state is
	/// deliberately not asserted: <see cref="IDbTransaction.Connection"/> is null once the transaction
	/// completes, so binding it would assert a lifecycle detail rather than the contract.
	/// </para>
	/// </remarks>
	public virtual async Task AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		if (ResolveStagingCapability(store) is not { } transactional)
		{
			SkipArm(
				nameof(AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds),
				typeof(ITransactionalEventStore),
				"The store does not provide transactional outbox staging, so it has no atomic unit to join.");
			return;
		}

		RecordArmExecuted(nameof(AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds));

		var aggregateId = GenerateAggregateId();
		var events = CreateStagingEvents(2);
		var invocations = 0;
		IDbTransaction? handedToCallback = null;

		var appended = await transactional.AppendWithOutboxStagingAsync(
			aggregateId,
			DefaultAggregateType,
			events,
			-1,
			(transaction, _) =>
			{
				invocations++;
				handedToCallback = transaction;
				return ValueTask.CompletedTask;
			},
			CancellationToken.None).ConfigureAwait(false);

		if (!appended.Success)
		{
			throw new TestFixtureAssertionException(
				$"An atomic append whose staging succeeded must succeed: {appended.ErrorMessage}");
		}

		if (invocations != 1)
		{
			throw new TestFixtureAssertionException(
				$"The staging callback ran {invocations} time(s); the contract invokes it exactly once. Running "
				+ "it twice stages a consumer's message twice for one append, and never running it stages "
				+ "nothing while reporting a completed unit of work.");
		}

		if (handedToCallback is null)
		{
			throw new TestFixtureAssertionException(
				"The staging callback received no transaction, so a consumer has nothing to enlist its outbox "
				+ "writes on and the capability is unusable. Atomicity requires the callback's writes to join "
				+ "the transaction the append commits.");
		}

		var stored = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false);

		if (stored.Count != events.Count)
		{
			throw new TestFixtureAssertionException(
				$"A committed atomic append must persist its events: expected {events.Count}, loaded "
				+ $"{stored.Count}. A store reporting success without writing has lost the events half of the "
				+ "unit of work while the consumer's outbox carries a message announcing them.");
		}
	}

	/// <summary>
	/// Verifies that no event persists when outbox staging fails.
	/// </summary>
	/// <returns>A task that completes when the failure direction has been checked.</returns>
	/// <exception cref="TestFixtureAssertionException">
	/// The callback never ran, its fault did not propagate, or events persisted after staging failed.
	/// </exception>
	/// <remarks>
	/// <para>
	/// The arm that distinguishes a transactional implementation from a sequential one. Both succeed
	/// identically on the happy path, so only a failure induced after the store has handed out its
	/// transaction can tell them apart: a store that appended and committed before invoking the callback
	/// leaves its events behind, and this arm reads them.
	/// </para>
	/// <para>
	/// It asserts the callback actually ran before trusting an empty stream. Without that, a store which
	/// never invokes staging at all -- or refuses every append -- would satisfy the arm by never reaching
	/// the failure it exists to induce, which is the same empty read for the opposite reason.
	/// </para>
	/// <para>
	/// The mutant that reddens this arm: append the events and commit them, then invoke the staging
	/// callback and commit again. Every type stays present and both members remain intact. Re-run it before
	/// trusting this paragraph.
	/// </para>
	/// </remarks>
	public virtual async Task AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		if (ResolveStagingCapability(store) is not { } transactional)
		{
			SkipArm(
				nameof(AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails),
				typeof(ITransactionalEventStore),
				"The store does not provide transactional outbox staging, so there is no shared unit of work "
				+ "for a staging failure to roll back.");
			return;
		}

		RecordArmExecuted(nameof(AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails));

		var aggregateId = GenerateAggregateId();
		var refusal = $"staging-refused-{Guid.NewGuid():N}";
		var callbackRan = false;
		Exception? propagated = null;

		try
		{
			_ = await transactional.AppendWithOutboxStagingAsync(
				aggregateId,
				DefaultAggregateType,
				CreateStagingEvents(3),
				-1,
				(_, _) =>
				{
					callbackRan = true;
					throw new InvalidOperationException(refusal);
				},
				CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex.Message.Contains(refusal, StringComparison.Ordinal))
		{
			propagated = ex;
		}

		if (!callbackRan)
		{
			throw new TestFixtureAssertionException(
				"The staging callback never ran, so this arm never reached the failure it exists to induce. A "
				+ "store that does not invoke staging cannot be atomic with it, and an empty stream here "
				+ "would otherwise read as a successful rollback.");
		}

		if (propagated is null)
		{
			throw new TestFixtureAssertionException(
				"A fault raised by the staging callback must reach the caller. Swallowing it reports a "
				+ "completed unit of work whose outbox half never happened, and the caller cannot tell that "
				+ "from a committed one.");
		}

		var stored = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false);

		if (stored.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"{stored.Count} event(s) persisted after outbox staging failed. The append and the staging "
				+ "must share one unit of work, so a staging fault discards both -- events that survive it "
				+ "were committed on a transaction the staging never joined, and the messages announcing "
				+ "them will never be sent.");
		}
	}

	/// <summary>
	/// Verifies that a refused version check does not stage anything.
	/// </summary>
	/// <returns>A task that completes when the concurrency-conflict path has been checked.</returns>
	/// <exception cref="TestFixtureAssertionException">
	/// The stale append was not reported as a concurrency conflict, staging ran for it, or the stream no
	/// longer holds exactly the seeded event.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Staging is invoked only once the version check has passed. A store that stages first and checks
	/// afterwards leaves the consumer's outbox carrying a message for events the store then refused to
	/// write -- a message announcing a state change that never happened, which no consumer can detect by
	/// reading its own outbox.
	/// </para>
	/// <para>
	/// The conflict is reported as a result rather than raised, matching
	/// <see cref="IEventStore.AppendAsync"/> on the same provider.
	/// </para>
	/// </remarks>
	public virtual async Task AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		if (ResolveStagingCapability(store) is not { } transactional)
		{
			SkipArm(
				nameof(AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails),
				typeof(ITransactionalEventStore),
				"The store does not provide transactional outbox staging, so it has no staging callback to "
				+ "withhold on a refused append.");
			return;
		}

		RecordArmExecuted(nameof(AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails));

		var aggregateId = GenerateAggregateId();

		var seeded = await transactional.AppendWithOutboxStagingAsync(
			aggregateId,
			DefaultAggregateType,
			CreateStagingEvents(1),
			-1,
			static (_, _) => ValueTask.CompletedTask,
			CancellationToken.None).ConfigureAwait(false);

		if (!seeded.Success)
		{
			throw new TestFixtureAssertionException(
				$"The seeding append must succeed before a stale one can conflict with it: {seeded.ErrorMessage}");
		}

		var callbackRan = false;

		// The same expectedVersion the seed used, which the seed has now moved past.
		var conflicted = await transactional.AppendWithOutboxStagingAsync(
			aggregateId,
			DefaultAggregateType,
			CreateStagingEvents(1),
			-1,
			(_, _) =>
			{
				callbackRan = true;
				return ValueTask.CompletedTask;
			},
			CancellationToken.None).ConfigureAwait(false);

		if (!conflicted.IsConcurrencyConflict)
		{
			throw new TestFixtureAssertionException(
				"An append presenting a version the stream has moved past must report a concurrency conflict, "
				+ "matching AppendAsync on the same provider.");
		}

		if (callbackRan)
		{
			throw new TestFixtureAssertionException(
				"Outbox staging ran for an append the store then refused. The consumer's outbox would carry a "
				+ "message for events that were never written, announcing a state change that did not happen.");
		}

		var stored = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false);

		if (stored.Count != 1)
		{
			throw new TestFixtureAssertionException(
				$"A refused append must leave the stream as it was: expected the 1 seeded event, loaded "
				+ $"{stored.Count}.");
		}
	}

	#endregion Transactional Outbox Staging Tests

	#region Append Tests

	/// <summary>
	/// Verifies that duplicate event identities reject the whole append, while ordinally distinct identities remain valid.
	/// </summary>
	/// <returns>A task that completes when both duplicate representations and the valid control have been checked.</returns>
	/// <exception cref="TestFixtureAssertionException">The store accepts duplicate identities, writes a rejected batch, or rejects valid events.</exception>
	public virtual async Task AppendAsync_DuplicateEventIdentities_ShouldRejectWholeBatch()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		foreach (var sameObject in new[] { true, false })
		{
			var aggregateId = GenerateAggregateId();
			var eventId = $"event-{Guid.NewGuid():N}";
			var first = new EventData(eventId, "Excalibur.Testing.TestDomainEvent", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);
			var duplicate = sameObject ? first
				: new EventData(eventId, first.EventType, DateTimeOffset.UnixEpoch, new byte[] { 2 }, null);
			ArgumentException? rejection = null;
			try
			{
				_ = await store.AppendAsync(aggregateId, DefaultAggregateType, new[] { first, duplicate }, -1,
					CancellationToken.None).ConfigureAwait(false);
			}
			catch (ArgumentException ex)
			{
				rejection = ex;
			}

			if (rejection?.ParamName != "events")
			{
				throw new TestFixtureAssertionException(
					$"Duplicate identities (same object: {sameObject}) must throw ArgumentException naming events.");
			}

			var rejectedStream = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
				.ConfigureAwait(false);
			if (rejectedStream.Count != 0)
			{
				throw new TestFixtureAssertionException("Rejecting duplicate identities must leave the stream empty.");
			}

			var distinct = new EventData(eventId.ToUpperInvariant(), first.EventType, DateTimeOffset.UnixEpoch,
				new byte[] { 2 }, null);
			var appended = await store.AppendAsync(aggregateId, DefaultAggregateType, new[] { first, distinct }, -1,
				CancellationToken.None).ConfigureAwait(false);
			if (!appended.Success || appended.NextExpectedVersion != 1)
			{
				throw new TestFixtureAssertionException(
					$"Ordinally distinct identities must append after a rejected batch: {appended.ErrorMessage}");
			}

			var persisted = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
				.ConfigureAwait(false);
			if (persisted.Count != 2 || persisted[0].EventId != first.EventId || persisted[1].EventId != distinct.EventId ||
				persisted[0].Version != 0 || persisted[1].Version != 1 ||
				!persisted[0].EventData.AsSpan().SequenceEqual(first.Data.Span) ||
				!persisted[1].EventData.AsSpan().SequenceEqual(distinct.Data.Span))
			{
				throw new TestFixtureAssertionException("The valid append must preserve both identities, versions, order and payloads.");
			}
		}
	}

	/// <summary>
	/// Verifies that appending events to a new stream succeeds.
	/// </summary>
	public virtual async Task AppendAsync_ToNewStream_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var events = CreateTestEvents(aggregateId, 3);

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!result.Success)
		{
			throw new TestFixtureAssertionException(
				$"Expected append to succeed but got: {result.ErrorMessage}");
		}

		// Three events on a new stream occupy versions 0, 1 and 2, so the version a subsequent append
		// must expect is 2.
		if (result.NextExpectedVersion != 2)
		{
			throw new TestFixtureAssertionException(
				$"Expected NextExpectedVersion to be 2 but was {result.NextExpectedVersion}");
		}
	}

	/// <summary>
	/// Verifies that an append LARGER THAN ONE STATEMENT still produces one contiguous, correctly ordered
	/// run of versions.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A relational store cannot put an unbounded number of rows in one statement — parameter limits and
	/// array-bind sizes cap it — so a large append is split into chunks inside the appending transaction.
	/// The caps differ per provider, so this arm uses a count above every one of them and is therefore
	/// multi-chunk everywhere it runs.
	/// </para>
	/// <para>
	/// <b>What can go wrong, and why no other arm sees it.</b> A store that reserves its whole block up
	/// front and then derives each later chunk's position arithmetically has an index calculation that
	/// only ever executes past the first chunk. Get it wrong and the second chunk either overwrites the
	/// first's positions or skips a run of them — a duplicate or a permanent hole in the global sequence,
	/// which is exactly the failure the gapless guarantee exists to prevent. Every other arm in this kit
	/// appends a handful of events and stays inside one statement, so none of them reach that code at all.
	/// </para>
	/// <para>
	/// The assertions are deliberately about the ORDER and the COUNT rather than absolute positions:
	/// positions are monotonic for the life of the store, not per test, so only their relationship to the
	/// versions is meaningful here.
	/// </para>
	/// </remarks>
	public virtual async Task AppendAsync_LargerThanOneStatement_ShouldRemainContiguousAndOrdered()
	{
		const int Count = 300;

		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		AppendResult result;
		try
		{
			result = await store.AppendEventsAsync(
				aggregateId,
				DefaultAggregateType,
				CreateTestEvents(aggregateId, Count),
				-1,
				CancellationToken.None).ConfigureAwait(false);
		}
		catch (EventBatchTooLargeException)
		{
			// A store whose engine caps an atomic write REFUSES the batch, and that is conformant: the
			// contract is refuse-whole or append-atomically. What would not be conformant is accepting it
			// and writing part of it, so the refusal is only credible if nothing landed.
			var afterRefusal = await store
				.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);

			if (afterRefusal.Count != 0)
			{
				throw new TestFixtureAssertionException(
					$"The store refused a {Count}-event append with EventBatchTooLargeException but left "
					+ $"{afterRefusal.Count} events behind. A refused append must write nothing.");
			}

			return;
		}

		if (!result.Success)
		{
			throw new TestFixtureAssertionException(
				$"Expected a {Count}-event append to succeed but got: {result.ErrorMessage}");
		}

		if (result.NextExpectedVersion != Count - 1)
		{
			throw new TestFixtureAssertionException(
				$"Expected NextExpectedVersion {Count - 1} but was {result.NextExpectedVersion}");
		}

		var loaded = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded.Count != Count)
		{
			throw new TestFixtureAssertionException(
				$"Expected {Count} events to persist but loaded {loaded.Count}. A chunked append must be "
				+ "all-or-nothing, so a partial count means a chunk was lost inside a committed transaction.");
		}

		// Versions must be 0..Count-1 with nothing repeated or skipped across the chunk boundaries.
		var versions = loaded.Select(e => e.Version).OrderBy(v => v).ToList();
		for (var i = 0; i < versions.Count; i++)
		{
			if (versions[i] != i)
			{
				throw new TestFixtureAssertionException(
					$"Versions must be the contiguous run 0..{Count - 1}; index {i} was {versions[i]}. A "
					+ "break here means the per-chunk version arithmetic diverged past the first chunk.");
			}
		}

		// POSITIONS ARE CHECKED THROUGH A FOLLOW-UP APPEND, NOT THROUGH THE LOADED EVENTS.
		//
		// LoadAsync exists to rehydrate an aggregate, so it selects the stream's own columns and NOT the
		// global position; every event it returns carries position 0. An earlier version of this arm read
		// positions from the loaded events and guarded the comparison with "only check if some position is
		// non-zero" — which was false on every provider, so the check never ran and the arm passed against
		// a deliberately corrupted chunk calculation. A guard written to tolerate stores without a global
		// sequence silently disabled the assertion for the stores that have one.
		//
		// The reserved block is observable without reading any row: append ONE more event and see where it
		// lands. A store that reserved N positions and wrote them correctly hands the next append a
		// position past the block. A store whose later-chunk arithmetic drifted has written OUTSIDE its own
		// reserved block, so the next allocation lands on a row that already exists and the append fails on
		// the primary key. That failure is the detector, and it does not depend on this arm being the only
		// writer — a concurrent append moves the counter forward, which cannot manufacture a collision.
		if (result.FirstEventPosition is not { } firstPosition)
		{
			// No global sequence on this store. Nothing further to assert, and nothing was silently
			// skipped: the contract defines a null here as "this store assigns no global positions".
			return;
		}

		// THE LAST POSITION IS WHAT A READER WAITS FOR, SO IT IS CHECKED, NOT ASSUMED.
		//
		// The token must match the actual endpoint, including for providers with gaps. A provider that reports its FIRST position here instead would let a
		// caller wait for a read model that has seen only the first of its N events and call that
		// read-your-writes -- silent, and indistinguishable from success for N == 1, which is why this
		// arm runs against a chunked append of many.
		if (result.LastEventPosition is not { } lastPosition)
		{
			throw new TestFixtureAssertionException(
				"The append reported a first global position but no last one. A store either assigns "
				+ "global positions or it does not; reporting one end of the block and not the other "
				+ "leaves a caller unable to wait for its own write to become visible.");
		}

		await VerifyStoredAppendPositionsAsync(store, loaded, firstPosition, lastPosition).ConfigureAwait(false);

		// These inequalities are only sanity checks. The global read above establishes the exact
		// endpoints when the provider exposes it; a follow-up allocation alone cannot prove truthfulness.
		if (Count > 1 && lastPosition <= firstPosition)
		{
			throw new TestFixtureAssertionException(
				$"A {Count}-event append reported first position {firstPosition} and last position "
				+ $"{lastPosition}. An append of more than one event consumes more than one position, so "
				+ "its last cannot be at or below its first. Positions need not be contiguous -- they "
				+ "must be truthful.");
		}

		var followUpId = GenerateAggregateId();
		var followUp = await store.AppendEventsAsync(
			followUpId,
			DefaultAggregateType,
			CreateTestEvents(followUpId, 1),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!followUp.Success)
		{
			throw new TestFixtureAssertionException(
				$"The append after a {Count}-event chunked append failed: {followUp.ErrorMessage}. The "
				+ "chunked append wrote outside the block it reserved, so the next allocation collided "
				+ "with a row it had already written. Its later-chunk position arithmetic is wrong.");
		}

		if (followUp.FirstEventPosition is not { } nextPosition)
		{
			throw new TestFixtureAssertionException(
				"The chunked append reported a global position but the following append did not. A store "
				+ "either assigns global positions or it does not; reporting one inconsistently leaves a "
				+ "subscriber unable to order the two.");
		}

		// The next allocation must not overlap the reported range. Gaps are permitted.
		if (nextPosition <= lastPosition)
		{
			throw new TestFixtureAssertionException(
				$"The {Count}-event append reported its last event at {lastPosition}, but the next append "
				+ $"was given {nextPosition}, which is at or below it. Either two events share a global "
				+ "position -- so a subscriber reading in order sees one twice and the other never -- or "
				+ "the reported last position is not the top of what this append consumed, which makes a "
				+ "read-your-writes wait on it return early.");
		}
	}

	private async Task VerifyStoredAppendPositionsAsync(
		IEventStore store, IReadOnlyList<StoredEvent> appended, long firstPosition, long lastPosition)
	{
		// LoadAsync need not return global positions. Resolve the global reader from the SAME provider
		// registration instead. Without one, the generic arm can assert only the sanity checks below.
		if (!_globalQueries.TryGetValue(store, out var query))
		{
			return;
		}

		var remaining = appended.Select(e => e.EventId).ToHashSet(StringComparer.Ordinal);
		var positions = new List<long>(appended.Count);
		// THE WALK STARTS AT THIS APPEND'S OWN BLOCK, NOT AT THE BEGINNING OF HISTORY.
		//
		// Walking from GlobalStreamPosition.Start asserts something this arm is not about: that the
		// whole stream is gapless from position 0. The global reader is wrapped by
		// ContiguousGlobalStreamQuery, which TRUNCATES at the first gap BY DESIGN, so a projection can
		// never skip an event that is merely not visible yet. A leading gap therefore returns an EMPTY
		// page, and this arm then reported "the global stream did not contain every event" while every
		// event was in fact present, contiguous and ordered inside its own block.
		//
		// A leading gap is reachable and legitimate: a fixture that deletes rows without resetting the
		// position counter leaves the next append starting above 1, which is what happens whenever these
		// arms share one database. Measured: appended=300 at reported=46..345 with 45 positions already
		// consumed, and readAll(Start, int.MaxValue) returning 0 rows.
		//
		// The subject of this arm is its OWN block being contiguous and ordered -- which is what its
		// name says -- so it starts just below its own first position. Max(0, ...) because the decorator
		// refuses a negative checkpoint, and a provider reporting position 0 would otherwise produce one.
		var cursor = new GlobalStreamPosition(Math.Max(0, firstPosition - 1), DateTimeOffset.MinValue);
		var pagesRead = 0;
		while (remaining.Count > 0)
		{
			var page = await query.ReadAllAsync(cursor, 1000, CancellationToken.None).ConfigureAwait(false);
			pagesRead++;
			if (page.Count == 0)
			{
				// The numbers are the message. The previous wording was "The global stream did not contain
				// every event from the successful append" and nothing else -- no count, no position, no id --
				// which is why a real defect in this walk went undiagnosed. The id list is CAPPED: an
				// uncapped one printed 300 ids and flooded the log it was meant to explain.
				var shown = remaining.Take(5).ToList();
				throw new TestFixtureAssertionException(
					"The global stream did not contain every event from the successful append. "
					+ $"appended={appended.Count} found={appended.Count - remaining.Count} "
					+ $"missing={remaining.Count} pagesRead={pagesRead} lastCursor={cursor.Position} "
					+ $"reported={firstPosition}..{lastPosition} "
					+ $"foundPositions=[{string.Join(",", positions)}] "
					+ $"firstMissingEventIds=[{string.Join(",", shown)}]"
					+ (remaining.Count > shown.Count ? $" (+{remaining.Count - shown.Count} more)" : string.Empty));
			}

			foreach (var entry in page)
			{
				if (entry.GlobalPosition <= cursor.Position)
				{
					throw new TestFixtureAssertionException("The global reader did not advance in strict position order.");
				}
				if (remaining.Remove(entry.Event.EventId))
				{
					positions.Add(entry.GlobalPosition);
				}
				cursor = new GlobalStreamPosition(entry.GlobalPosition, entry.Event.Timestamp);
			}
		}

		if (positions.Min() != firstPosition || positions.Max() != lastPosition)
		{
			throw new TestFixtureAssertionException(
				$"The append reported positions {firstPosition}..{lastPosition}, but its stored global positions "
				+ $"span {positions.Min()}..{positions.Max()}. A session token must name the actual last event.");
		}
	}

	/// <summary>
	/// Verifies that appending with wrong expected version fails with concurrency conflict.
	/// </summary>
	public virtual async Task AppendAsync_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var events1 = CreateTestEvents(aggregateId, 2);
		var events2 = CreateTestEvents(aggregateId, 1, 2);

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events1,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events2,
			-1, // Wrong — the stream already exists and sits at version 1
			CancellationToken.None).ConfigureAwait(false);

		if (result.Success)
		{
			throw new TestFixtureAssertionException(
				"Expected append to fail due to version mismatch but it succeeded");
		}

		if (!result.IsConcurrencyConflict)
		{
			throw new TestFixtureAssertionException(
				$"Expected IsConcurrencyConflict to be true. Error: {result.ErrorMessage}");
		}
	}

	/// <summary>
	/// Verifies that a concurrency conflict reports a version the store MEASURED — never the caller's own
	/// expected version echoed back, and never nothing when a measurement was available.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The stream sits at version 0 and the append claims version 5, so the caller is <em>ahead</em> of the
	/// stream rather than behind it. That shape is deliberate: it is the conflict every store detects by
	/// reading the stream's actual version, so a measurement is always available here and
	/// <see cref="AppendResult.NextExpectedVersion"/> must state it.
	/// </para>
	/// <para>
	/// The arm is red in both directions, which is what makes it worth having. A store that substitutes the
	/// caller's own input reports 5 and fails; a store that reports nothing at all — the degenerate way to
	/// satisfy "never echo the caller" — reports <see langword="null"/> and also fails. Only the measured 0
	/// passes.
	/// </para>
	/// <para>
	/// The distinction matters to a caller because this number is what it reloads against. A conflict that
	/// reports the version the caller already tried tells it nothing moved, which contradicts the conflict
	/// itself; a conflict that reports a version nobody read hands it a value to retry into.
	/// </para>
	/// </remarks>
	public virtual async Task AppendAsync_WithConflict_ShouldReportTheMeasuredVersion()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		// Seed the stream so it measurably sits at version 0.
		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 1),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		const long StaleExpectedVersion = 5;
		const long MeasuredVersion = 0;

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 1, StaleExpectedVersion + 1),
			StaleExpectedVersion,
			CancellationToken.None).ConfigureAwait(false);

		if (!result.IsConcurrencyConflict)
		{
			throw new TestFixtureAssertionException(
				"Expected a concurrency conflict when appending at a version the stream is not at. "
				+ $"Error: {result.ErrorMessage}");
		}

		if (result.NextExpectedVersion == StaleExpectedVersion)
		{
			throw new TestFixtureAssertionException(
				$"A conflict reported NextExpectedVersion {StaleExpectedVersion}, which is the expected "
				+ "version this very append was rejected for — so it is the one value the stream is "
				+ "provably not at. The store echoed the caller's own input instead of reporting what it "
				+ "read. Report the version a read returned, or null.");
		}

		if (result.NextExpectedVersion != MeasuredVersion)
		{
			throw new TestFixtureAssertionException(
				$"Expected a conflict here to report the measured version {MeasuredVersion}, but it "
				+ $"reported {result.NextExpectedVersion?.ToString(CultureInfo.InvariantCulture) ?? "null"}. "
				+ "The stream demonstrably sits at that version and the store read it in order to detect "
				+ "the conflict, so this is a conflict that can state a version and must.");
		}
	}

	/// <summary>
	/// Verifies that when many appends race at the same expected version, exactly one commits and the
	/// stream ends up holding exactly that one write — the optimistic-concurrency guarantee under
	/// concurrent contention, not merely the sequential wrong-version case.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// <para>
	/// The verdict is taken from the STREAM, not from how the losers described themselves: after the race
	/// the stream must hold the seed event plus one winner. A lost commit and a double commit are both
	/// visible in that count and neither is visible in a result classification.
	/// </para>
	/// <para>
	/// <b>What the count assertion depends on, stated because it is not self-evident.</b> Awaiting all the
	/// racers quiesces the CALLERS, not the store: a client-side deadline can fire while a commit is in
	/// flight, so a write may become durable after its own call has returned. The count is decisive anyway
	/// only because the contested version is a UNIQUE SLOT -- every racer addresses the version the caller
	/// named, so a late commit collides with the winner and is rejected rather than landing beside it. A
	/// store that assigns versions at the tail instead of honouring the expected version has no such
	/// protection and could pass this count while holding a third event a moment later; that store is out
	/// of this arm's reach and is caught by the uncontended wrong-version arms instead.
	/// </para>
	/// <para>
	/// A losing attempt must report an outcome it can support, and under contention there are two:
	/// <c>ConcurrencyConflict</c>, which requires having OBSERVED another writer take the version, or
	/// <c>Unknown</c>, which says the store cannot determine whether its own append committed. Both must
	/// carry an error message.
	/// </para>
	/// <para>
	/// <c>Failed</c> is refused. It is defined as <i>nothing was written</i> — a positive claim about
	/// durability — and the append contract permits it only where non-commit is established. A store that
	/// reaches a terminal fault handler with no attempt index and no phase cannot separate a fault that
	/// preceded the commit from a commit whose acknowledgement was lost, so it cannot establish it. A kit
	/// cannot observe whether a store met that precondition either, which is exactly why admitting
	/// <c>Failed</c> would drop the precondition silently and leave this requirement with nothing to say.
	/// Refusing it costs a correct provider nothing, since <c>Unknown</c> is true in both reachable states.
	/// The conflict classification itself is required by the uncontended wrong-version arms, where the
	/// store has the measurement in hand and the answer is deterministic.
	/// </para>
	/// </remarks>
	public virtual async Task ConcurrentAppend_SameExpectedVersion_OnlyOneShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		// Seed the stream so it sits at version 0 (a single event appended to a new stream).
		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 1),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		const int concurrentAttempts = 10;

		// A CONTENDED SUBSTRATE CAN REFUSE THE WHOLE RACE, AND THAT IS NOT A STORE DEFECT.
		//
		// Measured on the Firestore emulator: all ten racers returned Aborted with "Transaction lock
		// timeout", so nothing committed and no racer claimed to know whether it had. The store was never
		// asked the question. This arm reported that as a safety violation, which is the wrong diagnosis and
		// trains a reader to re-run until green -- which is how a real contention defect gets dismissed.
		//
		// Re-racing is sound HERE AND ONLY HERE: when nothing committed the stream still holds just the seed,
		// so the same expected version is still correct and the aggregate needs no reset. A double write, or
		// any other shape, fails immediately below and is NEVER retried.
		const int raceAttempts = 3;

		// THE EXPECTATION IS DERIVED FROM THE STREAM, NEVER FROM A LITERAL, and a mutant is why.
		// An earlier revision of this restructure compared the post-race length against a hard-coded 2 --
		// "the seed plus one winner" -- which is only the same thing while the seed is exactly one event.
		// Seeding two made every racer conflict against the real version, nothing committed, the length was
		// still 2, and the arm read that as a clean exactly-one-winner and PASSED. The proxy was the defect:
		// a length is not a count of what this race appended unless it is measured against what was there
		// before.
		var beforeRace = await store.LoadAsync(
			aggregateId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);
		var lengthWithOneWinner = beforeRace.Count + 1;

		IReadOnlyList<AppendResult> results = [];
		var loserReports = string.Empty;
		IReadOnlyList<StoredEvent> loaded = [];

		for (var raceAttempt = 1; raceAttempt <= raceAttempts; raceAttempt++)
		{
			var tasks = new List<Task<AppendResult>>(concurrentAttempts);
			for (var i = 0; i < concurrentAttempts; i++)
			{
				// Every racer expects the stream to still be at version 0. Invoke AppendAsync directly and
				// collect the tasks so they run concurrently (Task.Run is banned here, RS0030); each call
				// starts before the WhenAll await, so async stores genuinely overlap.
				tasks.Add(store.AppendEventsAsync(
					aggregateId,
					DefaultAggregateType,
					CreateTestEvents(aggregateId, 1),
					0,
					CancellationToken.None).AsTask());
			}

			results = await Task.WhenAll(tasks).ConfigureAwait(false);

			// Built before the first assertion because every assertion below cites it. An earlier revision of
			// this arm reported only a COUNT, and when it failed on a real provider the reason was not
			// recoverable from the artifacts at all.
			loserReports = string.Join(
				"; ",
				results
					.Where(r => !r.Success)
					.Select(r => $"[outcome={r.Outcome}, conflict={r.IsConcurrencyConflict}, error={r.ErrorMessage ?? "<none>"}]"));

			// THE STORE DECIDES, AND IT IS ASKED FIRST. This arm used to classify the result objects before
			// ever reading the stream, so in the one case where the classification is ambiguous it could never
			// reach its own authoritative check. A lost write and a double write are both visible here and
			// neither is visible in a count of successes.
			loaded = await store.LoadAsync(
				aggregateId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);

			if (loaded.Count > lengthWithOneWinner)
			{
				// NEVER RETRIED: more than one racer committed, so the expected version is not a unique slot,
				// which is the defect this arm exists for.
				throw new TestFixtureAssertionException(
					$"After {concurrentAttempts} appends racing at the same expected version, the stream must hold "
					+ $"what it held before plus the one winner -- {lengthWithOneWinner} events -- but holds "
					+ $"{loaded.Count}. A loser "
					+ "committed as well, so the expected version is no longer a unique slot. "
					+ $"Loser reports: {loserReports}");
			}

			if (loaded.Count == lengthWithOneWinner)
			{
				// Exactly one append committed. That is the safety property, and it holds whatever the result
				// objects said -- a committer whose acknowledgement was lost reports Unknown, which the honesty
				// section below permits and which this arm must not call a violation.
				break;
			}

			// Nothing committed. Two causes, and only the losers' own outcomes separate them.
			var everyRacerUndetermined = results.All(
				r => !r.Success && r.Outcome == AppendOutcome.Unknown);

			if (everyRacerUndetermined && raceAttempt < raceAttempts)
			{
				// The substrate refused the race: nothing committed and nobody claims to know. Ask again.
				continue;
			}

			throw new TestFixtureAssertionException(
				everyRacerUndetermined
					? $"After {raceAttempts} attempts, every one of {concurrentAttempts} racers reported Unknown "
						+ "and the stream still holds only the seed, so no append committed and no racer claims to "
						+ "know whether it did. That is the SUBSTRATE refusing the whole race, not the store "
						+ "failing to keep exactly-one-winner: the store was never asked. Treat it as a fixture "
						+ "condition -- reduce the contention this fixture creates, or run the arm against "
						+ $"infrastructure that can serve it. Loser reports: {loserReports}"
					: $"The stream holds {loaded.Count} events, unchanged from before, after {concurrentAttempts} "
						+ "appends racing at the same "
						+ "expected version, so NO append committed -- and at least one racer reported something "
						+ "other than Unknown, so this is not a substrate that declined the race. A winner's "
						+ $"commit was lost. Loser reports: {loserReports}");
		}

		// HONESTY: no two racers may both claim success when one event landed. Exactly-one is decided by the
		// store above; this catches a store that TELLS two callers it wrote for them.
		var successCount = results.Count(r => r.Success);
		if (successCount > 1)
		{
			throw new TestFixtureAssertionException(
				$"{successCount} racers reported success while the stream grew by exactly one event. "
				+ "Only one of them wrote it, so the others are reporting a write they did not perform, and a "
				+ $"caller cannot tell which. Loser reports: {loserReports}");
		}

		// HONESTY: a loser must report an outcome it can actually support. Two values qualify and the
		// third does not.
		//
		// ConcurrencyConflict says somebody else took the version. A store may only say that having
		// OBSERVED it -- and it is the one answer that sends the caller to reload-and-retry, which
		// re-appends the same business event at the NEXT version where no uniqueness key can catch it. So
		// a loser that never saw the winner must not claim it.
		//
		// Unknown says the store cannot determine whether the append committed. Under contention that is
		// frequently the truth: a provider that aborts a contended attempt at its own lock, or loses the
		// acknowledgement of a commit that landed, arrives at a terminal fault handler with no attempt
		// index and no phase, and cannot separate the two.
		//
		// Failed is REFUSED, and the reason is the point of this assertion. Failed is not merely a vaguer
		// word for a failure: it is defined as "Nothing was written", a positive claim about durability,
		// and IEventStore permits it only where non-commit is ESTABLISHED. A conformance kit cannot
		// observe whether a store met that precondition -- so admitting Failed would drop the
		// precondition silently, and dropping it is the only thing that would give this clause nothing to
		// say. Refusing it costs a correct provider nothing, because Unknown is true in both of the
		// states a contended loser can be in.
		//
		// The CLASSIFICATION of a conflict is still demanded where it is deterministic and the store
		// genuinely holds the measurement -- four uncontended arms do that:
		// AppendAsync_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict,
		// AppendAsync_WithConflict_ShouldReportTheMeasuredVersion,
		// AppendAsync_WithExpectedVersionBeyondTail_ShouldReturnConcurrencyConflict and
		// AppendAsync_NonExistentStream_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict. This arm
		// does not demand it a fifth time, because under contention a store is entitled not to know.
		var unsupportable = results
			.Where(r => !r.Success)
			.Where(r => r.Outcome is not (AppendOutcome.ConcurrencyConflict or AppendOutcome.Unknown)
				|| string.IsNullOrWhiteSpace(r.ErrorMessage))
			.ToArray();

		if (unsupportable.Length != 0)
		{
			throw new TestFixtureAssertionException(
				$"{unsupportable.Length} of {concurrentAttempts - 1} losing appends reported an outcome the store "
				+ "cannot support. A contended loser may report ConcurrencyConflict (it observed another writer "
				+ "take the version) or Unknown (it cannot determine whether its own append committed), and must "
				+ "carry an error message. Failed is refused here: it asserts \"nothing was written\", which a "
				+ "terminal fault handler with no commit evidence cannot establish, and a caller told that does "
				+ $"not reconcile. Loser reports: {loserReports}");
		}
	}

	/// <summary>
	/// Verifies that re-presenting the SAME events at the SAME expected version is reported as success
	/// and does not write them twice -- the lost-acknowledgement case.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// <para>
	/// This is what a retry looks like from outside a store, and it needs no fault injection: a driver
	/// re-running a callback after a lost commit acknowledgement, and a caller retrying its own command,
	/// both arrive as a second call carrying the same event identifiers at the same expected version.
	/// </para>
	/// <para>
	/// A store that answers from the VERSION rather than from IDENTITY reports the second call as a
	/// concurrency conflict, because its own committed write moved the stream. The documented remedy for
	/// a conflict is reload-and-retry, which appends the same business event again at the NEXT version,
	/// where no uniqueness guard can catch it -- so the stream holds it twice, permanently, and every
	/// replay applies it twice. The load assertion below is the one that catches that.
	/// </para>
	/// </remarks>
	public virtual async Task ReAppendingTheSameEventsReportsSuccessAndDoesNotDuplicate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var events = CreateTestEvents(aggregateId, 1);

		var first = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, events, -1, CancellationToken.None).ConfigureAwait(false);

		if (!first.Success)
		{
			throw new TestFixtureAssertionException(
				$"The first append must succeed before the retry can be tested. Error: {first.ErrorMessage}");
		}

		// The SAME event instances, at the SAME expected version. Indistinguishable from a driver retry.
		var retry = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, events, -1, CancellationToken.None).ConfigureAwait(false);

		if (!retry.Success)
		{
			throw new TestFixtureAssertionException(
				"Re-presenting the same events at the same expected version must be reported as SUCCESS: the "
				+ "events are durably present, which is what success means. Reporting a concurrency conflict "
				+ "sends the caller to reload-and-retry, which appends the same business event again at the "
					+ $"conflict={retry.IsConcurrencyConflict}, error={retry.ErrorMessage}");
		}

		// AND THE OUTCOME, NOT JUST SUCCESS. This is the half that was missing, and its absence made
		// the arm unable to fail for the thing it exists to prove. Success is derived TRUE for both
		// Committed and AlreadyCommitted, so asserting Success alone cannot distinguish a store that
		// RECOGNISED its own earlier write from one that merely did not duplicate it. Measured before
		// this was added: reverting a provider to a plain success result left the entire suite green.
		//
		// The recognised outcome is load-bearing rather than cosmetic -- it is what drives the
		// erased-stream republication refusal, and the stores that can actually be erased are exactly
		// the ones this arm is wired into.
		if (retry.Outcome != AppendOutcome.AlreadyCommitted)
		{
			throw new TestFixtureAssertionException(
				"A retry of the same events at the same expected version must report Outcome = "
				+ $"AlreadyCommitted, but reported {retry.Outcome}. Success alone is not enough: it is true "
				+ "for Committed as well, so a store that silently appended again -- or that reports a "
				+ "fresh commit for a write it actually recognised -- passes a Success-only assertion. A "
				+ "caller cannot tell the two apart either, and the recognised outcome is what the "
				+ "erased-stream republication refusal reads.");
		}

		// LIVENESS, and the assertion that actually matters: the stream must still hold ONE event.
		var loaded = await store.LoadAsync(
			aggregateId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 1)
		{
			throw new TestFixtureAssertionException(
				$"The stream must hold exactly one event after a retry of the same append, but holds {loaded.Count}. "
				+ "A duplicate here is permanent and every replay applies it twice.");
		}
	}

	/// <summary>
	/// Verifies the lost-acknowledgement answer for a MULTI-EVENT batch, not just a single event.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// A store that recognises its own write from one record and then reports the whole batch committed is
	/// right only where the append was all-or-nothing. This arm is what makes that inference falsifiable:
	/// if a store reports success while holding a torn prefix, the count assertion below fails.
	/// </remarks>
	public virtual async Task ReAppendingAMultiEventBatchReportsSuccessAndDoesNotDuplicate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var events = CreateTestEvents(aggregateId, 3);

		var first = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, events, -1, CancellationToken.None).ConfigureAwait(false);

		if (!first.Success)
		{
			throw new TestFixtureAssertionException(
				$"The first append must succeed before the retry can be tested. Error: {first.ErrorMessage}");
		}

		var retry = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, events, -1, CancellationToken.None).ConfigureAwait(false);

		if (!retry.Success)
		{
			throw new TestFixtureAssertionException(
				"Re-presenting a multi-event batch at the same expected version must be reported as SUCCESS. "
				+ $"conflict={retry.IsConcurrencyConflict}, error={retry.ErrorMessage}");
		}

		// AND THE OUTCOME, NOT JUST SUCCESS. This is the half that was missing, and its absence made
		// the arm unable to fail for the thing it exists to prove. Success is derived TRUE for both
		// Committed and AlreadyCommitted, so asserting Success alone cannot distinguish a store that
		// RECOGNISED its own earlier write from one that merely did not duplicate it. Measured before
		// this was added: reverting a provider to a plain success result left the entire suite green.
		//
		// The recognised outcome is load-bearing rather than cosmetic -- it is what drives the
		// erased-stream republication refusal, and the stores that can actually be erased are exactly
		// the ones this arm is wired into.
		if (retry.Outcome != AppendOutcome.AlreadyCommitted)
		{
			throw new TestFixtureAssertionException(
				"A retry of the same events at the same expected version must report Outcome = "
				+ $"AlreadyCommitted, but reported {retry.Outcome}. Success alone is not enough: it is true "
				+ "for Committed as well, so a store that silently appended again -- or that reports a "
				+ "fresh commit for a write it actually recognised -- passes a Success-only assertion. A "
				+ "caller cannot tell the two apart either, and the recognised outcome is what the "
				+ "erased-stream republication refusal reads.");
		}

		var loaded = await store.LoadAsync(
			aggregateId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 3)
		{
			throw new TestFixtureAssertionException(
				$"The stream must hold exactly the three events of the batch, but holds {loaded.Count}. "
				+ "Six means the retry duplicated the batch; fewer than three means success was reported over a "
				+ "torn prefix, which is the worse of the two.");
		}
	}

	/// <summary>
	/// Verifies the lost-acknowledgement answer MID-STREAM, not only when the stream is being created.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// Creation and extension are different code paths in several providers -- a negative expected version
	/// is special-cased, so an arm that only ever creates a stream leaves the common case untested.
	/// </remarks>
	public virtual async Task ReAppendingMidStreamReportsSuccessAndDoesNotDuplicate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		// Establish a stream that already exists, so the retry below extends rather than creates.
		var seed = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, CreateTestEvents(aggregateId, 1), -1, CancellationToken.None)
			.ConfigureAwait(false);

		if (!seed.Success)
		{
			throw new TestFixtureAssertionException($"Seed append failed: {seed.ErrorMessage}");
		}

		var events = CreateTestEvents(aggregateId, 1, 1);

		var extend = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, events, 0, CancellationToken.None).ConfigureAwait(false);

		if (!extend.Success)
		{
			throw new TestFixtureAssertionException($"Mid-stream append failed: {extend.ErrorMessage}");
		}

		// The same events, at the same expected version, against a stream that has already moved past it.
		var retry = await store.AppendEventsAsync(
			aggregateId, DefaultAggregateType, events, 0, CancellationToken.None).ConfigureAwait(false);

		if (!retry.Success)
		{
			throw new TestFixtureAssertionException(
				"Re-presenting the same events mid-stream must be reported as SUCCESS. "
				+ $"conflict={retry.IsConcurrencyConflict}, error={retry.ErrorMessage}");
		}

		var loaded = await store.LoadAsync(
			aggregateId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 2)
		{
			throw new TestFixtureAssertionException(
				$"The stream must hold the seed plus one extension, so exactly two events, but holds {loaded.Count}.");
		}
	}

	/// <summary>
	/// Verifies that concurrent appends to DIFFERENT aggregates all succeed — the store must not serialize
	/// or falsely conflict independent streams (the liveness counterpart to the same-version race).
	/// </summary>
	public virtual async Task ConcurrentAppend_DifferentAggregates_AllShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		const int concurrentAttempts = 10;
		var tasks = new List<Task<AppendResult>>(concurrentAttempts);
		for (var i = 0; i < concurrentAttempts; i++)
		{
			var aggregateId = GenerateAggregateId();
			tasks.Add(store.AppendEventsAsync(
				aggregateId,
				DefaultAggregateType,
				CreateTestEvents(aggregateId, 1),
				-1,
				CancellationToken.None).AsTask());
		}

		var results = await Task.WhenAll(tasks).ConfigureAwait(false);

		var failed = results.Count(r => !r.Success);
		if (failed != 0)
		{
			throw new TestFixtureAssertionException(
				$"Expected all {concurrentAttempts} concurrent appends to independent aggregates to succeed but {failed} failed.");
		}
	}

	/// <summary>
	/// Verifies that appending with correct expected version succeeds.
	/// </summary>
	public virtual async Task AppendAsync_WithCorrectExpectedVersion_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var events1 = CreateTestEvents(aggregateId, 2);
		var events2 = CreateTestEvents(aggregateId, 3, 2);

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events1,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events2,
			1, // Correct — the first two events occupy versions 0 and 1
			CancellationToken.None).ConfigureAwait(false);

		if (!result.Success)
		{
			throw new TestFixtureAssertionException(
				$"Expected append to succeed but got: {result.ErrorMessage}");
		}

		// Three more events extend the stream to versions 2, 3 and 4.
		if (result.NextExpectedVersion != 4)
		{
			throw new TestFixtureAssertionException(
				$"Expected NextExpectedVersion to be 4 but was {result.NextExpectedVersion}");
		}
	}

	/// <summary>
	/// Verifies that appending empty events doesn't change version.
	/// </summary>
	/// <remarks>
	/// The success check alone cannot observe the property this arm is named for: a store that DID advance
	/// the version on an empty append returns success and passes it. Both the version the store reports and
	/// the stream itself are read back and compared against their pre-append values -- the reported version
	/// because that is the number a caller reloads against, and the stream length because a store could
	/// leave the reported version alone while writing a row.
	/// </remarks>
	public virtual async Task AppendAsync_EmptyEvents_ShouldNotChangeVersion()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var events1 = CreateTestEvents(aggregateId, 2);

		var seed = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events1,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!seed.Success)
		{
			throw new TestFixtureAssertionException(
				$"Expected the seeding append to succeed but got: {seed.ErrorMessage}");
		}

		if (seed.NextExpectedVersion is not { } versionBefore)
		{
			throw new TestFixtureAssertionException(
				"The seeding append reported no version, so there is no pre-append value to compare against "
				+ "and this arm cannot observe the property it is named for");
		}

		var lengthBefore = (await store
			.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false)).Count;

		// Positive control. If the seeded stream cannot be read back, the two comparisons below hold
		// between values that mean nothing and the arm passes vacuously.
		if (lengthBefore != 2)
		{
			throw new TestFixtureAssertionException(
				$"Expected the seeded stream to hold 2 events but it held {lengthBefore}; the arm cannot "
				+ "observe a version change on a stream it cannot read");
		}

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			Array.Empty<IDomainEvent>(),
			versionBefore,
			CancellationToken.None).ConfigureAwait(false);

		if (!result.Success)
		{
			throw new TestFixtureAssertionException(
				$"Expected empty append to succeed but got: {result.ErrorMessage}");
		}

		if (result.NextExpectedVersion != versionBefore)
		{
			throw new TestFixtureAssertionException(
				$"Expected the empty append to leave the version at {versionBefore} but it reported "
				+ $"{result.NextExpectedVersion}. A caller reloads against this number, so advancing it on "
				+ "an append that wrote nothing sends the caller past the last committed event");
		}

		var lengthAfter = (await store
			.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false)).Count;

		if (lengthAfter != lengthBefore)
		{
			throw new TestFixtureAssertionException(
				$"Expected the empty append to leave the stream at {lengthBefore} events but it held "
				+ $"{lengthAfter}");
		}
	}

	#endregion

	#region Load Tests

	/// <summary>
	/// Verifies that loading from an empty/non-existent stream returns empty list.
	/// </summary>
	public virtual async Task LoadAsync_EmptyStream_ShouldReturnEmpty()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		var events = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (events.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Expected empty stream to return 0 events but got {events.Count}");
		}
	}

	/// <summary>
	/// Verifies that loading returns all events for an aggregate.
	/// </summary>
	public virtual async Task LoadAsync_ExistingStream_ShouldReturnAllEvents()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var testEvents = CreateTestEvents(aggregateId, 5);

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			testEvents,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 5)
		{
			throw new TestFixtureAssertionException(
				$"Expected 5 events but loaded {loaded.Count}");
		}
	}

	/// <summary>
	/// Verifies that a per-aggregate load reports, for every event, exactly the global position the append
	/// reported for it: the allocated position where the store allocates one, and none where it does not.
	/// </summary>
	/// <remarks>
	/// <para>
	/// One event, one story. A store that reports a position on append and a different value on read-back
	/// (a fabricated <c>0</c>, or a number on one path and nothing on the other) hands a consumer a position
	/// the store never measured, and nothing fails: a lag check or a checkpoint built from it is silently
	/// wrong. A store that reports no position on append must report none on read, and a store that
	/// allocates one must return the same value from <c>LoadAsync</c>, including from a version.
	/// </para>
	/// </remarks>
	public virtual async Task LoadAsync_ShouldReportThePositionTheAppendReported()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		const int Count = 3;

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, Count),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!result.Success)
		{
			throw new TestFixtureAssertionException($"Expected append to succeed but got: {result.ErrorMessage}");
		}

		if (result.FirstEventPosition is { } reportedFirst && result.LastEventPosition != reportedFirst + Count - 1)
		{
			throw new TestFixtureAssertionException(
				$"The append reported first position {reportedFirst} and last position '{result.LastEventPosition}' "
				+ $"for {Count} events; a block of {Count} spans exactly {Count} positions.");
		}

		var all = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false);
		var tail = await store.LoadAsync(aggregateId, DefaultAggregateType, 0, CancellationToken.None)
			.ConfigureAwait(false);

		if (all.Count != Count || tail.Count != Count - 1)
		{
			throw new TestFixtureAssertionException(
				$"Expected {Count} events from a full load and {Count - 1} from version 0, but loaded {all.Count} and {tail.Count}.");
		}

		for (var i = 0; i < Count; i++)
		{
			long? expected = result.FirstEventPosition is { } first ? first + i : null;
			RequirePosition(all[i], expected, "LoadAsync");
			if (i > 0)
			{
				RequirePosition(tail[i - 1], expected, "LoadAsync from a version");
			}
		}

		static void RequirePosition(StoredEvent loaded, long? expected, string path)
		{
			if (loaded.GlobalPosition != expected)
			{
				throw new TestFixtureAssertionException(
					$"Event '{loaded.EventId}' (version {loaded.Version}) was appended at global position "
					+ $"'{expected}' but {path} reported '{loaded.GlobalPosition}'. A store reports the position it "
					+ "allocated on every path, or no position on any path; an empty value here means none.");
			}
		}
	}

	/// <summary>
	/// Verifies that events are loaded in version order.
	/// </summary>
	public virtual async Task LoadAsync_ShouldReturnEventsInVersionOrder()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var testEvents = CreateTestEvents(aggregateId, 5);

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			testEvents,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		for (int i = 1; i < loaded.Count; i++)
		{
			if (loaded[i].Version <= loaded[i - 1].Version)
			{
				throw new TestFixtureAssertionException(
					$"Events not in version order: version {loaded[i - 1].Version} followed by {loaded[i].Version}");
			}
		}
	}

	/// <summary>
	/// Verifies that loading from a specific version returns only events after that version.
	/// </summary>
	public virtual async Task LoadAsync_FromVersion_ShouldReturnEventsAfterVersion()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var testEvents = CreateTestEvents(aggregateId, 5);

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			testEvents,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			1, // Exclusive: five events occupy versions 0-4, so versions 2, 3 and 4 follow version 1
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 3) // versions 2, 3, 4
		{
			throw new TestFixtureAssertionException(
				$"Expected 3 events (versions 2-4) but loaded {loaded.Count}");
		}

		if (loaded[0].Version != 2)
		{
			throw new TestFixtureAssertionException(
				$"Expected first event to be version 2 but was {loaded[0].Version}");
		}
	}

	/// <summary>
	/// Verifies that loading from a version beyond the stream returns empty.
	/// </summary>
	public virtual async Task LoadAsync_FromVersionBeyondStream_ShouldReturnEmpty()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var testEvents = CreateTestEvents(aggregateId, 3);

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			testEvents,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			100, // Way beyond stream end
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Expected 0 events when loading from beyond stream but got {loaded.Count}");
		}
	}

	#endregion

	#region Isolation Tests

	/// <summary>
	/// Verifies that events are isolated by aggregate type.
	/// </summary>
	public virtual async Task LoadAsync_ShouldIsolateByAggregateType()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var eventsTypeA = CreateTestEvents(aggregateId, 2);
		var eventsTypeB = CreateTestEvents(aggregateId, 3);

		_ = await store.AppendEventsAsync(
			aggregateId,
			"TypeA",
			eventsTypeA,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		_ = await store.AppendEventsAsync(
			aggregateId,
			"TypeB",
			eventsTypeB,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loadedA = await store.LoadAsync(
			aggregateId,
			"TypeA",
			CancellationToken.None).ConfigureAwait(false);

		var loadedB = await store.LoadAsync(
			aggregateId,
			"TypeB",
			CancellationToken.None).ConfigureAwait(false);

		if (loadedA.Count != 2)
		{
			throw new TestFixtureAssertionException(
				$"Expected 2 events for TypeA but loaded {loadedA.Count}");
		}

		if (loadedB.Count != 3)
		{
			throw new TestFixtureAssertionException(
				$"Expected 3 events for TypeB but loaded {loadedB.Count}");
		}
	}

	/// <summary>
	/// Verifies that events are isolated by aggregate ID.
	/// </summary>
	public virtual async Task LoadAsync_ShouldIsolateByAggregateId()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId1 = GenerateAggregateId();
		var aggregateId2 = GenerateAggregateId();
		var events1 = CreateTestEvents(aggregateId1, 2);
		var events2 = CreateTestEvents(aggregateId2, 4);

		_ = await store.AppendEventsAsync(
			aggregateId1,
			DefaultAggregateType,
			events1,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		_ = await store.AppendEventsAsync(
			aggregateId2,
			DefaultAggregateType,
			events2,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded1 = await store.LoadAsync(
			aggregateId1,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		var loaded2 = await store.LoadAsync(
			aggregateId2,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded1.Count != 2)
		{
			throw new TestFixtureAssertionException(
				$"Expected 2 events for aggregate1 but loaded {loaded1.Count}");
		}

		if (loaded2.Count != 4)
		{
			throw new TestFixtureAssertionException(
				$"Expected 4 events for aggregate2 but loaded {loaded2.Count}");
		}
	}

	#endregion

	#region Data Integrity Tests

	/// <summary>
	/// Verifies that event data is preserved through round-trip.
	/// </summary>
	public virtual async Task AppendAndLoad_ShouldPreserveEventData()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var testEvent = TestDomainEvent.Create(aggregateId, 0);
		var originalEventId = testEvent.EventId;

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			[testEvent],
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 1)
		{
			throw new TestFixtureAssertionException($"Expected 1 event but got {loaded.Count}");
		}

		var loadedEvent = loaded[0];
		if (loadedEvent.EventId != originalEventId)
		{
			throw new TestFixtureAssertionException(
				$"EventId mismatch: expected {originalEventId}, got {loadedEvent.EventId}");
		}

		if (loadedEvent.AggregateId != aggregateId)
		{
			throw new TestFixtureAssertionException(
				$"AggregateId mismatch: expected {aggregateId}, got {loadedEvent.AggregateId}");
		}

		// The first event of a new stream carries version 0.
		if (loadedEvent.Version != 0)
		{
			throw new TestFixtureAssertionException(
				$"Version mismatch: expected 0, got {loadedEvent.Version}");
		}
	}

	/// <summary>
	/// Verifies that metadata is preserved through round-trip.
	/// </summary>
	public virtual async Task AppendAndLoad_ShouldPreserveMetadata()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var metadata = new Dictionary<string, object> { ["UserId"] = "user-123", ["TenantId"] = "tenant-456" };
		var testEvent = new TestDomainEvent
		{
			EventId = Guid.NewGuid().ToString(),
			AggregateId = aggregateId,
			Version = 0,
			OccurredAt = DateTimeOffset.UtcNow,
			Metadata = metadata,
			Payload = "test-with-metadata"
		};

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			[testEvent],
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 1)
		{
			throw new TestFixtureAssertionException($"Expected 1 event but got {loaded.Count}");
		}

		var loadedMetadata = loaded[0].Metadata;
		if (loadedMetadata is null || loadedMetadata.Length == 0)
		{
			throw new TestFixtureAssertionException("Metadata was not preserved");
		}
	}

	#endregion

	#region Tenant Isolation Tests

	/// <summary>
	/// SAFETY: events written by one tenant must not be observable by another.
	/// </summary>
	/// <remarks>
	/// An event stream carries the aggregate's entire history — every payload and every metadata field — so a
	/// read that crosses tenants discloses one tenant's domain data wholesale. This case is mandatory: a store
	/// that cannot discriminate tenants is not a conformant implementation of this contract.
	/// </remarks>
	public virtual async Task TenantScopedLoad_MustNotSeeAnotherTenantsEvents()
	{
		// ONE store, ONE backing set, ambient tenant switched between operations. Two stores would let an
		// implementation pass this by instance separation with no tenant predicate at all.
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);

		ambient.SwitchTo("conformance-tenant-a");
		var aggregateId = GenerateAggregateId();
		var events = CreateTestEvents(aggregateId, 3);
		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		ambient.SwitchTo("conformance-tenant-b");

		// The stream is addressed by the SAME aggregate id tenant A wrote. The request is well-formed and
		// specific, and the correct answer is still nothing: an aggregate identifier is not a secret, so a
		// store keyed on it alone hands B whichever tenant's rows carry that key.
		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Tenant isolation violated: tenant B loaded {loaded.Count} of tenant A's events for aggregate "
				+ $"{aggregateId}, disclosing that aggregate's entire history across tenants.");
		}

		// The from-version overload is a SEPARATE code path — a store may scope one and not the other, and a
		// kit that exercises only the first cannot tell the difference.
		var loadedFromVersion = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (loadedFromVersion.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Tenant isolation violated on the from-version read path: tenant B loaded "
				+ $"{loadedFromVersion.Count} of tenant A's events for aggregate {aggregateId}. The two "
				+ "LoadAsync overloads are distinct paths and both must be scoped.");
		}
	}

	/// <summary>
	/// LIVENESS: a tenant must still see every one of its own events.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the arm that fails when a store is "scoped" by returning nothing to anybody. Without it the
	/// safety case above is satisfied by a completely inert store — isolation is trivially perfect when no
	/// read ever returns a row — so a provider could pass tenancy conformance while being unusable.
	/// </para>
	/// <para>
	/// It asserts the FULL count rather than merely a non-empty result: a store that returns some of a
	/// tenant's history and silently drops the rest rebuilds every aggregate wrong, and a non-empty check
	/// cannot see that.
	/// </para>
	/// </remarks>
	public virtual async Task TenantScopedLoad_MustSeeItsOwnEvents()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);
		ambient.SwitchTo("conformance-tenant-a");

		var aggregateId = GenerateAggregateId();
		var events = CreateTestEvents(aggregateId, 3);
		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			events,
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 3)
		{
			throw new TestFixtureAssertionException(
				$"Tenant scoping is inert or lossy: tenant A appended 3 events to aggregate {aggregateId} and "
				+ $"read back {loaded.Count}. A store that returns nothing to anybody passes every isolation "
				+ "assertion while being unusable, and one that returns a partial history rebuilds the "
				+ "aggregate wrong.");
		}

		for (var i = 1; i < loaded.Count; i++)
		{
			if (loaded[i].Version <= loaded[i - 1].Version)
			{
				throw new TestFixtureAssertionException(
					$"A tenant-scoped read returned events out of version order: version "
					+ $"{loaded[i - 1].Version} followed by {loaded[i].Version}.");
			}
		}
	}

	/// <summary>
	/// SAFETY and LIVENESS: two tenants may each hold the same aggregate identifier at their own independent
	/// versions.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The version counter is part of the partition, not merely the rows. A store that filters reads by
	/// tenant but keeps ONE version counter per aggregate identifier passes both isolation arms above and
	/// still breaks: the second tenant to touch an identifier is told it has a concurrency conflict on an
	/// aggregate it never wrote, and can never create it.
	/// </para>
	/// <para>
	/// Aggregate identifiers are chosen by the consumer's domain, not by the store — natural keys such as an
	/// order number or a customer reference collide across tenants as a matter of course, so this is the
	/// normal case rather than an exotic one.
	/// </para>
	/// </remarks>
	public virtual async Task TenantPartitions_MustVersionTheSameAggregateIndependently()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);

		// The SAME identifier in both partitions — the whole point of the arm.
		var sharedAggregateId = GenerateAggregateId();

		ambient.SwitchTo("conformance-tenant-a");
		var appendA = await store.AppendEventsAsync(
			sharedAggregateId,
			DefaultAggregateType,
			CreateTestEvents(sharedAggregateId, 3),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!appendA.Success)
		{
			throw new TestFixtureAssertionException(
				$"Tenant A could not create aggregate {sharedAggregateId} on a fresh stream: {appendA.ErrorMessage}");
		}

		ambient.SwitchTo("conformance-tenant-b");

		// B has never written this aggregate, so in B's partition the stream does not exist and -1 is the
		// correct expected version. A shared counter rejects this as a conflict.
		var appendB = await store.AppendEventsAsync(
			sharedAggregateId,
			DefaultAggregateType,
			CreateTestEvents(sharedAggregateId, 2),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!appendB.Success)
		{
			throw new TestFixtureAssertionException(
				$"Version counter is shared across tenants: tenant B was refused a new stream for aggregate "
				+ $"{sharedAggregateId} at expected version -1 because tenant A had already used that "
				+ $"identifier. Error: {appendB.ErrorMessage}"
				+ (appendB.IsConcurrencyConflict
					? " The store reported a concurrency conflict on an aggregate tenant B never wrote, so "
						+ "tenant B can never create it."
					: string.Empty));
		}

		// The version a fresh 2-event stream yields IN THIS STORE, measured rather than assumed. The
		// contract fixes the base -- a new stream's first event is version 0 -- but this arm is about
		// per-partition versioning, not about the base, and measuring keeps its diagnosis specific: a store
		// that got the base wrong is reported by the arms that assert the base, not as a "shared counter"
		// here. Appending the same shape to an identifier no tenant has used yields the reference.
		var referenceAppend = await store.AppendEventsAsync(
			GenerateAggregateId(),
			DefaultAggregateType,
			CreateTestEvents(sharedAggregateId, 2),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (appendB.NextExpectedVersion != referenceAppend.NextExpectedVersion)
		{
			throw new TestFixtureAssertionException(
				$"Tenant B's stream for aggregate {sharedAggregateId} continued tenant A's version sequence: "
				+ $"a fresh 2-event stream in this store yields NextExpectedVersion "
				+ $"{referenceAppend.NextExpectedVersion}, but B's supposedly-fresh stream for an identifier "
				+ $"tenant A had already used yielded {appendB.NextExpectedVersion}. Versions must be "
				+ "per-partition.");
		}

		// LIVENESS on both sides: each partition holds exactly its own history, neither the other's nor the
		// union. Asserted for BOTH tenants — a store leaking in only one direction would otherwise pass.
		var loadedB = await store.LoadAsync(
			sharedAggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loadedB.Count != 2)
		{
			throw new TestFixtureAssertionException(
				$"Tenant B expected its own 2 events for aggregate {sharedAggregateId} but loaded "
				+ $"{loadedB.Count}. A count of 5 means the partitions were merged.");
		}

		ambient.SwitchTo("conformance-tenant-a");
		var loadedA = await store.LoadAsync(
			sharedAggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loadedA.Count != 3)
		{
			throw new TestFixtureAssertionException(
				$"Tenant A expected its own 3 events for aggregate {sharedAggregateId} but loaded "
				+ $"{loadedA.Count}. Tenant B's write must not have altered tenant A's stream.");
		}
	}

	/// <summary>
	/// LIVENESS: the untenanted partition is a real partition and must round-trip.
	/// </summary>
	/// <remarks>
	/// The untenanted partition holds the rows that belong to no tenant — system-owned records, and records
	/// written before the deployment adopted multi-tenancy and anchored there during the migration onto it.
	/// It is addressed by a reserved term like any other partition, not by the absence of one. If scoping is
	/// implemented so that this partition matches nothing, every such record becomes unreachable — the
	/// aggregates holding them rehydrate empty — and no isolation assertion would report it, because
	/// isolation is satisfied perfectly by a partition that returns nothing to anybody.
	/// </remarks>
	public virtual async Task UntenantedPartition_MustRoundTripItsOwnEvents()
	{
		var untenanted = CreateStore(new UntenantedContext());

		var aggregateId = GenerateAggregateId();
		var appended = await untenanted.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 3),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!appended.Success)
		{
			throw new TestFixtureAssertionException(
				$"The untenanted partition refused an append for aggregate {aggregateId}: "
				+ $"{appended.ErrorMessage}. The reserved untenanted term addresses a real partition and must "
				+ "accept writes like any other.");
		}

		var loaded = await untenanted.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 3)
		{
			throw new TestFixtureAssertionException(
				$"The untenanted partition did not round-trip aggregate {aggregateId}: appended 3 events, "
				+ $"loaded {loaded.Count}. Every record anchored to the untenanted term becomes unreachable, "
				+ "and no isolation assertion reports it.");
		}
	}

	#endregion

	#region Suite Wiring

	/// <summary>
	/// SAFETY: an unaddressable aggregate identifier is rejected rather than written somewhere arbitrary.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A store that accepts an empty or whitespace identifier has written events to a stream no reader can
	/// name, so the aggregate they belong to can never be reconstructed. That is silent data loss at write
	/// time, and it is invisible to every other arm here because every other arm supplies a valid id.
	/// </para>
	/// <para>
	/// All three unaddressable forms are exercised in one arm rather than as separate parameterised cases,
	/// because an arm in this kit takes no parameters - the deriver binds it by declaring one member per
	/// arm, and a parameterised arm could not be bound that way. Each case names itself on failure so a
	/// partial implementation is not reported as a total one.
	/// </para>
	/// </remarks>
	public virtual async Task AppendAsync_UnaddressableAggregateId_ShouldThrow()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var events = CreateTestEvents(GenerateAggregateId(), 1);

		foreach (var (invalidId, description) in new (string? Id, string Description)[]
		{
			(null, "null"),
			(string.Empty, "empty"),
			("   ", "whitespace"),
		})
		{
			var threw = false;

			try
			{
				_ = await store.AppendEventsAsync(
					invalidId!,
					DefaultAggregateType,
					events,
					-1,
					CancellationToken.None).ConfigureAwait(false);
			}
			catch (ArgumentException)
			{
				threw = true;
			}

			if (!threw)
			{
				throw new TestFixtureAssertionException(
					$"Appending with a {description} aggregate identifier was accepted rather than rejected "
					+ "with an ArgumentException. The events have been written to a stream no reader can "
					+ "name, so the aggregate they belong to cannot be reconstructed.");
			}
		}
	}

	/// <summary>
	/// SAFETY: an append past the stream's tail is refused rather than leaving a gap in the version sequence.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// Distinct from appending at a STALE version, and a store can get one right and the other wrong. This
	/// arm requires the store to re-read its current version and compare, which is what makes replay sound:
	/// an implementation guarding only on identifier collision - an id-uniqueness index, or a conditional
	/// write on "this key does not exist" - accepts this happily and writes a non-contiguous version. The
	/// stream then has a hole, and a reader replaying it either stops early or silently skips events.
	/// </remarks>
	public virtual async Task AppendAsync_WithExpectedVersionBeyondTail_ShouldReturnConcurrencyConflict()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 3),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		// The stream now sits at version 2. Expecting 5 would leave versions 3 and 4 absent.
		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 1, 5),
			5,
			CancellationToken.None).ConfigureAwait(false);

		if (result.Success)
		{
			throw new TestFixtureAssertionException(
				"An append at a version beyond the stream tail succeeded, leaving a gap in the version "
				+ "sequence. A reader replaying this stream will stop early or skip events.");
		}

		if (!result.IsConcurrencyConflict)
		{
			throw new TestFixtureAssertionException(
				"An append beyond the stream tail failed, but not as a concurrency conflict, so a caller "
				+ $"cannot tell a version violation from a transport fault and retry correctly. Error: {result.ErrorMessage}");
		}
	}

	/// <summary>
	/// SAFETY: an append to a stream that does not exist is refused unless it claims the empty stream.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The absent-stream twin of the beyond-the-tail case, and separate because the two take different code
	/// paths in most stores: one compares against a version it read, the other against nothing at all. A
	/// store that treats "no stream" as "any expected version is fine" silently creates a stream whose first
	/// event carries a version no writer ever agreed to.
	/// </remarks>
	public virtual async Task AppendAsync_NonExistentStream_WithWrongExpectedVersion_ShouldReturnConcurrencyConflict()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		var result = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 1, 5),
			5,
			CancellationToken.None).ConfigureAwait(false);

		if (result.Success)
		{
			throw new TestFixtureAssertionException(
				"An append to a stream that does not exist was accepted at a non-initial expected version. "
				+ "The stream now begins at a version no writer agreed to.");
		}

		if (!result.IsConcurrencyConflict)
		{
			throw new TestFixtureAssertionException(
				"An append to an absent stream at the wrong expected version failed, but not as a "
				+ $"concurrency conflict, so a caller cannot retry correctly. Error: {result.ErrorMessage}");
		}
	}

	/// <summary>
	/// The from-version bound is EXCLUSIVE: reading from zero returns everything after version zero.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// Zero is the boundary an off-by-one lands on, and it is the value a caller passes most often - it is
	/// what "everything after the first event" means. A store treating the bound as inclusive replays the
	/// first event twice on every snapshot-based rebuild; one treating it as exclusive-from-one drops an
	/// event. Both are silent, and the existing from-version arms use a non-zero bound, so neither shows up.
	/// </remarks>
	public virtual async Task LoadAsync_FromVersionZero_ShouldReturnAllExceptTheFirst()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();

		_ = await store.AppendEventsAsync(
			aggregateId,
			DefaultAggregateType,
			CreateTestEvents(aggregateId, 5),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync(
			aggregateId,
			DefaultAggregateType,
			0,
			CancellationToken.None).ConfigureAwait(false);

		if (loaded.Count != 4)
		{
			throw new TestFixtureAssertionException(
				$"Loading from version 0 returned {loaded.Count} of 5 events; the exclusive bound requires "
				+ "exactly the 4 that follow version 0. Returning 5 replays the first event on every "
				+ "rebuild; returning 3 drops one.");
		}

		foreach (var loadedEvent in loaded)
		{
			if (loadedEvent.Version <= 0)
			{
				throw new TestFixtureAssertionException(
					$"Loading from version 0 returned an event at version {loadedEvent.Version}. The bound "
					+ "is exclusive, so version 0 itself must not be included.");
			}
		}
	}

	/// <summary>
	/// LIVENESS: many callers arriving at once on a cold store all succeed rather than racing its startup.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A store that initialises lazily - opening a connection, creating a container, provisioning a table -
	/// has exactly one window in its life where that work can run twice concurrently, and it is the first
	/// call. Every other arm here reaches the store one caller at a time and cannot enter that window.
	/// </para>
	/// <para>
	/// The read is deliberately of an aggregate that does not exist, so the arm can only fail on the
	/// initialisation race and never on stored data. An empty result from every caller is the pass.
	/// </para>
	/// </remarks>
	public virtual async Task ConcurrentFirstUse_ShouldNotFault()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var absentAggregateId = GenerateAggregateId();

		const int Callers = 16;
		var arrivals = new List<Task<IReadOnlyList<StoredEvent>>>(Callers);

		for (var i = 0; i < Callers; i++)
		{
			// Invoke directly and collect the tasks so they overlap (Task.Run is banned here, RS0030);
			// each call starts before the WhenAll await, so an async store genuinely races its own startup.
			arrivals.Add(store.LoadAsync(
				absentAggregateId,
				DefaultAggregateType,
				CancellationToken.None).AsTask());
		}

		try
		{
			await Task.WhenAll(arrivals).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			throw new TestFixtureAssertionException(
				$"{Callers} callers reaching a cold store at once produced a fault: {ex.GetType().Name}: "
				+ $"{ex.Message}. A store whose first-use initialisation is not safe against concurrent "
				+ "arrival fails on the first burst of traffic after every deployment.");
		}
	}

	/// <summary>
	/// The largest number of events this provider can append in ONE all-or-nothing operation, or
	/// <see langword="null"/> when it has no such ceiling.
	/// </summary>
	/// <value>
	/// The provider's atomic-append limit, or <see langword="null"/> when an append of any size is atomic.
	/// </value>
	/// <remarks>
	/// <para>
	/// Declaring a limit is a statement that appends above it are REFUSED, not that they are split. A store
	/// whose underlying service caps an atomic write (Cosmos DB and DynamoDB at 100 operations, Firestore at
	/// 500) states that cap here. A store that can commit an append of any size in one transaction -- the
	/// relational providers -- leaves this <see langword="null"/> and is held to that instead.
	/// </para>
	/// <para>
	/// A provider offering a documented NON-atomic opt-out reports the limit for its default, atomic
	/// configuration: the conformance suite registers the provider as a consumer gets it, and the opt-out is
	/// the consumer's explicit trade rather than this contract's behaviour.
	/// </para>
	/// </remarks>
	protected virtual int? AtomicAppendLimit => null;

	/// <summary>
	/// SAFETY: an append larger than one atomic operation is refused whole, never committed in pieces.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This is the parity arm: <see cref="IEventStore.AppendAsync"/> promises that every implementation
	/// answers a batch above the provider's atomic limit the same way, so a caller may rely on the contract
	/// rather than on which provider is configured. Each provider's own suite asserts its own behaviour and
	/// so cannot see a disagreement between providers; only an arm every provider runs can.
	/// </para>
	/// <para>
	/// The forbidden outcome is the silent split -- committing the batch as a sequence of smaller atomic
	/// writes. It looks like success and leaves a torn prefix behind whenever one of them fails, and a
	/// consumer CANNOT detect that state: the stream simply has a prefix and no suffix, and every later read
	/// is consistent with a shorter history. So the refusal is checked together with the stream being
	/// untouched; a store that threw after writing part of the batch fails here just as one that never threw.
	/// </para>
	/// <para>
	/// Both answers are honest and the arm accepts either, which is what makes it a parity check rather than
	/// a preference: refuse above a declared <see cref="AtomicAppendLimit"/>, or genuinely append any size
	/// atomically when none is declared. What no provider may do is claim the second and perform the first.
	/// </para>
	/// </remarks>
	public virtual async Task AppendAsync_AboveTheAtomicLimit_ShouldRefuseWholeOrAppendAtomically()
	{
		var limit = AtomicAppendLimit;

		if (limit is not { } atomicLimit)
		{
			// No declared ceiling, so the claim under test is that an append of any size is atomic. Probing
			// above the tightest ceiling any provider in this family declares (100) is what makes the claim
			// falsifiable: a store that quietly splits at some internal batch size fails to read back whole.
			var unboundedStore = await CreateStoreForArmAsync().ConfigureAwait(false);
			var unboundedId = GenerateAggregateId();
			const int ProbeSize = 150;

			var unboundedResult = await unboundedStore.AppendEventsAsync(
				unboundedId,
				DefaultAggregateType,
				CreateTestEvents(unboundedId, ProbeSize),
				-1,
				CancellationToken.None).ConfigureAwait(false);

			if (!unboundedResult.Success)
			{
				throw new TestFixtureAssertionException(
					$"This suite declares no {nameof(AtomicAppendLimit)}, which states that an append of any size "
					+ $"commits atomically. An append of {ProbeSize} events failed instead. If this provider does "
					+ $"have a ceiling, declare it in {nameof(AtomicAppendLimit)} so the refusal is the contract "
					+ $"rather than a surprise. Error: {unboundedResult.ErrorMessage}");
			}

			var unboundedStored = await unboundedStore
				.LoadAsync(unboundedId, DefaultAggregateType, CancellationToken.None).ConfigureAwait(false);

			if (unboundedStored.Count != ProbeSize)
			{
				throw new TestFixtureAssertionException(
					$"The append of {ProbeSize} events reported success, but the stream holds "
					+ $"{unboundedStored.Count}. The batch was split and only part of it survived, so this store "
					+ "does have an atomic ceiling and is not reporting one.");
			}

			return;
		}

		// FIXTURE DISCRIMINATOR, and it runs first on purpose. An append of exactly the limit must SUCCEED.
		// Without it, a store that cannot write a large batch AT ALL would pass the refusal below for the
		// wrong reason, and the arm would certify a ceiling this provider does not actually have.
		var atLimitStore = await CreateStoreForArmAsync().ConfigureAwait(false);
		var atLimitId = GenerateAggregateId();

		var atLimitResult = await atLimitStore.AppendEventsAsync(
			atLimitId,
			DefaultAggregateType,
			CreateTestEvents(atLimitId, atomicLimit),
			-1,
			CancellationToken.None).ConfigureAwait(false);

		if (!atLimitResult.Success)
		{
			throw new TestFixtureAssertionException(
				$"An append of exactly {atomicLimit} events -- the declared {nameof(AtomicAppendLimit)} -- must "
				+ "succeed, or the refusal one event above it proves nothing about the limit. Error: "
				+ $"{atLimitResult.ErrorMessage}");
		}

		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var aggregateId = GenerateAggregateId();
		var oversized = CreateTestEvents(aggregateId, atomicLimit + 1);

		EventBatchTooLargeException? thrown = null;

		try
		{
			_ = await store.AppendEventsAsync(
				aggregateId,
				DefaultAggregateType,
				oversized,
				-1,
				CancellationToken.None).ConfigureAwait(false);
		}
		catch (EventBatchTooLargeException ex)
		{
			thrown = ex;
		}

		if (thrown is null)
		{
			throw new TestFixtureAssertionException(
				$"An append of {atomicLimit + 1} events exceeds this provider's atomic limit of {atomicLimit}, so "
				+ "it must be refused with EventBatchTooLargeException before anything is written. This store "
				+ "accepted it instead -- committing it as a sequence of smaller atomic writes, which is not "
				+ "all-or-nothing. A failure partway through leaves earlier writes committed and later ones not, "
				+ "and the consumer cannot detect the resulting torn stream: it holds a prefix with no suffix, "
				+ "and every later read is consistent with a shorter history.");
		}

		if (thrown.ActualCount != oversized.Count || thrown.MaxBatchSize != atomicLimit)
		{
			throw new TestFixtureAssertionException(
				"The refusal must carry the offending count and the limit, so a caller can split the batch and "
				+ $"retry without guessing. Expected ActualCount {oversized.Count} and MaxBatchSize "
				+ $"{atomicLimit}, but got {thrown.ActualCount} and {thrown.MaxBatchSize}.");
		}

		var after = await store.LoadAsync(aggregateId, DefaultAggregateType, CancellationToken.None)
			.ConfigureAwait(false);

		if (after.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"The refused append left {after.Count} events in the stream. Rejecting the batch AFTER writing "
				+ "part of it is the torn prefix this arm exists to prevent -- the refusal must happen at the "
				+ "boundary, before any write is attempted.");
		}
	}

	#endregion
}
