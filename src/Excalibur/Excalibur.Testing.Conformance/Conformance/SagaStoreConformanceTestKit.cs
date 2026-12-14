// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


#pragma warning disable IDE0270 // Null check can be simplified

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Abstract base class for ISagaStore conformance testing.
/// </summary>
/// <remarks>
/// <para>
/// Inherit from this class and implement <see cref="ConfigureProvider(IServiceCollection)"/> to verify that
/// your saga store implementation conforms to the ISagaStore contract.
/// </para>
/// <para>
/// The test kit verifies core saga operations including save, load, update,
/// and isolation behavior.
/// </para>
/// <para>
/// <b>This kit is trim-excluded, not trim-safe, and that is a statement about the saga-store contract
/// rather than about the kit.</b> The arms round-trip saga state through the store's open generic load and save members, and a conformant store deserializes the consumer's own state type. No annotation on this kit can reach
/// those types, so a deriving suite must itself carry
/// <see cref="System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute"/> — or suppress the
/// warning deliberately — when it is compiled with the trim analyzer enabled. Overriding an arm
/// rather than wrapping it requires the same annotation on the override. A trimmed test host is not
/// a supported configuration for this kit.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public class SqlServerSagaStoreConformanceTests : SagaStoreConformanceTestKit
/// {
///     private readonly SqlServerFixture _fixture;
///
///     protected override void ConfigureProvider(IServiceCollection services) =&gt;
///         services.AddSagas(o =&gt; o.UseSqlServer(_fixture.ConnectionString));
///
///     protected override async Task CleanupAsync() =>
///         await _fixture.CleanupAsync();
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(
	"Saga conformance arms round-trip state through the store's open generic load and save members, which deserialize the consumer's own state type reflectively. A trimmed test host is not a supported configuration for this kit.")]
[System.Diagnostics.CodeAnalysis.RequiresDynamicCode(
	"Saga conformance arms round-trip state through the store's open generic load and save members, which serialize the consumer's own state type with a reflection-based serializer that generates converters at run time. An AOT test host is not a supported configuration for this kit.")]
public abstract class SagaStoreConformanceTestKit : ConformanceTestKit
{
	/// <summary>
	/// Registers the provider under test into <paramref name="services"/> using the provider's OWN public
	/// registration extension.
	/// </summary>
	/// <param name="services">The service collection the provider registers itself into.</param>
	/// <remarks>
	/// <para>
	/// <strong>The kit never accepts a constructed store.</strong> It resolves
	/// <see cref="ISagaStore"/> from a real container built from these registrations, so what every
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
	/// never share saga state, so the arms would pass with the tenant predicate deleted.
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
	private readonly Dictionary<object, ISagaStore> _resolvedStores =
		new(ReferenceEqualityComparer.Instance);

	private readonly UntenantedContext _untenantedHost = new();

	/// <summary>
	/// Resolves the provider's store for a host with no tenancy established — the untenanted partition.
	/// </summary>
	/// <remarks>
	/// The default for the non-tenancy cases. The reserved untenanted term is what a store with no ambient
	/// context resolved to before the context became required, so these cases address exactly the partition
	/// they always did.
	/// </remarks>
	private ISagaStore CreateStore() => CreateStore(_untenantedHost);

	private ISagaStore CreateStore(ITenantContext ambientTenant)
	{
		if (_resolvedStores.TryGetValue(ambientTenant, out var alreadyResolved))
		{
			return alreadyResolved;
		}

		var services = new ServiceCollection();

		// A real host registers logging; a bare ServiceCollection does not. Every shipped saga store
		// factory resolves ILogger<TStore> with GetRequiredService, so without this the kit fails on a
		// missing logger rather than on the conformance property it exists to measure -- and it would
		// fail that way for every consumer deriving it, not just for us. The kit builds the container,
		// so the kit supplies what a host would.
		_ = services.AddLogging();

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

		var store = provider.GetRequiredService<ISagaStore>();
		_resolvedStores[ambientTenant] = store;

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
	private async Task<ISagaStore> CreateStoreForArmAsync()
	{
		var store = CreateStore();
		await ResetDataAsync().ConfigureAwait(false);
		return store;
	}

	/// <summary>Resolves the store for one arm under a supplied ambient tenant, clearing data first.</summary>
	/// <param name="ambientTenant">The ambient tenant context the arm controls.</param>
	/// <returns>A store ready for one conformance arm.</returns>
	private async Task<ISagaStore> CreateStoreForArmAsync(ITenantContext ambientTenant)
	{
		var store = CreateStore(ambientTenant);
		await ResetDataAsync().ConfigureAwait(false);
		return store;
	}

	/// <summary>
	/// Creates a test saga state with the given ID.
	/// </summary>
	/// <param name="sagaId">The saga identifier.</param>
	/// <returns>A test saga state.</returns>
	protected virtual TestSagaState CreateTestSagaState(Guid sagaId) =>
		TestSagaState.Create(sagaId);

	/// <summary>
	/// Generates a unique saga ID for test isolation.
	/// </summary>
	/// <returns>A unique saga identifier.</returns>
	protected virtual Guid GenerateSagaId() => Guid.NewGuid();

	#region Save Tests

	/// <summary>
	/// Verifies that saving a new saga succeeds.
	/// </summary>
	public virtual async Task SaveAsync_NewSaga_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.SagaId != sagaId)
		{
			throw new TestFixtureAssertionException(
				$"SagaId mismatch: expected {sagaId}, got {loaded.SagaId}");
		}
	}

	/// <summary>
	/// Verifies that saving an existing saga updates it.
	/// </summary>
	public virtual async Task SaveAsync_ExistingSaga_ShouldUpdate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);
		state.Status = "Initial";

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		state.Status = "Updated";
		state.Counter = 42;
		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.Status != "Updated")
		{
			throw new TestFixtureAssertionException(
				$"Status mismatch: expected 'Updated', got '{loaded.Status}'");
		}

		if (loaded.Counter != 42)
		{
			throw new TestFixtureAssertionException(
				$"Counter mismatch: expected 42, got {loaded.Counter}");
		}
	}

	/// <summary>
	/// Verifies that the Completed flag is persisted.
	/// </summary>
	public virtual async Task SaveAsync_CompletedSaga_ShouldPersistCompletedFlag()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);
		state.Completed = true;

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (!loaded.Completed)
		{
			throw new TestFixtureAssertionException("Expected Completed to be true but got false");
		}
	}

	#endregion

	#region Load Tests

	/// <summary>
	/// Verifies that loading a non-existent saga returns null.
	/// </summary>
	public virtual async Task LoadAsync_NonExistent_ShouldReturnNull()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is not null)
		{
			throw new TestFixtureAssertionException(
				$"Expected null for non-existent saga but got state with status '{loaded.Status}'");
		}
	}

	/// <summary>
	/// Verifies that loading an existing saga returns its state.
	/// </summary>
	public virtual async Task LoadAsync_ExistingSaga_ShouldReturnState()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);
		state.Status = "Persisted";

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.Status != "Persisted")
		{
			throw new TestFixtureAssertionException(
				$"Status mismatch: expected 'Persisted', got '{loaded.Status}'");
		}
	}

	/// <summary>
	/// Verifies that loading after multiple updates returns the latest state.
	/// </summary>
	public virtual async Task LoadAsync_AfterMultipleUpdates_ShouldReturnLatest()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);

		state.Counter = 1;
		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		state.Counter = 2;
		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		state.Counter = 3;
		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.Counter != 3)
		{
			throw new TestFixtureAssertionException(
				$"Counter mismatch: expected 3 (latest), got {loaded.Counter}");
		}
	}

	#endregion

	#region Round-Trip Tests

	/// <summary>
	/// Verifies that all properties are preserved through save/load cycle.
	/// </summary>
	public virtual async Task SaveAndLoad_ShouldPreserveAllProperties()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);
		state.Status = "Complete";
		state.Counter = 100;
		state.CreatedUtc = new DateTime(2025, 1, 15, 10, 30, 0, DateTimeKind.Utc);
		state.Completed = true;
		state.CompletedUtc = new DateTime(2025, 1, 16, 14, 45, 0, DateTimeKind.Utc);
		state.Data["key1"] = "value1";
		state.Data["key2"] = "value2";

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.SagaId != sagaId)
		{
			throw new TestFixtureAssertionException(
				$"SagaId mismatch: expected {sagaId}, got {loaded.SagaId}");
		}

		if (loaded.Status != "Complete")
		{
			throw new TestFixtureAssertionException(
				$"Status mismatch: expected 'Complete', got '{loaded.Status}'");
		}

		if (loaded.Counter != 100)
		{
			throw new TestFixtureAssertionException(
				$"Counter mismatch: expected 100, got {loaded.Counter}");
		}

		if (!loaded.Completed)
		{
			throw new TestFixtureAssertionException("Expected Completed to be true");
		}

		if (loaded.Data is null || loaded.Data.Count != 2)
		{
			throw new TestFixtureAssertionException("Expected Data dictionary with 2 entries");
		}

		if (!loaded.Data.TryGetValue("key1", out var value1) || value1 != "value1")
		{
			throw new TestFixtureAssertionException("Expected Data['key1'] = 'value1'");
		}
	}

	/// <summary>
	/// Verifies that DateTime values are preserved correctly.
	/// </summary>
	public virtual async Task SaveAndLoad_ShouldPreserveDateTimeValues()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);
		var createdUtc = new DateTime(2025, 6, 15, 12, 30, 45, DateTimeKind.Utc);
		state.CreatedUtc = createdUtc;

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		// Allow for minor precision differences in some stores
		var timeDiff = Math.Abs((loaded.CreatedUtc - createdUtc).TotalSeconds);
		if (timeDiff > 1)
		{
			throw new TestFixtureAssertionException(
				$"CreatedUtc mismatch: expected {createdUtc}, got {loaded.CreatedUtc}");
		}
	}

	#endregion

	#region Replay Deduplication Tests

	/// <summary>
	/// Verifies that a saga's processed-event identities survive a store round trip, so a redelivery
	/// is still recognised after the state has been persisted and reloaded.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Why a store must be held to this.</b> Saga replay protection is not implemented by the saga;
	/// it is implemented by <see cref="SagaState.ProcessedEventIds"/> SURVIVING persistence. A store
	/// that writes the state but drops that set loses nothing visible at save time and reports no
	/// error: the saga simply stops recognising redeliveries after the first reload, and every
	/// redelivered event runs its step a second time. Nothing downstream learns that happened.
	/// </para>
	/// <para>
	/// <b>The failure is a serialization detail, which is why it needs a real round trip.</b>
	/// <see cref="SagaState.ProcessedEventIds"/> is a get-only collection property. A serializer that
	/// does not populate get-only collections on deserialize returns an empty set without failing,
	/// so this cannot be established by inspecting the store's code or by exercising an object that
	/// was never serialized -- only by saving and loading through the real store.
	/// </para>
	/// </remarks>
	public virtual async Task ProcessedEventIds_SurviveTheRoundTrip_SoAReplayIsStillRecognised()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);

		const string DeliveredEventId = "conformance:delivered-once";
		const string NeverDeliveredEventId = "conformance:never-delivered";

		// LIVENESS, and it runs before the save so a broken set cannot be mistaken for a broken store:
		// the first mark must be accepted, or the arm below would pass over a set that records nothing.
		if (!state.TryMarkEventProcessed(DeliveredEventId))
		{
			throw new TestFixtureAssertionException(
				"The first mark of an identity was refused before the state was ever saved. The remaining "
				+ "assertions would then hold vacuously, so the arm stops here.");
		}

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException(
				"Expected the saved saga to load, but the store returned null.");
		}

		// SAFETY. This is the arm that fails when the set is dropped by serialization.
		if (!loaded.HasProcessedEvent(DeliveredEventId))
		{
			throw new TestFixtureAssertionException(
				"The processed-event identities did not survive the round trip: an identity recorded before "
				+ "the save is not recognised after the load. Replay deduplication is therefore inert for "
				+ "this store -- every redelivered event will run its step again, silently. The usual cause "
				+ "is a serializer that does not repopulate get-only collection properties on deserialize.");
		}

		// SAFETY, the other direction. Without this, a store that reported EVERY identity as processed
		// would satisfy the assertion above while deduplicating nothing it was asked about -- and would
		// instead drop every event it was handed.
		if (loaded.HasProcessedEvent(NeverDeliveredEventId))
		{
			throw new TestFixtureAssertionException(
				"The store reported an identity as already processed that was never recorded. A set that "
				+ "answers true for everything would discard every delivery rather than deduplicate one.");
		}
	}

	#endregion

	#region Isolation Tests

	/// <summary>
	/// Verifies that sagas are isolated by saga ID.
	/// </summary>
	public virtual async Task Sagas_ShouldIsolateBySagaId()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId1 = GenerateSagaId();
		var sagaId2 = GenerateSagaId();

		var state1 = CreateTestSagaState(sagaId1);
		state1.Counter = 111;
		var state2 = CreateTestSagaState(sagaId2);
		state2.Counter = 222;

		await store.SaveAsync(state1, CancellationToken.None).ConfigureAwait(false);
		await store.SaveAsync(state2, CancellationToken.None).ConfigureAwait(false);

		var loaded1 = await store.LoadAsync<TestSagaState>(sagaId1, CancellationToken.None)
			.ConfigureAwait(false);
		var loaded2 = await store.LoadAsync<TestSagaState>(sagaId2, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded1 is null || loaded1.Counter != 111)
		{
			throw new TestFixtureAssertionException(
				$"Expected saga1 counter 111 but got {loaded1?.Counter}");
		}

		if (loaded2 is null || loaded2.Counter != 222)
		{
			throw new TestFixtureAssertionException(
				$"Expected saga2 counter 222 but got {loaded2?.Counter}");
		}
	}

	/// <summary>
	/// Verifies that updating one saga doesn't affect others.
	/// </summary>
	public virtual async Task UpdateOneSaga_ShouldNotAffectOthers()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId1 = GenerateSagaId();
		var sagaId2 = GenerateSagaId();

		var state1 = CreateTestSagaState(sagaId1);
		state1.Status = "First";
		var state2 = CreateTestSagaState(sagaId2);
		state2.Status = "Second";

		await store.SaveAsync(state1, CancellationToken.None).ConfigureAwait(false);
		await store.SaveAsync(state2, CancellationToken.None).ConfigureAwait(false);

		// Update only state1 — reload to carry the STORE-OWNED version, mutate, save. The
		// saga-store contract is optimistic concurrency / store-owns-increment, so the caller performs NO
		// version arithmetic — a manual `state1.Version++` would submit a stale expected-version and throw
		// ConcurrencyException. Reload-before-save is the provider-agnostic update pattern.
		var state1ToUpdate = await store.LoadAsync<TestSagaState>(sagaId1, CancellationToken.None)
			.ConfigureAwait(false);
		if (state1ToUpdate is null)
		{
			throw new TestFixtureAssertionException("Expected saga1 state to update but got null");
		}

		state1ToUpdate.Status = "Updated";
		await store.SaveAsync(state1ToUpdate, CancellationToken.None).ConfigureAwait(false);

		var loaded2 = await store.LoadAsync<TestSagaState>(sagaId2, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded2 is null)
		{
			throw new TestFixtureAssertionException("Expected saga2 state but got null");
		}

		if (loaded2.Status != "Second")
		{
			throw new TestFixtureAssertionException(
				$"Expected saga2 status 'Second' (unchanged) but got '{loaded2.Status}'");
		}
	}

	#endregion

	#region Edge Cases

	/// <summary>
	/// Verifies that saving a saga with default values works correctly.
	/// </summary>
	public virtual async Task SaveAsync_WithDefaultValues_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = new TestSagaState { SagaId = sagaId };

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.SagaId != sagaId)
		{
			throw new TestFixtureAssertionException(
				$"SagaId mismatch: expected {sagaId}, got {loaded.SagaId}");
		}

		if (loaded.Status != "Pending")
		{
			throw new TestFixtureAssertionException(
				$"Expected default status 'Pending' but got '{loaded.Status}'");
		}
	}

	#endregion

	#region Optimistic Concurrency Tests

	// THESE ARMS ARE MANDATORY AND CANNOT BE DECLINED. They mirror the framework's internal reference
	// contract so the SHIPPED public kit can FAIL a saga store that silently allows lost-updates or
	// zombie-resurrection.
	//
	// There is deliberately no capability flag here. A saga exists to advance a workflow exactly once, so
	// a store that loses an update under concurrent writes advances a step twice or not at all — a
	// correctness failure of the thing the saga provides, not an absent optional feature. Nor can a
	// consumer work around it: there is no compensating action available at their level, which is what
	// separates this from a capability providers may legitimately differ on. A flag here would let a
	// non-conforming store be told it conforms by the very instrument the consumer used to check.

	/// <summary>
	/// Verifies the store rejects a stale concurrent save with <see cref="ConcurrencyException"/> and the
	/// committed winner survives (no lost update). The canonical optimistic-concurrency contract:
	/// store-owns-increment, the caller performs no version arithmetic.
	/// </summary>
	public virtual async Task StaleSave_ThrowsConcurrencyException_NoLostUpdate()
	{

		RecordArmExecuted(nameof(StaleSave_ThrowsConcurrencyException_NoLostUpdate));

		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var initial = CreateTestSagaState(sagaId);
		initial.Status = "v1";
		await store.SaveAsync(initial, CancellationToken.None).ConfigureAwait(false);

		// Two parties load the same saga at the same version.
		var copy1 = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
		var copy2 = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
		if (copy1 is null || copy2 is null)
		{
			throw new TestFixtureAssertionException("Expected both loaded copies but got null");
		}

		// copy1 saves first — the store CASes on the loaded version and succeeds.
		copy1.Status = "winner";
		await store.SaveAsync(copy1, CancellationToken.None).ConfigureAwait(false);

		// copy2 still carries the now-stale version → its save MUST be rejected (no lost update).
		copy2.Status = "loser";
		var threw = false;
		try
		{
			await store.SaveAsync(copy2, CancellationToken.None).ConfigureAwait(false);
		}
		catch (ConcurrencyException)
		{
			threw = true;
		}

		if (!threw)
		{
			throw new TestFixtureAssertionException(
				"Expected ConcurrencyException on the stale concurrent save (lost-update protection)");
		}

		// The winner's write survived — the stale "loser" did NOT overwrite it.
		var persisted = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
		if (persisted is null || persisted.Status != "winner")
		{
			throw new TestFixtureAssertionException(
				$"Expected the committed winner to survive but got '{persisted?.Status}'");
		}
	}

	/// <summary>
	/// Verifies that a non-zero-version save against a MISSING saga is rejected with
	/// <see cref="ConcurrencyException"/> and does NOT re-create (resurrect) the saga. A store that blocks
	/// stale-overwrite but allows stale-resurrect is only a partial mirror (zombie saga).
	/// </summary>
	public virtual async Task StaleSave_OnMissingSaga_DoesNotResurrect()
	{

		RecordArmExecuted(nameof(StaleSave_OnMissingSaga_DoesNotResurrect));

		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();

		// A state carrying a non-zero expected version for a saga that does not exist in the store
		// (models a since-deleted/completed saga still held by a caller at its loaded version).
		var staleState = CreateTestSagaState(sagaId);
		staleState.Version = 5;

		var threw = false;
		try
		{
			await store.SaveAsync(staleState, CancellationToken.None).ConfigureAwait(false);
		}
		catch (ConcurrencyException)
		{
			threw = true;
		}

		if (!threw)
		{
			throw new TestFixtureAssertionException(
				"Expected ConcurrencyException — a non-zero-version save against a missing saga must not resurrect it");
		}

		// No zombie row exists — the saga was NOT resurrected.
		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
		if (loaded is not null)
		{
			throw new TestFixtureAssertionException(
				"Expected no zombie saga — the stale-version save must not resurrect a missing saga");
		}
	}

	/// <summary>
	/// Verifies that <c>LoadAsync</c> returns the authoritative, store-incremented version (not the caller's
	/// pre-save value), and that a reload-mutate-save round-trip succeeds without manual version arithmetic
	/// (store-owns-increment).
	/// </summary>
	public virtual async Task LoadAsync_ReturnsAuthoritativeVersion_AndReloadMutateSaveSucceeds()
	{

		RecordArmExecuted(nameof(LoadAsync_ReturnsAuthoritativeVersion_AndReloadMutateSaveSucceeds));

		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var sagaId = GenerateSagaId();
		var state = CreateTestSagaState(sagaId);
		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		// LoadAsync returns the store-incremented version (the contract: the version is authoritative
		// store-owned state, not the caller's pre-save 0).
		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
		if (loaded is null)
		{
			throw new TestFixtureAssertionException("Expected saga state but got null");
		}

		if (loaded.Version <= 0)
		{
			throw new TestFixtureAssertionException(
				$"Expected LoadAsync to return the store-incremented version (> 0) but got {loaded.Version}");
		}

		// Reload-mutate-save round-trips WITHOUT manual version arithmetic — the store owns the increment.
		loaded.Status = "updated";
		await store.SaveAsync(loaded, CancellationToken.None).ConfigureAwait(false);

		var reloaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
		if (reloaded is null || reloaded.Status != "updated")
		{
			throw new TestFixtureAssertionException(
				$"Expected reload-mutate-save to succeed and persist 'updated' but got '{reloaded?.Status}'");
		}
	}

	#endregion

	#region Tenant Confinement Tests

	/// <summary>
	/// SAFETY and LIVENESS: an owner must read its saved saga, while another partition must not resolve it.
	/// </summary>
	/// <remarks>
	/// This is the contract's own written guarantee — a confined load "returns the caller's own saga state
	/// and never another tenant's" — and until now nothing in this kit asserted it. A saga identifier
	/// travels in correlation headers and logs, so it is not a secret: a store keyed on it alone hands any
	/// caller who has seen one the whole business process state behind it.
	/// Ordinary A/B isolation and both ordinary/untenanted directions use the same store and context.
	/// The owner-read witness prevents an inert store from passing by returning nothing to every caller.
	/// </remarks>
	public virtual async Task TenantScopedLoad_MustNotSeeAnotherTenantsSaga()
	{
		// ONE store, ONE backing set, ambient tenant switched between operations.
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);

		foreach (var (owner, reader) in new[]
		{
			("conformance-tenant-a", "conformance-tenant-b"),
			("conformance-tenant-a", TenantScope.UntenantedSentinel),
			(TenantScope.UntenantedSentinel, "conformance-tenant-a"),
		})
		{
			ambient.SwitchTo(owner);
			var sagaId = Guid.NewGuid();
			var state = CreateTestSagaState(sagaId);
			state.Status = "owner-status";
			state.Counter = 11;
			await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

			var own = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
			if (own is null || !string.Equals(own.Status, "owner-status", StringComparison.Ordinal) || own.Counter != 11)
			{
				throw new TestFixtureAssertionException(
					$"Tenant confinement is inert: owner '{owner}' could not read its saved saga {sagaId} with "
					+ "the expected state. An empty foreign read cannot prove isolation without this owner-read witness.");
			}

			ambient.SwitchTo(reader);
			var foreign = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None).ConfigureAwait(false);
			if (foreign is not null)
			{
				throw new TestFixtureAssertionException(
					$"Tenant confinement violated: reader '{reader}' resolved owner '{owner}' saga {sagaId}, "
					+ "disclosing its business process state. A foreign partition must return null.");
			}
		}
	}

	/// <summary>
	/// LIVENESS: a tenant must still load its own saga.
	/// </summary>
	/// <remarks>
	/// This focused arm diagnoses a store that resolves nothing for its owner. The crossing arm above
	/// also requires an owner-read witness; neither may certify isolation merely because all reads are empty.
	/// </remarks>
	public virtual async Task TenantScopedLoad_MustSeeItsOwnSaga()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);
		ambient.SwitchTo("conformance-tenant-a");

		var sagaId = Guid.NewGuid();
		var state = CreateTestSagaState(sagaId);
		state.Status = "tenant-a-status";
		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await store.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException(
				$"Tenant confinement is inert: tenant A saved saga {sagaId} and could not load it back. A "
				+ "store that resolves nothing for anybody cannot satisfy the required owner-read witness.");
		}

		if (!string.Equals(loaded.Status, "tenant-a-status", StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"A tenant-scoped load returned the wrong state for saga {sagaId}: expected status "
				+ $"'tenant-a-status' but got '{loaded.Status}'.");
		}
	}

	/// <summary>
	/// SAFETY and LIVENESS: two tenants may hold the same saga identifier, and neither save may overwrite
	/// the other.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The contract's second written guarantee: a confined save "can neither overwrite nor be overwritten
	/// by another tenant's state for the same sagaId — the two occupy separate partitions even when every
	/// other field is identical."
	/// </para>
	/// <para>
	/// This is invisible to the load arms above. A store may filter reads by tenant correctly and still
	/// key its WRITES on the saga identifier alone, at which point the second tenant's save destroys the
	/// first tenant's in-flight business process — silently, with no error on either side.
	/// </para>
	/// <para>
	/// A/B and both ordinary/untenanted directions verify independent inserts and an update using the
	/// writer's own reloaded authority. Victim values are copied before the foreign write, so a store that
	/// returns mutable state objects cannot change the expected snapshot along with the persisted state.
	/// </para>
	/// </remarks>
	public virtual async Task TenantPartitions_MustNotOverwriteEachOthersSagaWithTheSameId()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);

		foreach (var (owner, writer) in new[]
		{
			("conformance-tenant-a", "conformance-tenant-b"),
			("conformance-tenant-a", TenantScope.UntenantedSentinel),
			(TenantScope.UntenantedSentinel, "conformance-tenant-a"),
		})
		{
			// The SAME identifier in both partitions, fresh for each independent crossing.
			var sharedSagaId = Guid.NewGuid();
			ambient.SwitchTo(owner);
			var ownerState = CreateTestSagaState(sharedSagaId);
			ownerState.Status = "owner-status";
			ownerState.Counter = 11;
			await store.SaveAsync(ownerState, CancellationToken.None).ConfigureAwait(false);

			var ownerBefore = await store.LoadAsync<TestSagaState>(sharedSagaId, CancellationToken.None).ConfigureAwait(false);
			if (ownerBefore is null || !string.Equals(ownerBefore.Status, "owner-status", StringComparison.Ordinal)
				|| ownerBefore.Counter != 11)
			{
				throw new TestFixtureAssertionException(
					$"Owner '{owner}' did not read back its saved saga {sharedSagaId}; the write-isolation witness is missing.");
			}

			var expectedOwner = (ownerBefore.Status, ownerBefore.Counter, ownerBefore.Version, ownerBefore.TimerRecoveryIncarnationId);

			ambient.SwitchTo(writer);
			var writerState = CreateTestSagaState(sharedSagaId);
			writerState.Status = "writer-status";
			writerState.Counter = 22;
			await store.SaveAsync(writerState, CancellationToken.None).ConfigureAwait(false);

			var writerBefore = await store.LoadAsync<TestSagaState>(sharedSagaId, CancellationToken.None).ConfigureAwait(false);
			if (writerBefore is null || !string.Equals(writerBefore.Status, "writer-status", StringComparison.Ordinal)
				|| writerBefore.Counter != 22)
			{
				throw new TestFixtureAssertionException(
					$"Writer '{writer}' did not read back its own inserted saga {sharedSagaId}. Both partitions must accept the same identifier.");
			}

			var writerVersion = writerBefore.Version;
			var writerIncarnation = writerBefore.TimerRecoveryIncarnationId;
			ambient.SwitchTo(owner);
			AssertSagaUnchanged(
				await store.LoadAsync<TestSagaState>(sharedSagaId, CancellationToken.None).ConfigureAwait(false),
				expectedOwner, owner, writer, sharedSagaId);

			// Reload under the writer's current context immediately before updating its own authority.
			ambient.SwitchTo(writer);
			var update = await store.LoadAsync<TestSagaState>(sharedSagaId, CancellationToken.None).ConfigureAwait(false);
			if (update is null || !string.Equals(update.Status, "writer-status", StringComparison.Ordinal)
				|| update.Counter != 22 || update.Version != writerVersion || update.TimerRecoveryIncarnationId != writerIncarnation)
			{
				throw new TestFixtureAssertionException(
					$"Writer '{writer}' could not reload its own unchanged authority for saga {sharedSagaId} before the update.");
			}

			update.Status = "writer-updated";
			update.Counter = 33;
			await store.SaveAsync(update, CancellationToken.None).ConfigureAwait(false);

			var written = await store.LoadAsync<TestSagaState>(sharedSagaId, CancellationToken.None).ConfigureAwait(false);
			if (written is null || !string.Equals(written.Status, "writer-updated", StringComparison.Ordinal)
				|| written.Counter != 33 || written.TimerRecoveryIncarnationId != writerIncarnation)
			{
				throw new TestFixtureAssertionException(
					$"Writer '{writer}' did not persist its update to saga {sharedSagaId}; an inert update cannot prove isolation.");
			}

			ambient.SwitchTo(owner);
			AssertSagaUnchanged(
				await store.LoadAsync<TestSagaState>(sharedSagaId, CancellationToken.None).ConfigureAwait(false),
				expectedOwner, owner, writer, sharedSagaId);
		}
	}

	private static void AssertSagaUnchanged(
		TestSagaState? actual,
		(string Status, int Counter, long Version, Guid TimerRecoveryIncarnationId) expected,
		string owner,
		string writer,
		Guid sagaId)
	{
		if (actual is null)
		{
			throw new TestFixtureAssertionException(
				$"Writer '{writer}' DESTROYED owner '{owner}' saga {sagaId}; the victim can no longer read its own state.");
		}

		if (!string.Equals(actual.Status, expected.Status, StringComparison.Ordinal) || actual.Counter != expected.Counter
			|| actual.Version != expected.Version || actual.TimerRecoveryIncarnationId != expected.TimerRecoveryIncarnationId)
		{
			throw new TestFixtureAssertionException(
				$"Writer '{writer}' OVERWROTE owner '{owner}' saga {sagaId}; expected status '{expected.Status}', "
				+ $"counter {expected.Counter}, version {expected.Version} and incarnation {expected.TimerRecoveryIncarnationId}, "
				+ $"but read '{actual.Status}', {actual.Counter}, {actual.Version} and {actual.TimerRecoveryIncarnationId}.");
		}
	}

	/// <summary>
	/// LIVENESS: the untenanted partition is a real partition and must round-trip.
	/// </summary>
	/// <remarks>
	/// The untenanted partition holds the sagas that belong to no tenant — system-owned processes, and
	/// processes started before the deployment adopted multi-tenancy and anchored there during the migration
	/// onto it. It is addressed by a reserved term like any other partition, not by the absence of one. If
	/// confinement is implemented so that this partition matches nothing, every such saga becomes
	/// unreachable — each one restarting from nothing on every load. This focused liveness arm and the
	/// crossing arm's owner-read witness both reject that inert behavior.
	/// </remarks>
	public virtual async Task UntenantedPartition_MustRoundTripItsOwnSaga()
	{
		var untenanted = CreateStore(new UntenantedContext());

		var sagaId = Guid.NewGuid();
		var state = CreateTestSagaState(sagaId);
		state.Status = "untenanted-status";
		await untenanted.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

		var loaded = await untenanted.LoadAsync<TestSagaState>(sagaId, CancellationToken.None)
			.ConfigureAwait(false);

		if (loaded is null)
		{
			throw new TestFixtureAssertionException(
				$"The untenanted partition did not round-trip saga {sagaId}. Every saga anchored to the "
				+ "reserved untenanted term becomes unreachable; this partition must resolve its own saved state.");
		}
	}

	#endregion

	#region Retention

	/// <summary>
	/// The completion instant the retention arms key on, fixed rather than sampled from the clock.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Two properties make this constant load-bearing. The arms assert a boundary, and a boundary sampled
	/// from the clock would move between the save and the purge. It also sits far enough in the past that
	/// no instant the clock can return is eligible against a threshold derived from it — and no other arm
	/// in this kit assigns <see cref="SagaState.CompletedAt"/> at all, so a saga left behind by a
	/// preceding arm can never be eligible for these purges. That is what lets these arms measure the
	/// contract in a suite whose cleanup is the default no-op.
	/// </para>
	/// </remarks>
	private static readonly DateTimeOffset RetentionCompletionInstant =
		new(2000, 1, 1, 12, 0, 0, TimeSpan.Zero);

	/// <summary>
	/// A threshold older than every instant these arms write, used only to ask whether a purge exists.
	/// </summary>
	private static readonly DateTimeOffset RetentionProbeThreshold =
		RetentionCompletionInstant.AddYears(-1);

	/// <summary>The status every retention saga carries, so a surviving row can be identified as ours.</summary>
	private const string RetentionStatus = "retention-conformance";

	/// <summary>
	/// Asks the store whether a purge capability exists, recording a skip with its reason when it does not.
	/// </summary>
	/// <param name="purge">The purge member to probe.</param>
	/// <param name="arm">The arm being gated.</param>
	/// <param name="capability">The member name, for the skip reason.</param>
	/// <returns><see langword="true"/> when the arm may proceed.</returns>
	/// <remarks>
	/// <para>
	/// Both purges are optional capabilities, and the contract fixes how a store declines one: an
	/// unsupporting store throws <see cref="NotSupportedException"/>, because returning <c>0</c> would hide
	/// the missing capability from a retention scheduler. So the capability is declared here by the
	/// <em>store's own behaviour</em>, and there is deliberately no overridable predicate for a suite to
	/// leave at a default.
	/// </para>
	/// <para>
	/// That distinction is the point. A <c>virtual bool SupportsX =&gt; false</c> is declined by writing
	/// nothing at all — there is no <c>false</c> in the deriver's file for a reader to find, no line in a
	/// diff, and an arm switched off that way is indistinguishable in every test runner from one that ran
	/// and passed. A store that implements the member cannot decline these arms, and a store that does not
	/// implement it cannot be failed by them.
	/// </para>
	/// <para>
	/// A store that answers <c>0</c> rather than throwing is held to the contract: the arms below then run
	/// and fail it, which is correct — a retention sweep that silently reports nothing removed is the
	/// failure mode the throwing default exists to prevent.
	/// </para>
	/// <para>
	/// The probe's threshold precedes every instant these arms write, so a supporting store answers 0 and
	/// the probe itself cannot remove anything.
	/// </para>
	/// </remarks>
	private async Task<bool> HasPurgeCapabilityAsync(
		Func<DateTimeOffset, CancellationToken, Task<int>> purge,
		string arm,
		string capability)
	{
		try
		{
			_ = await purge(RetentionProbeThreshold, CancellationToken.None).ConfigureAwait(false);
		}
		catch (NotSupportedException)
		{
			SkipArm(
				arm,
				null,
				$"the store does not implement {capability}, which the contract declares an optional "
				+ "capability whose absence is signalled by throwing. Retention is not asserted against it.");
			return false;
		}

		RecordArmExecuted(arm);
		return true;
	}

	/// <summary>Names a partition no previous arm and no previous run can have written to.</summary>
	/// <param name="label">A human-readable role for the partition, for diagnostics.</param>
	/// <returns>A tenant identifier unique to this call.</returns>
	/// <remarks>
	/// A virgin partition is what lets the confinement arm assert an <em>exact</em> purge count without
	/// requiring the suite's cleanup to be tenant-blind. Clearing every partition between crossings would
	/// hold a deriver to a property of <c>CleanupAsync</c> that nothing in the contract states; addressing
	/// a fresh partition instead removes the need for it.
	/// </remarks>
	private static string RetentionTenant(string label) =>
		$"conformance-retention-{label}-{Guid.NewGuid():N}";

	/// <summary>Persists a completed saga whose completion instant is exactly as supplied.</summary>
	/// <param name="store">The store under test.</param>
	/// <param name="sagaId">The saga identifier.</param>
	/// <param name="completedAt">The completion instant, offset included.</param>
	/// <returns>A task that completes when the saga is persisted.</returns>
	private async Task SaveCompletedSagaAsync(ISagaStore store, Guid sagaId, DateTimeOffset completedAt)
	{
		var state = CreateTestSagaState(sagaId);
		state.Completed = true;
		state.CompletedAt = completedAt;
		state.Status = RetentionStatus;

		await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
	}

	/// <summary>
	/// Gets how long a retention arm keeps re-reading for a write or a deletion to become visible.
	/// </summary>
	/// <value>The propagation window. Defaults to five seconds.</value>
	/// <remarks>
	/// A store ordering reads through a separately-maintained, eventually-consistent index can briefly omit
	/// a just-written row and can briefly still return a just-deleted one. Both are latency properties
	/// rather than contract violations, so the arms poll to a deadline instead of reading once. Raise this
	/// for a store whose index lags further; a suite backed by an in-process store may lower it, which can
	/// only make a genuine failure surface sooner rather than hide one.
	/// </remarks>
	protected virtual TimeSpan RetentionPropagationTimeout => TimeSpan.FromSeconds(5);

	/// <summary>Reads a saga until it is present or absent as expected, or the deadline passes.</summary>
	/// <param name="store">The store to read from.</param>
	/// <param name="sagaId">The saga identifier.</param>
	/// <param name="expectPresent">Whether the arm is waiting for the saga to exist.</param>
	/// <returns>The last observation taken.</returns>
	/// <remarks>
	/// Polls in both directions, because a retention arm asserts both that a row became visible and that
	/// one stopped being visible. Returns the final observation rather than throwing, so the calling arm's
	/// own assertion produces the diagnostic.
	/// </remarks>
	private Task<TestSagaState?> LoadRetentionSagaUntilAsync(
		ISagaStore store,
		Guid sagaId,
		bool expectPresent) =>
		ReadUntilAsync(
			ct => store.LoadAsync<TestSagaState>(sagaId, ct),
			loaded => (loaded is not null) == expectPresent,
			RetentionPropagationTimeout,
			CancellationToken.None);

	/// <summary>
	/// SAFETY: a saga completed <em>after</em> the retention threshold must survive the purge, and the
	/// offset it was completed with must not change that.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The purge keys on <see cref="SagaState.CompletedAt"/>, which is a <see cref="DateTimeOffset"/> — an
	/// <em>instant</em>, not a wall-clock reading. Nothing in the framework assigns it: it is a settable
	/// property, and the value that reaches the store is whatever the consumer wrote, commonly carrying the
	/// host's own offset. The threshold a retention scheduler computes is in UTC. A store that persists the
	/// wall-clock and discards the offset therefore compares two different clocks.
	/// </para>
	/// <para>
	/// Here the saga completes at <c>12:00Z</c>, expressed by a consumer five hours west as
	/// <c>07:00-05:00</c>, against a threshold of <c>11:00Z</c> — a full hour <em>before</em> completion, so
	/// the saga is nowhere near due. A store that keeps the instant compares <c>12:00Z &lt; 11:00Z</c>,
	/// which is false, and the saga survives. A store that keeps the wall-clock compares
	/// <c>07:00 &lt; 11:00</c>, which is true, and <b>deletes it</b> four hours of retention early. The
	/// saga is gone and nothing reports it.
	/// </para>
	/// <para>
	/// This arm and its eastern sibling are the two directions that error can run, and they fail in
	/// opposite ways. Neither alone pins the contract: a store that never purges anything passes this one,
	/// and a store that purges everything passes the other. Both are stated through a non-zero offset
	/// because an instant expressed at <c>+00:00</c> cannot distinguish a store that preserves the offset
	/// from one that throws it away — which is why this defect survives a fixture that completes sagas with
	/// the current UTC instant.
	/// </para>
	/// </remarks>
	public virtual async Task PurgeCompletedBeforeAsync_DoesNotPurgeASagaCompletedAfterTheThreshold_ExpressedInAWesternOffset()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);
		ambient.SwitchTo(RetentionTenant("west"));

		if (!await HasPurgeCapabilityAsync(
				store.PurgeCompletedBeforeAsync,
				nameof(PurgeCompletedBeforeAsync_DoesNotPurgeASagaCompletedAfterTheThreshold_ExpressedInAWesternOffset),
				nameof(ISagaStore.PurgeCompletedBeforeAsync)).ConfigureAwait(false))
		{
			return;
		}

		var sagaId = GenerateSagaId();
		var completedAt = RetentionCompletionInstant.ToOffset(TimeSpan.FromHours(-5));

		// Guards the FIXTURE, not the store. At a zero offset this arm cannot tell a store that keeps the
		// instant from one that keeps the wall-clock, so it would pass against the defect it names.
		if (completedAt.Offset == TimeSpan.Zero
			|| completedAt.UtcDateTime != RetentionCompletionInstant.UtcDateTime)
		{
			throw new TestFixtureAssertionException(
				"This arm is meaningless unless the completion instant is expressed through a NON-ZERO "
				+ "offset denoting the same instant, and the fixture no longer does that. An instant at "
				+ "+00:00 cannot distinguish a store that preserves the offset from one that discards it.");
		}

		await SaveCompletedSagaAsync(store, sagaId, completedAt).ConfigureAwait(false);
		_ = await LoadRetentionSagaUntilAsync(store, sagaId, expectPresent: true).ConfigureAwait(false);

		var threshold = RetentionCompletionInstant.AddHours(-1);
		var purged = await store.PurgeCompletedBeforeAsync(threshold, CancellationToken.None).ConfigureAwait(false);

		if (purged != 0)
		{
			throw new TestFixtureAssertionException(
				$"A purge at {threshold:O} removed {purged} saga(s) from a partition whose only saga completed "
				+ $"an hour LATER, at {completedAt:O}. A store that discards the offset reads that completion "
				+ "as 07:00 local and deletes a saga still inside its retention window — silent data loss.");
		}

		var survivor = await LoadRetentionSagaUntilAsync(store, sagaId, expectPresent: true).ConfigureAwait(false);
		if (survivor is null)
		{
			throw new TestFixtureAssertionException(
				$"Saga {sagaId} completed at {completedAt:O}, an hour after the retention threshold "
				+ $"{threshold:O}, and was deleted anyway. It was still inside its retention window.");
		}
	}

	/// <summary>
	/// LIVENESS: a saga completed <em>before</em> the retention threshold must be purged, and the offset it
	/// was completed with must not save it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The saga completes at <c>12:00Z</c>, expressed by a consumer five hours east as <c>17:00+05:00</c>,
	/// against a threshold of <c>13:00Z</c> — an hour <em>after</em> completion, so the saga is overdue.
	/// </para>
	/// <para>
	/// A store that keeps the instant compares <c>12:00Z &lt; 13:00Z</c>, which is true, and the saga is
	/// purged. A store that keeps the wall-clock compares <c>17:00 &lt; 13:00</c>, which is false, and
	/// <b>retains it</b> — against every future threshold it outruns. The retention policy quietly does
	/// nothing, and that is silent too: storage grows and no error is ever raised.
	/// </para>
	/// <para>
	/// This is the arm a store cannot also pass by never purging anything, which is how it pins the western
	/// arm's survival assertion to something stronger than inaction.
	/// </para>
	/// </remarks>
	public virtual async Task PurgeCompletedBeforeAsync_PurgesASagaCompletedBeforeTheThreshold_ExpressedInAnEasternOffset()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);
		ambient.SwitchTo(RetentionTenant("east"));

		if (!await HasPurgeCapabilityAsync(
				store.PurgeCompletedBeforeAsync,
				nameof(PurgeCompletedBeforeAsync_PurgesASagaCompletedBeforeTheThreshold_ExpressedInAnEasternOffset),
				nameof(ISagaStore.PurgeCompletedBeforeAsync)).ConfigureAwait(false))
		{
			return;
		}

		var sagaId = GenerateSagaId();
		var completedAt = RetentionCompletionInstant.ToOffset(TimeSpan.FromHours(5));

		if (completedAt.Offset == TimeSpan.Zero
			|| completedAt.UtcDateTime != RetentionCompletionInstant.UtcDateTime)
		{
			throw new TestFixtureAssertionException(
				"This arm is meaningless unless the completion instant is expressed through a NON-ZERO "
				+ "offset denoting the same instant, and the fixture no longer does that.");
		}

		await SaveCompletedSagaAsync(store, sagaId, completedAt).ConfigureAwait(false);
		_ = await LoadRetentionSagaUntilAsync(store, sagaId, expectPresent: true).ConfigureAwait(false);

		var threshold = RetentionCompletionInstant.AddHours(1);
		var purged = await store.PurgeCompletedBeforeAsync(threshold, CancellationToken.None).ConfigureAwait(false);

		if (purged != 1)
		{
			throw new TestFixtureAssertionException(
				$"A purge at {threshold:O} reported {purged} saga(s) removed from a virgin partition holding "
				+ $"exactly one saga completed an hour EARLIER, at {completedAt:O}. Expected 1. A store that "
				+ "discards the offset reads that completion as 17:00 local, finds it later than the "
				+ "threshold, and retains the saga indefinitely — retention silently does nothing. The "
				+ "contract also requires the exact count removed, because a retention scheduler drives "
				+ "policy and metrics from it.");
		}

		var purgedSaga = await LoadRetentionSagaUntilAsync(store, sagaId, expectPresent: false).ConfigureAwait(false);
		if (purgedSaga is not null)
		{
			throw new TestFixtureAssertionException(
				$"A purge at {threshold:O} reported saga {sagaId} removed, and it is still readable. The "
				+ "reported count and the stored state disagree.");
		}
	}

	/// <summary>
	/// SAFETY and LIVENESS: the confined purge removes the calling scope's overdue saga and leaves every
	/// other scope's alone.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the contract's own written guarantee for this member: the purge "removes only sagas
	/// belonging to the store's own scope", and "neither scope can reach the other's rows" — estate-wide
	/// retention being the deliberately separate operation. Nothing in the offset arms above distinguishes
	/// the two, so a provider whose confined purge omits its tenant term deletes every tenant's completed
	/// sagas and still passes them. The deletion is silent, and retention runs exactly where nobody is
	/// watching.
	/// </para>
	/// <para>
	/// Three properties are asserted together and none is sufficient alone. A store that purges nothing
	/// satisfies the survival halves; a store that purges the estate satisfies the deletion half; a store
	/// that purges by scope but ignores age satisfies both while destroying live retention. Only the set
	/// pins the operation to its own partition and its own threshold.
	/// </para>
	/// <para>
	/// One store with a switched ambient tenant, not two stores. Two stores would let an implementation
	/// pass by instance separation with no tenant predicate at all, which tests the fixture rather than the
	/// contract. Each crossing addresses partitions created for it, so the arm asserts an exact count
	/// without requiring the suite's <see cref="CleanupAsync"/> to clear every tenant — a property the
	/// contract does not state and which this arm therefore must not assume.
	/// </para>
	/// </remarks>
	public virtual async Task PurgeCompletedBeforeAsync_PurgesOnlyTheCallingTenantsSagas()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);
		ambient.SwitchTo(RetentionTenant("probe"));

		if (!await HasPurgeCapabilityAsync(
				store.PurgeCompletedBeforeAsync,
				nameof(PurgeCompletedBeforeAsync_PurgesOnlyTheCallingTenantsSagas),
				nameof(ISagaStore.PurgeCompletedBeforeAsync)).ConfigureAwait(false))
		{
			return;
		}

		var threshold = RetentionCompletionInstant.AddHours(1);
		var unexpiredInstant = threshold.AddHours(1);

		// Both directions across the ordinary/untenanted boundary, plus ordinary/ordinary. The untenanted
		// term is a real partition, not the absence of one, and a confinement implemented so that it
		// matches everything or nothing is invisible to an ordinary A/B crossing alone.
		foreach (var (owner, foreignScope) in new[]
		{
			(RetentionTenant("owner"), RetentionTenant("foreign")),
			(RetentionTenant("owner"), TenantScope.UntenantedSentinel),
			(TenantScope.UntenantedSentinel, RetentionTenant("foreign")),
		})
		{
			var ownerIsUntenanted = string.Equals(owner, TenantScope.UntenantedSentinel, StringComparison.Ordinal);
			var overdueSagaId = GenerateSagaId();
			var unexpiredSagaId = GenerateSagaId();
			var foreignSagaId = GenerateSagaId();

			ambient.SwitchTo(owner);
			await SaveCompletedSagaAsync(store, overdueSagaId, RetentionCompletionInstant).ConfigureAwait(false);
			await SaveCompletedSagaAsync(store, unexpiredSagaId, unexpiredInstant).ConfigureAwait(false);

			if (await LoadRetentionSagaUntilAsync(store, overdueSagaId, expectPresent: true).ConfigureAwait(false) is null
				|| await LoadRetentionSagaUntilAsync(store, unexpiredSagaId, expectPresent: true).ConfigureAwait(false) is null)
			{
				throw new TestFixtureAssertionException(
					$"Scope '{owner}' could not read back the sagas it just saved, so this crossing cannot "
					+ "establish anything about what a purge removes. A store that resolves nothing for "
					+ "anybody must fail here rather than pass by having nothing to delete.");
			}

			ambient.SwitchTo(foreignScope);
			await SaveCompletedSagaAsync(store, foreignSagaId, RetentionCompletionInstant).ConfigureAwait(false);
			var foreignBefore = await LoadRetentionSagaUntilAsync(store, foreignSagaId, expectPresent: true).ConfigureAwait(false);
			if (foreignBefore is null)
			{
				throw new TestFixtureAssertionException(
					$"Scope '{foreignScope}' could not read back its equally overdue saga before the "
					+ "owner's purge, so its survival afterwards would prove nothing.");
			}

			// Copied before the foreign write is at risk: a store returning mutable state would otherwise
			// let the expected snapshot change along with the persisted row.
			var expectedForeign = (foreignBefore.Status, foreignBefore.Completed, foreignBefore.CompletedAt);

			ambient.SwitchTo(owner);
			var purged = await store.PurgeCompletedBeforeAsync(threshold, CancellationToken.None).ConfigureAwait(false);

			// The owner's partition was created for this crossing and holds exactly one eligible saga, so
			// the contract's exact-count requirement is checkable here. The reserved untenanted partition
			// is shared with every other arm in the suite, and a suite whose cleanup is the default no-op
			// may legitimately carry an older eligible saga into it, so that crossing bounds the count from
			// below instead of pinning it. The per-saga assertions below carry the confinement property in
			// both cases, and they are the stronger claim: an exact count can be correct while the rows
			// removed were the wrong ones.
			if (ownerIsUntenanted ? purged < 1 : purged != 1)
			{
				throw new TestFixtureAssertionException(
					$"Owner scope '{owner}' purged at {threshold:O} and reported {purged} saga(s) removed; "
					+ $"it held exactly one eligible saga. Zero means retention is inert for this scope, and "
					+ "more than one means the purge crossed a scope or an age boundary.");
			}

			if (await LoadRetentionSagaUntilAsync(store, overdueSagaId, expectPresent: false).ConfigureAwait(false) is not null)
			{
				throw new TestFixtureAssertionException(
					$"Owner scope '{owner}' purged at {threshold:O} and its own overdue saga "
					+ $"{overdueSagaId} is still readable. Retention is inert for the scope that asked for it.");
			}

			var unexpired = await LoadRetentionSagaUntilAsync(store, unexpiredSagaId, expectPresent: true).ConfigureAwait(false);
			if (unexpired is null)
			{
				throw new TestFixtureAssertionException(
					$"Owner scope '{owner}' purged at {threshold:O} and destroyed its own saga "
					+ $"{unexpiredSagaId}, which completed later at {unexpiredInstant:O} and was not due. "
					+ "The purge ignores its age boundary within its own scope.");
			}

			if (unexpired.CompletedAt != unexpiredInstant)
			{
				throw new TestFixtureAssertionException(
					$"The surviving saga {unexpiredSagaId} reports completion at "
					+ $"{unexpired.CompletedAt:O} but was saved at {unexpiredInstant:O}. The store did not "
					+ "preserve the completion instant it will later compare against a threshold.");
			}

			ambient.SwitchTo(foreignScope);
			var foreignAfter = await LoadRetentionSagaUntilAsync(store, foreignSagaId, expectPresent: true).ConfigureAwait(false);
			if (foreignAfter is null)
			{
				throw new TestFixtureAssertionException(
					$"Owner scope '{owner}' purged at {threshold:O} and deleted the equally overdue saga "
					+ $"{foreignSagaId} in scope '{foreignScope}'. A confined purge cannot reach another "
					+ "scope's rows; estate-wide retention is a separate operation a caller must name.");
			}

			if ((foreignAfter.Status, foreignAfter.Completed, foreignAfter.CompletedAt) != expectedForeign)
			{
				throw new TestFixtureAssertionException(
					$"Owner scope '{owner}' purged at {threshold:O} and altered the state of saga "
					+ $"{foreignSagaId} in scope '{foreignScope}'. A confined purge must leave another "
					+ "scope's rows untouched, not merely undeleted.");
			}
		}
	}

	/// <summary>
	/// LIVENESS: the estate-wide sweep must reach every partition, including the reserved untenanted one.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the dual of the confinement arm above, and without it that arm is one-sided. Confinement is
	/// a safety property — "the confined purge must not reach another scope" — and it is fully satisfied by
	/// an estate-wide sweep that also reaches nothing. A provider that implements
	/// <see cref="ISagaStore.PurgeAllTenantsCompletedBeforeAsync"/> by applying its ordinary tenant
	/// discriminator passes every other arm in this kit while the operator-level retention sweep silently
	/// clears one partition and leaves the rest growing forever.
	/// </para>
	/// <para>
	/// The contract states the eligibility rule is identical to the confined purge's — only terminated
	/// sagas older than the threshold — but that no tenant discriminator is applied, so every tenant's rows
	/// are in range. Both halves are asserted: three partitions' overdue sagas must all be gone, and an
	/// unexpired saga must survive the same sweep, so a provider cannot pass by deleting everything.
	/// </para>
	/// <para>
	/// The count is bounded from below rather than pinned. The sweep ranges over the whole estate, which
	/// includes partitions this arm did not create and, in a suite whose cleanup is the default no-op, may
	/// include sagas left by an earlier arm. The per-saga assertions carry the property.
	/// </para>
	/// </remarks>
	public virtual async Task PurgeAllTenantsCompletedBeforeAsync_PurgesEveryPartition()
	{
		var ambient = new SwitchableTenantContext();
		var store = await CreateStoreForArmAsync(ambient).ConfigureAwait(false);
		ambient.SwitchTo(RetentionTenant("probe"));

		if (!await HasPurgeCapabilityAsync(
				store.PurgeAllTenantsCompletedBeforeAsync,
				nameof(PurgeAllTenantsCompletedBeforeAsync_PurgesEveryPartition),
				nameof(ISagaStore.PurgeAllTenantsCompletedBeforeAsync)).ConfigureAwait(false))
		{
			return;
		}

		var threshold = RetentionCompletionInstant.AddHours(1);
		var unexpiredInstant = threshold.AddHours(1);

		// The reserved untenanted term is included deliberately: it is the partition a discriminator-based
		// sweep is most likely to miss, and the one holding sagas anchored before a deployment adopted
		// multi-tenancy.
		var scopes = new[]
		{
			RetentionTenant("estate-a"),
			RetentionTenant("estate-b"),
			TenantScope.UntenantedSentinel,
		};

		var overdue = new Dictionary<string, Guid>(StringComparer.Ordinal);
		var unexpired = new Dictionary<string, Guid>(StringComparer.Ordinal);

		foreach (var scope in scopes)
		{
			ambient.SwitchTo(scope);
			var overdueSagaId = GenerateSagaId();
			var unexpiredSagaId = GenerateSagaId();

			await SaveCompletedSagaAsync(store, overdueSagaId, RetentionCompletionInstant).ConfigureAwait(false);
			await SaveCompletedSagaAsync(store, unexpiredSagaId, unexpiredInstant).ConfigureAwait(false);

			if (await LoadRetentionSagaUntilAsync(store, overdueSagaId, expectPresent: true).ConfigureAwait(false) is null)
			{
				throw new TestFixtureAssertionException(
					$"Scope '{scope}' could not read back the overdue saga it just saved, so its removal by "
					+ "an estate-wide sweep would prove nothing.");
			}

			overdue[scope] = overdueSagaId;
			unexpired[scope] = unexpiredSagaId;
		}

		var purged = await store
			.PurgeAllTenantsCompletedBeforeAsync(threshold, CancellationToken.None)
			.ConfigureAwait(false);

		if (purged < scopes.Length)
		{
			throw new TestFixtureAssertionException(
				$"An estate-wide purge at {threshold:O} reported {purged} saga(s) removed; this arm had "
				+ $"planted one overdue saga in each of {scopes.Length} partitions, so at least "
				+ $"{scopes.Length} were eligible. A sweep that applies the ordinary tenant discriminator "
				+ "clears one partition and leaves the estate growing, reporting success either way.");
		}

		foreach (var scope in scopes)
		{
			ambient.SwitchTo(scope);

			if (await LoadRetentionSagaUntilAsync(store, overdue[scope], expectPresent: false).ConfigureAwait(false) is not null)
			{
				throw new TestFixtureAssertionException(
					$"An estate-wide purge at {threshold:O} left the overdue saga {overdue[scope]} in scope "
					+ $"'{scope}' readable. This sweep applies no tenant discriminator, so every partition's "
					+ "eligible sagas are in range — including the reserved untenanted partition.");
			}

			if (await LoadRetentionSagaUntilAsync(store, unexpired[scope], expectPresent: true).ConfigureAwait(false) is null)
			{
				throw new TestFixtureAssertionException(
					$"An estate-wide purge at {threshold:O} destroyed saga {unexpired[scope]} in scope "
					+ $"'{scope}', which completed later at {unexpiredInstant:O} and was not due. Dropping "
					+ "the tenant discriminator must not also drop the age boundary.");
			}
		}
	}

	#endregion

	#region Suite Wiring

	#endregion
}
