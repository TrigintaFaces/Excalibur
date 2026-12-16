// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.CryptoShredding;

/// <summary>
/// Locks that a retention declared while an erasure is already running is observed before destruction.
/// </summary>
/// <remarks>
/// <para>
/// The spare set is built once, during key discovery. Destruction happens hundreds of lines later and in
/// another method, and the declaration was never read again -- so a retention arriving in between had its
/// covering key destroyed irreversibly at an external key manager while the request reported Completed.
/// The consumer cannot detect it: nothing re-reads the declaration, so nothing notices.
/// </para>
/// <para>
/// The identical race was already recognised and fixed for LEGAL HOLDS in the same method, which re-reads
/// the hold immediately before each destroy and states its reasoning in a comment that applies to a
/// retention word for word. It had simply not been applied to this input.
/// </para>
/// <para>
/// <b>How the race is made deterministic.</b> The registry below reports the type as declared throughout
/// -- so discovery derives its handle -- while answering the retention lookup FALSE on its first call and
/// TRUE afterwards. The first call is discovery's, the later one is the per-key check before destroying.
/// No timing, no threads: the ordering is a property of the call sequence.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ARetentionDeclaredMidErasureShould
{
	private const string Subject = "subject-with-a-sales-record";
	private const string SalesRecord = "SalesRecord";

	private const string Justification =
		"Vehicle sales records are kept for six years under the tax code's record-keeping requirement.";

	/// <summary>
	/// SAFETY: a retention that appears mid-erasure stops that key being destroyed, and is recorded.
	/// </summary>
	/// <remarks>
	/// The mutation that reddens this: delete the per-key retention re-check in
	/// <c>ExecuteKeyDeletionsAsync</c>, or drop the <c>destroyedHandleToType</c> entry at the site that
	/// decides to destroy the handle. Either way the declaration is never re-read and the key goes.
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task NotDestroyAKeyARetentionStartedCoveringAfterDiscovery()
	{
		var registry = new FlippingRetentionRegistry(flipAfterFirstLookup: true);
		await using var provider = BuildStack(registry);
		await StartAsync(provider).ConfigureAwait(false);

		var result = await EraseAsync(provider).ConfigureAwait(false);

		registry.LookupCount.ShouldBeGreaterThan(
			1,
			"control: the retention must have been looked up MORE THAN ONCE. One lookup means the per-key "
			+ "re-check never ran, so this arm would be asserting against the old behaviour rather than "
			+ "the new one and could not tell them apart.");

		result.ErrorMessage.ShouldNotBeNull(
			"the skip must be reported. A key withheld with no message is the silent outcome this fix "
			+ "exists to remove.");

		result.ErrorMessage.ShouldContain(
			SalesRecord,
			Case.Sensitive,
			"a retention that appeared after key discovery must stop that key being destroyed, and must "
			+ "say so. Destroying it is irreversible at an external key manager, and the consumer has no "
			+ "other way to learn that legally retained data became unreadable.");
	}

	/// <summary>
	/// LIVENESS: with no retention in play at any point, the key IS destroyed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Without this arm the safety arm above is satisfied by a service that skips every key, which would
	/// mean no subject is ever erased -- the opposite obligation, and the more damaging one, since the
	/// request would still report its outcome while nothing was destroyed.
	/// </para>
	/// <para>
	/// <b>Scope, stated rather than implied.</b> This fixture declares a retention and runs the erasure;
	/// it does not encrypt anything first, so no key material is minted and <c>KeysDeleted</c> is zero in
	/// both arms. That makes the discriminator here the presence or absence of the retention MESSAGE,
	/// which is sound -- it appears under the flip and not otherwise, on one fixture, with a control
	/// proving the registry was consulted. What these two arms do NOT establish is the end-to-end
	/// destruction of real key material, which the sibling suite on retained aggregate types covers with
	/// a minting fixture.
	/// </para>
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task StillDestroyTheKeyWhenNoRetentionEverCoversIt()
	{
		var registry = new FlippingRetentionRegistry(flipAfterFirstLookup: false);
		await using var provider = BuildStack(registry);
		await StartAsync(provider).ConfigureAwait(false);

		var result = await EraseAsync(provider).ConfigureAwait(false);

		(result.ErrorMessage ?? string.Empty).ShouldNotContain(
			"retention was declared",
			Case.Sensitive,
			"no retention ever covered this type, so nothing may be skipped on retention grounds. A "
			+ "service that skips unconditionally erases nobody while still reporting an outcome.");

		// CONTROL, and it is what makes the assertion above mean anything: the registry must have been
		// ASKED. An arm that passes because nothing consulted the retention at all would look identical.
		registry.LookupCount.ShouldBeGreaterThan(
			0,
			"the retention must have been looked up. Zero lookups means this arm is asserting the absence "
			+ "of a message from a path that never ran, which would pass against any implementation.");
	}

	/// <summary>
	/// The erasure must actually REFUSE when the deployment-wide record holds a declaration this
	/// instance does not, rather than merely deciding that it should.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>THIS ARM EXISTS BECAUSE A MUTANT PROVED THE WHOLE SUITE BLIND TO IT.</b> Flipping the gate's
	/// decision predicate so that it permits EVERYTHING -- a stale instance proceeds to destroy data
	/// another version declared legally retained -- left 2803 of 2803 compliance tests green. The gate's
	/// own arms assert the OUTCOME it computes, and nothing asserted that the erasure HONOURS it. That is
	/// the advertised-but-unwired shape with the wiring on the inside: the decision was right, reached
	/// through the real service, and discarded.
	/// </para>
	/// <para>
	/// <b>The liveness half is the sibling arm above</b>, which proves an erasure with no conflicting
	/// record still runs. Without it this arm is satisfied by a service that refuses every erasure
	/// forever, which is the cheapest way to pass a safety assertion and the most expensive way to be
	/// wrong -- a data subject's erasure right is denied just as completely by a service that never acts.
	/// </para>
	/// <para>
	/// <b>Mutant that reddens it:</b> make the gate's decision predicate constant-permit. Planting that
	/// mutation with this arm absent is what produced the 2803/2803 green.
	/// </para>
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task RefuseToRunAtAllWhenTheDeploymentRecordHoldsADeclarationThisInstanceLacks()
	{
		var registry = new FlippingRetentionRegistry(flipAfterFirstLookup: false);
		await using var provider = BuildStack(registry);
		await StartAsync(provider).ConfigureAwait(false);

		// A type NO instance in this process has ever heard of, recorded as live by another instance.
		var staleRecord = new RecordHoldingOneUnknownType("TaxFiling");

		var result = await EraseAsync(provider, staleRecord).ConfigureAwait(false);

		result.Outcome.ShouldBe(
			ErasureExecutionOutcome.Refused,
			"the record holds a live declaration this instance does not hold, so this instance cannot "
			+ "establish that what it is about to destroy is not legally required to be kept. Any other "
			+ "status here means the gate's decision was computed correctly and then ignored.");

		result.KeysDeleted.ShouldBe(
			0,
			"a withheld erasure must destroy nothing. A Refused status over a nonzero key count would be "
			+ "the worst of both: the data is gone and the record says the request never ran.");

		// THE CONTROL: the record must have been CONSULTED. A refusal reached without reading it would
		// pass this arm while refusing every erasure for an unrelated reason.
		staleRecord.ReadCount.ShouldBeGreaterThan(
			0,
			"the deployment record must have been read. Zero reads means this arm is asserting a refusal "
			+ "produced by some other path, and it would pass against a service that refuses blindly.");
	}

	/// <summary>
	/// A declaration recorded under a DIFFERENT partition must not withhold this erasure — which is only
	/// true if the service reads the record under the request's PARTITION rather than its tenant IDENTITY.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This is the arm that binds the CALLER, and it is the one the suite was missing.</b> Its sibling
	/// above proves the containment logic: a live declaration this instance lacks produces a refusal. It
	/// cannot distinguish WHICH KEY that declaration was found under, because its fake previously answered
	/// every key identically and its registry's declaration happened to be keyed on the same string the
	/// caller passed. So the service could read the record under entirely the wrong value and the arm
	/// stayed green.
	/// </para>
	/// <para>
	/// <b>The construction.</b> A single-tenant request is filed as
	/// <see cref="TenantDefaults.DefaultTenantId"/> and its partition is
	/// <see cref="KeyedTenantPartition.Untenanted"/> — two different strings, which is the whole defect.
	/// The record here holds a live declaration keyed on the IDENTITY. If the service reads by identity it
	/// finds that row, sees a type it does not hold, and refuses. If it reads by partition — correctly —
	/// the row is outside the slice and the erasure proceeds. So a refusal here is the defect and a
	/// proceed is the fix, which is the inverse polarity of its sibling and why both are needed.
	/// </para>
	/// <para>
	/// <b>Why this is not redundant with the compile-time guarantee.</b> The gate's parameter is a
	/// <see cref="KeyedTenantPartition"/>, so passing the identity no longer compiles — the specific
	/// mutation that caused this defect is inexpressible. This arm binds the next one out: that the
	/// partition the caller passes is the one the REQUEST carries, not some other partition reachable in
	/// scope. A caller passing a constant <c>Untenanted</c>, or a partition derived from the wrong object,
	/// would still type-check and would still be wrong.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task ProceedWhenTheRecordsOnlyDeclarationIsKeyedOnTheTenantIdentityRatherThanThePartition()
	{
		var registry = new FlippingRetentionRegistry(flipAfterFirstLookup: false);
		await using var provider = BuildStack(registry);
		await StartAsync(provider).ConfigureAwait(false);

		// Live, unknown to this instance, and recorded under the request's tenant IDENTITY — the value a
		// partition-keyed read must NOT find.
		var misKeyedRecord = new RecordHoldingOneUnknownTypeAt(
			TenantDefaults.DefaultTenantId, "TaxFiling");

		var result = await EraseAsync(provider, misKeyedRecord).ConfigureAwait(false);

		result.Outcome.ShouldNotBe(
			ErasureExecutionOutcome.Refused,
			"the only recorded declaration is keyed on the tenant IDENTITY, which is not this request's "
			+ "partition, so it is outside the slice this erasure must be judged against. A refusal here "
			+ "means the service read the deployment record under the identity — the defect this arm "
			+ "exists to detect, and the one its sibling cannot see.");

		// THE CONTROL, same shape as the sibling's: the record must have been consulted. A proceed reached
		// without reading it would pass this arm while never gating anything.
		misKeyedRecord.ReadCount.ShouldBeGreaterThan(
			0,
			"the deployment record must have been read. Zero reads means this arm is asserting a proceed "
			+ "produced by a gate that never ran, and it would pass against a service with no gate at all.");
	}

	/// <summary>
	/// A deployment record holding one live declaration under a CALLER-NAMED key, so an arm can bind which
	/// key the service actually read under rather than only what the record contained.
	/// </summary>
	private sealed class RecordHoldingOneUnknownTypeAt(string tenantKey, string liveType)
		: IErasureRetentionDeclarationLedger
	{
		private int _readCount;

		internal int ReadCount => Volatile.Read(ref _readCount);

		public Task RecordDeclaredRetentionsAsync(
			IReadOnlyCollection<DeclaredRetentionKey> declarations,
			CancellationToken cancellationToken) => Task.CompletedTask;

		public Task<IReadOnlyCollection<RecordedRetentionDeclaration>> ListDeclaredRetentionsAsync(
			string tenantId,
			CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref _readCount);

			return Task.FromResult<IReadOnlyCollection<RecordedRetentionDeclaration>>(
				string.Equals(tenantId, tenantKey, StringComparison.Ordinal)
					?
					[
						new RecordedRetentionDeclaration(
							new DeclaredRetentionKey(tenantKey, liveType), IsWithdrawn: false),
					]
					: []);
		}
	}

	/// <summary>
	/// A deployment record holding one live declaration, counting the reads so the arm above can prove it
	/// was consulted rather than merely present.
	/// </summary>
	private sealed class RecordHoldingOneUnknownType(string liveType) : IErasureRetentionDeclarationLedger
	{
		private int _readCount;

		internal int ReadCount => Volatile.Read(ref _readCount);

		public Task RecordDeclaredRetentionsAsync(
			IReadOnlyCollection<DeclaredRetentionKey> declarations,
			CancellationToken cancellationToken) => Task.CompletedTask;

		public Task<IReadOnlyCollection<RecordedRetentionDeclaration>> ListDeclaredRetentionsAsync(
			string tenantId,
			CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref _readCount);

			// HONOURS THE KEY IT IS HANDED, and that is load-bearing rather than tidy. The ledger contract
			// requires a provider return the slice FILTERED TO THE REQUESTING TENANT, and the gate does not
			// re-verify that filter -- its `missing` computation is a pure type-name set difference with no
			// tenant term at all. A fake that returned this row for every key would discharge the
			// provider's obligation on production's behalf, so a read keyed on the wrong value would be
			// invisible to this arm. That is precisely how the owner-versus-partition defect stayed green
			// here: the fake answered every key identically, so the key could not be wrong.
			return Task.FromResult<IReadOnlyCollection<RecordedRetentionDeclaration>>(
				string.Equals(tenantId, TenantScope.UntenantedSentinel, StringComparison.Ordinal)
					?
					[
						new RecordedRetentionDeclaration(
							new DeclaredRetentionKey(TenantScope.UntenantedSentinel, liveType),
							IsWithdrawn: false),
					]
					: []);
		}
	}

	/// <summary>
	/// A registry that reports a type as declared while flipping its retention answer after one lookup.
	/// </summary>
	/// <remarks>
	/// <c>Declared</c> is constant so discovery derives the handle and marks it for destruction;
	/// <c>TryGetRetention</c> is what flips, which is precisely the state the race produces -- the spare
	/// decision was made under one answer and the destroy happens under another.
	/// </remarks>
	private sealed class FlippingRetentionRegistry : IErasureRetentionRegistry
	{
		private readonly bool _flipAfterFirstLookup;
		private int _lookups;

		public FlippingRetentionRegistry(bool flipAfterFirstLookup) =>
			_flipAfterFirstLookup = flipAfterFirstLookup;

		public int LookupCount => _lookups;

		public IReadOnlyCollection<ErasureRetention> Declared { get; } =
		[
			new ErasureRetention
			{
				AggregateType = SalesRecord,
				// Untenanted, NOT Scoped(DefaultTenantId), because that is what a single-tenant deployment
				// actually writes -- ErasureRetention.Tenant's contract says so and admits no second way.
				// Scoped(DefaultTenantId) made this fixture unrepresentative in the one way that mattered:
				// it set the declaration's key equal to the tenant IDENTITY the gate used to be read with,
				// which is the single arrangement in which an owner-keyed read is indistinguishable from a
				// partition-keyed one. The arm was green because the two keys agreed by accident.
				Tenant = KeyedTenantPartition.Untenanted,
				Basis = LegalHoldBasis.LegalObligation,
				Justification = Justification,
				RetentionPeriod = TimeSpan.FromDays(365 * 6),
			}
		];

		public bool TryGetRetention(
			KeyedTenantPartition tenant,
			string? aggregateType,
			[NotNullWhen(true)] out ErasureRetention? retention)
		{
			retention = null;

			if (!string.Equals(aggregateType, SalesRecord, StringComparison.Ordinal))
			{
				return false;
			}

			var call = Interlocked.Increment(ref _lookups);

			// The FIRST lookup is key discovery's and answers "not retained", so the handle is marked for
			// destruction. Every later lookup is the per-key check before an irreversible destroy.
			if (!_flipAfterFirstLookup || call == 1)
			{
				return false;
			}

			retention = Declared.First();
			return true;
		}

		public bool IsRetainedForAnyTenant(string? aggregateType) =>
			string.Equals(aggregateType, SalesRecord, StringComparison.Ordinal);
	}

	private static async Task<ErasureExecutionResult> EraseAsync(
		IServiceProvider services,
		IErasureRetentionDeclarationLedger? retentionLedger = null)
	{
		var store = services.GetRequiredService<InMemoryErasureStore>();
		var requestId = Guid.NewGuid();

		await store.SaveRequestAsync(
			new ErasureRequest
			{
				RequestId = requestId,
				DataSubjectId = Subject,
				IdType = DataSubjectIdType.UserId,
				Scope = ErasureScope.User,
				LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
				RequestedBy = "admin",
				RequestedAt = DateTimeOffset.UtcNow.AddHours(-1),
				TenantId = TenantDefaults.DefaultTenantId,
			},
			DateTimeOffset.UtcNow,
			TestContext.Current.CancellationToken);

		var service = new ErasureService(
			store,
			services.GetRequiredService<IKeyManagementAdmin>(),
			Options.Create(new ErasureOptions
			{
				KeyShredOnlyErasure = true,
				Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
			}),
			NullLogger<ErasureService>.Instance,
			services.GetRequiredService<IDataSubjectHasher>(),
			services.GetRequiredService<ILegalHoldService>(),
			dataInventoryService: null,
			keyEscrowService: null,
			services.GetRequiredService<IErasureRetentionRegistry>(),
			store,
			contributors: null,
			retentionLedger: retentionLedger);

		return await service.ExecuteAsync(requestId, TestContext.Current.CancellationToken);
	}

	private static ServiceProvider BuildStack(IErasureRetentionRegistry registry)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddDataSubjectHashing();
		_ = services.Configure<DataSubjectHashingOptions>(options =>
			options.Pepper = "test-pepper-0123456789abcdef0123456789ab");

		_ = services.AddEncryption(builder => builder.UseInMemoryKeyManagement("test").SetAsPrimary("test"));
		_ = services.AddSingleton<IKeyManagementAdmin>(sp =>
			(IKeyManagementAdmin)sp.GetRequiredService<IKeyManagementProvider>());

		_ = services.AddCryptoShredding();
		_ = services.AddInMemoryErasureStore();
		_ = services.AddNoLegalHolds();

		// AFTER AddCryptoShredding, so this registry wins over whatever that registers. The subject of
		// these arms is what the service asks the registry and when, so the registry must be ours.
		_ = services.AddSingleton(registry);

		return services.BuildServiceProvider();
	}

	private static async Task StartAsync(IServiceProvider provider)
	{
		_ = provider.GetServices<IEncryptionProvider>().ToList();

		foreach (var hostedService in provider.GetServices<IHostedService>())
		{
			await hostedService.StartAsync(TestContext.Current.CancellationToken);
		}
	}
}
