// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


#pragma warning disable IDE0270 // Null check can be simplified

using System.Globalization;
using System.Text;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Abstract base class for IErasureStore conformance testing.
/// </summary>
/// <remarks>
/// <para>
/// Inherit from this class and implement <see cref="CreateStore"/> to verify that
/// your erasure store implementation conforms to the IErasureStore contract.
/// </para>
/// <para>
/// The test kit verifies core erasure store operations including request lifecycle,
/// status updates, completion, cancellation state machine, scheduled queries, list queries,
/// certificate management, and certificate cleanup.
/// </para>
/// <para>
/// <strong>COMPLIANCE-CRITICAL:</strong> IErasureStore implements GDPR Article 17 "Right to Erasure"
/// (Right to be Forgotten) with:
/// <list type="bullet">
/// <item><description>Grace period scheduling before deletion</description></item>
/// <item><description><c>SaveRequestAsync</c> THROWS <c>DuplicateErasureRequestException</c> on a duplicate
/// RequestId — and raises that type for no other condition, so a caller can read it as "already on file"
/// without risking a lost erasure request</description></item>
/// <item><description>STATE MACHINE: <c>RecordCancellationAsync</c> only allows Pending/Scheduled to cancel</description></item>
/// <item><description><c>RecordCompletionAsync</c> THROWS KeyNotFoundException if request not found</description></item>
/// <item><description>Automatic DataSubjectId hashing (SHA256) for privacy</description></item>
/// <item><description>Erasure certificates, as compliance records, with retention periods</description></item>
/// </list>
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // The kit resolves the store from a container built by the store's own registration
/// // extension, so every arm runs against the object a consumer actually gets -- including
/// // the ambient ITenantContext the extension registers. Constructing the store by hand
/// // certifies an instance you assembled rather than the one your registration produces.
/// public class SqlServerErasureStoreConformanceTests : ErasureStoreConformanceTestKit
/// {
///     private readonly ServiceProvider _provider;
/// 
///     public SqlServerErasureStoreConformanceTests(SqlServerFixture fixture) =&gt;
///         _provider = new ServiceCollection()
///             .AddLogging()
///             .AddSqlServerErasureStore(o =&gt;
///             {
///                 o.ConnectionString = fixture.ConnectionString;
///                 o.AutoCreateSchema = true;
///             })
///             .BuildServiceProvider();
/// 
///     protected override IErasureStore CreateStore() =&gt;
///         _provider.GetRequiredService&lt;IErasureStore&gt;();
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
	Justification = "Test method naming convention")]
public abstract partial class ErasureStoreConformanceTestKit : ConformanceTestKit
{
	/// <summary>
	/// Creates a fresh erasure store instance for testing.
	/// </summary>
	/// <returns>An IErasureStore implementation to test.</returns>
	protected abstract IErasureStore CreateStore();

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
	/// rows, keys or documents. A suite whose <see cref="CleanupAsync"/> <em>also</em> disposes a
	/// connection or client MUST override this with the data-only half — otherwise it disposes the store
	/// the arm is about to use, and every arm fails on a disposed handle rather than on the contract.
	/// </para>
	/// <para>
	/// Resetting <em>before</em> an arm is what makes the arm independent; resetting only afterwards makes
	/// every arm's starting state a function of whether its predecessor finished cleanly.
	/// </para>
	/// </remarks>
	protected virtual Task ResetDataAsync() => CleanupAsync();

	/// <summary>
	/// Creates the store for a single arm and clears residual data before the arm runs.
	/// </summary>
	/// <returns>A store ready for one conformance arm.</returns>
	/// <remarks>
	/// Every arm in this kit obtains its store here rather than from <see cref="CreateStore"/> directly.
	/// That is the only thing that causes <see cref="CleanupAsync"/> to run: a cleanup a deriver overrides
	/// but the kit never calls is indistinguishable, from the deriver's side, from one that works.
	/// </remarks>
	protected async Task<IErasureStore> CreateStoreForArmAsync()
	{
		var store = CreateStore();
		await ResetDataAsync().ConfigureAwait(false);
		return store;
	}

	/// <summary>
	/// Establishes <paramref name="tenantId"/> as the owner that saves made inside the returned scope will
	/// record, or returns <see langword="null"/> when this suite's store cannot resolve a named tenant.
	/// </summary>
	/// <param name="tenantId">The tenant that saves inside the scope must record as their owner.</param>
	/// <returns>
	/// A scope that restores the previous owner on disposal, or <see langword="null"/> when the store under
	/// test resolves no named tenant and the cross-owner arms therefore cannot run.
	/// </returns>
	/// <remarks>
	/// <para>
	/// <b>A store's owner term is not supplied by the caller, so the kit cannot name it on a request.</b>
	/// The owner an erasure records is resolved by the HOST, and a request naming a different tenant is
	/// refused — which is what makes the per-subject key the erasure destroys the same key the write path
	/// minted. So an arm that needs two rows under two owners cannot get them by setting a property; it
	/// needs the deployment's own resolution to answer differently for each save, which is what this scope
	/// is for.
	/// </para>
	/// <para>
	/// Override it when your store resolves its tenant from ambient context — the shipped stores accept an
	/// <c>ITenantContext</c>, and the framework's ambient holder exposes a scoped setter for exactly this
	/// purpose, so the override is one line. The default returns <see langword="null"/>, and the arms that
	/// need it then report through <see cref="ConformanceTestKit.OnArmSkipped"/> rather than passing
	/// silently: an arm that did not run and an arm that ran clean must not be the same result.
	/// </para>
	/// <para>
	/// <b>Returning a scope that does NOT change the recorded owner is worse than returning
	/// <see langword="null"/>.</b> The arms assert that two saves recorded two different owners and fail
	/// the suite when they did not, so a no-op scope is reported as a defect in the store rather than
	/// quietly weakening the check — but the message will name the wrong cause. If your store cannot
	/// resolve a named tenant, leave this unoverridden.
	/// </para>
	/// </remarks>
	protected virtual IDisposable? BeginOwnerScope(string tenantId) => null;

	/// <summary>
	/// Creates the same store this suite tests, but configured so a tenant is REQUIRED, or returns
	/// <see langword="null"/> when the suite does not supply one.
	/// </summary>
	/// <returns>A tenancy-requiring store, or <see langword="null"/>.</returns>
	/// <remarks>
	/// <para>
	/// <b>One arm needs this and it cannot be faked by a scope.</b> Estate-wide background discovery must
	/// carry no ambient-tenant term, and the realistic way that defect arrives is an author copying the
	/// nearest sibling statement -- which applies the term ONLY when tenancy is required. Under optional
	/// tenancy that copied term compiles to nothing, so an arm running against the ordinary store cannot
	/// tell the defect from the fix. Measured: with the suite's default store, planting the term exactly
	/// as the sibling writes it left the arm GREEN on both SQL providers.
	/// </para>
	/// <para>
	/// A suite that returns <see langword="null"/> gets an honest skip rather than a silent pass, because
	/// the arm would be unable to fail.
	/// </para>
	/// </remarks>
	protected virtual IErasureStore? CreateTenantRequiringStore() => null;

	/// <summary>
	/// Creates a test erasure request with the given parameters.
	/// </summary>
	/// <param name="requestId">Optional request identifier. If not provided, a new GUID is generated.</param>
	/// <param name="dataSubjectId">Optional data subject identifier.</param>
	/// <param name="tenantId">Optional tenant identifier for multi-tenant isolation.</param>
	/// <returns>A test erasure request.</returns>
	protected virtual ErasureRequest CreateErasureRequest(
		Guid? requestId = null,
		string? dataSubjectId = null,
		string? tenantId = null) =>
		new()
		{
			RequestId = requestId ?? GenerateRequestId(),
			DataSubjectId = dataSubjectId ?? $"user-{Guid.NewGuid():N}",
			IdType = DataSubjectIdType.UserId,
			TenantId = tenantId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.DataSubjectRequest,
			RequestedBy = "test-admin",
			RequestedAt = DateTimeOffset.UtcNow
		};

	/// <summary>
	/// Creates a test erasure certificate with the given parameters.
	/// </summary>
	/// <param name="certificateId">Optional certificate identifier. If not provided, a new GUID is generated.</param>
	/// <param name="requestId">Optional request identifier. If not provided, a new GUID is generated.</param>
	/// <param name="retainUntil">Optional retention end date. Default is 7 years from now.</param>
	/// <returns>A test erasure certificate.</returns>
	protected virtual ErasureCertificate CreateErasureCertificate(
		Guid? certificateId = null,
		Guid? requestId = null,
		DateTimeOffset? retainUntil = null) =>
		new()
		{
			Payload = new()
			{
				CertificateId = certificateId ?? Guid.NewGuid(),
				RequestId = requestId ?? Guid.NewGuid(),
				DataSubjectReference = $"hash-{Guid.NewGuid():N}",
				RequestReceivedAt = DateTimeOffset.UtcNow.AddHours(-1),
				CompletedAt = DateTimeOffset.UtcNow,
				Method = ErasureMethod.CryptographicErasure,
				Summary =
				new ErasureSummary
				{
					KeysDeleted = 5,
					RecordsAffected = 100,
					DataCategories = ["personal", "contact"],
					TablesAffected = ["Users", "Contacts"],
					DataSizeBytes = 10240
				},
				Verification = new VerificationSummary
			{
				Verified = true,
				Methods = VerificationMethod.KeyManagementSystem | VerificationMethod.AuditLog,
				VerifiedAt = DateTimeOffset.UtcNow,
				DeletedKeyIds = ["key-1", "key-2"]
			},
				LegalBasis = ErasureLegalBasis.DataSubjectRequest,
				RetainUntil = retainUntil ?? DateTimeOffset.UtcNow.AddYears(7)
			},
			Signature = $"sig-{Guid.NewGuid():N}"
		};

	/// <summary>
	/// The key the round-trip arms sign and verify with.
	/// </summary>
	/// <remarks>
	/// A fixed, obviously-synthetic value: it never leaves the test process, and the arms need both halves
	/// of the round trip to use the same key, which a generated one would make needlessly awkward to share.
	/// A fresh array on every read, so no arm can mutate the key another arm is about to use.
	/// </remarks>
	protected static byte[] ConformanceSigningKey =>
		Encoding.UTF8.GetBytes("erasure-store-conformance-signing-key-not-a-secret");

	/// <summary>
	/// Builds a certificate whose signature genuinely covers its payload, for the round-trip arms.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="CreateErasureCertificate"/> carries a placeholder signature, which is right for the arms
	/// that only care that a row was stored and read back. It cannot serve the arms that ask whether the
	/// payload survived the round trip, because a placeholder tells you nothing about the payload.
	/// </para>
	/// <para>
	/// Issued through the production boundary, so every derived provider suite exercises the claim validation
	/// as a side effect of asking for a signed certificate. A fixture whose claims do not hold is caught here
	/// rather than in whichever provider suite happens to look — and the payload this returns is the one that
	/// was signed, which is what the round-trip arms need.
	/// </para>
	/// </remarks>
	/// <returns>A certificate signed with <see cref="ConformanceSigningKey"/>.</returns>
	protected ErasureCertificate CreateSignedErasureCertificate() =>
		ErasureCertificateSigner.Issue(CreateErasureCertificate().Payload, ConformanceSigningKey, out _);

	/// <summary>
	/// Generates a unique request ID for test isolation.
	/// </summary>
	/// <returns>A unique request identifier.</returns>
	protected virtual Guid GenerateRequestId() => Guid.NewGuid();

	// A tenant no deployment under test is expected to resolve. The arms that use it assert it differs from
	// the owner the store actually recorded rather than trusting that, so a suite whose host does resolve
	// this term fails with a message saying so instead of asserting that a tenant does not match itself.
	private const string ForeignTenant = "conformance-tenant-the-host-does-not-resolve";

	// FirstOwner is a strict PREFIX of SecondOwner, and that is load-bearing rather than cosmetic: a filter
	// applied as a prefix or "starts with" match returns both rows when asked for the shorter term, which an
	// equality comparison does not. Two unrelated names would make that mutant invisible.
	private const string FirstOwner = "conformance-owner";
	private const string SecondOwner = "conformance-owner-second";

	// Carries a case distinction so a folding comparison has something to fold. The arm asserts the
	// distinction survived into the recorded owner before it relies on it.
	private const string MixedCaseOwner = "Conformance-Ordinal-Owner";

	/// <summary>
	/// The same three owners as OWNER IDENTITIES rather than as raw strings, for the mint-ledger arms.
	/// </summary>
	/// <remarks>
	/// The mint ledger takes a <see cref="TenantId"/> and not a string, deliberately: this subsystem carries
	/// an owner and a storage partition as two tenant-shaped values that are UNEQUAL in the default
	/// single-tenant deployment, and binding the partition where the owner belongs enumerates the empty set.
	/// The type is what makes that substitution fail to compile rather than fail silently at run time.
	/// </remarks>
	private static readonly TenantId FirstOwnerId = new(FirstOwner);

	/// <inheritdoc cref="FirstOwnerId"/>
	private static readonly TenantId SecondOwnerId = new(SecondOwner);

	/// <inheritdoc cref="FirstOwnerId"/>
	private static readonly TenantId MixedCaseOwnerId = new(MixedCaseOwner);

	/// <summary>Reads back the owner the store itself recorded for a request.</summary>
	/// <param name="store">The store under test.</param>
	/// <param name="requestId">The request whose recorded owner is wanted.</param>
	/// <returns>The owner term the store persisted, never null or empty.</returns>
	/// <remarks>
	/// The owner is READ rather than computed from a constant, and the difference is the whole reason these
	/// arms exist. A constant is a second derivation of a fact the store already decided; when the two
	/// disagree, the arm asserts against a term the store never used and reports a pass. Reading it back
	/// also means one arm covers a single-tenant host, a host with an explicit default identity, and a
	/// tenant-resolving host, without the kit having to know which it is looking at.
	/// </remarks>
	private static async Task<string> RecordedOwnerAsync(IErasureStore store, Guid requestId)
	{
		var status = await store.GetStatusAsync(requestId, CancellationToken.None).ConfigureAwait(false);
		if (status is null)
		{
			throw new TestFixtureAssertionException(
				$"Request {requestId} was saved but is not readable, so the owner the store recorded for it "
				+ "cannot be established.");
		}

		if (string.IsNullOrWhiteSpace(status.TenantId))
		{
			throw new TestFixtureAssertionException(
				$"Request {requestId} was saved with no recorded owner. The owner decides which per-subject "
				+ "key an erasure destroys, so a request that carries none has no key to destroy and would "
				+ "report a completed erasure having destroyed nothing. Resolve an owner on the save path.");
		}

		return status.TenantId;
	}

	private static Task<IReadOnlyList<ErasureStatus>> ListByTenantAsync(IErasureStore store, string? tenantId) =>
		GetQueryStore(store).ListRequestsAsync(
			status: null,
			tenantId: tenantId,
			fromDate: null,
			toDate: null,
			pageNumber: 1,
			pageSize: 100,
			CancellationToken.None);

	private static IErasureQueryStore GetQueryStore(IErasureStore store) =>
		(IErasureQueryStore?)store.GetService(typeof(IErasureQueryStore))
		?? throw new TestFixtureAssertionException("Store does not implement IErasureQueryStore via GetService.");

	private static IErasureCertificateStore GetCertificateStore(IErasureStore store) =>
		(IErasureCertificateStore?)store.GetService(typeof(IErasureCertificateStore))
		?? throw new TestFixtureAssertionException("Store does not implement IErasureCertificateStore via GetService.");

	#region Request Lifecycle Tests

	/// <summary>
	/// Verifies that saving a new request persists it successfully.
	/// </summary>
	public virtual async Task SaveRequestAsync_ShouldPersistRequest()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DateTimeOffset.UtcNow.AddDays(7);

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null)
		{
			throw new TestFixtureAssertionException(
				$"Request with RequestId {request.RequestId} was not found after SaveRequestAsync");
		}

		if (status.RequestId != request.RequestId)
		{
			throw new TestFixtureAssertionException(
				$"RequestId mismatch. Expected: {request.RequestId}, Actual: {status.RequestId}");
		}

		if (status.Status != ErasureRequestStatus.Scheduled)
		{
			throw new TestFixtureAssertionException(
				$"New request should have status Scheduled. Actual: {status.Status}");
		}
	}

	/// <summary>
	/// Verifies that saving a request with a duplicate ID throws
	/// <see cref="DuplicateErasureRequestException"/> — and that a first save of a fresh ID still stores a
	/// retrievable request.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Both halves are required. The safety half alone ("a duplicate throws") is satisfied perfectly by a
	/// store that throws on every insert; the liveness half — a fresh request saves and is then visible —
	/// is what rules that store out.
	/// </para>
	/// <para>
	/// Neither half, and not both together, rules out the store that reports <i>every</i> failure as a
	/// duplicate. Liveness establishes only that some insert succeeds, which says nothing about how a
	/// failure is reported, and requiring the specific exception type does not help when the blanket catch
	/// throws that type. That store is the subject of
	/// <see cref="SaveRequestAsync_NonDuplicateFailure_ShouldNotTranslateToDuplicate"/>, which is a
	/// separate arm because it needs a failure that is not a duplicate in order to say anything at all.
	/// </para>
	/// </remarks>
	public virtual async Task SaveRequestAsync_DuplicateId_ShouldThrowDuplicateErasureRequestException()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var requestId = GenerateRequestId();
		var request1 = CreateErasureRequest(requestId: requestId);
		var request2 = CreateErasureRequest(requestId: requestId);
		var scheduledTime = DateTimeOffset.UtcNow.AddDays(7);

		// LIVENESS: the first save of a fresh id must succeed and be readable back. A store that refuses
		// every insert would otherwise pass the duplicate assertion below while storing nothing at all.
		await store.SaveRequestAsync(request1, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		var stored = await store.GetStatusAsync(requestId, CancellationToken.None).ConfigureAwait(false);
		if (stored is null)
		{
			throw new TestFixtureAssertionException(
				$"A first save of a fresh RequestId {requestId} must store a retrievable request. The "
				+ "duplicate assertion below is vacuous against a store that accepts nothing.");
		}

		// SAFETY: the second save of the same id must fail, and must say WHICH condition failed. A bare
		// InvalidOperationException is not enough: an unprovisioned schema, a disposed store and an
		// unresolved tenant all surface as that type, so a caller branching on it would read a request
		// that was never stored as one already on file, and never re-file it.
		try
		{
			await store.SaveRequestAsync(request2, scheduledTime, CancellationToken.None).ConfigureAwait(false);
			throw new TestFixtureAssertionException(
				"Expected DuplicateErasureRequestException for duplicate RequestId but no exception was thrown");
		}
		catch (DuplicateErasureRequestException)
		{
			// Expected - SaveRequestAsync throws on duplicate, NOT upsert
		}
	}

	/// <summary>
	/// Verifies that SaveRequestAsync hashes the DataSubjectId.
	/// </summary>
	public virtual async Task SaveRequestAsync_ShouldHashDataSubjectId()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var rawDataSubjectId = "user@example.com";
		var request = CreateErasureRequest(dataSubjectId: rawDataSubjectId);
		var scheduledTime = DateTimeOffset.UtcNow.AddDays(7);

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null)
		{
			throw new TestFixtureAssertionException(
				"Request should be found after save");
		}

		// DataSubjectIdHash should NOT equal the raw DataSubjectId
		if (status.DataSubjectIdHash == rawDataSubjectId)
		{
			throw new TestFixtureAssertionException(
				"DataSubjectIdHash should be a hash, not the raw DataSubjectId");
		}

		// DataSubjectIdHash should be a hex string (SHA256 = 64 characters)
		if (string.IsNullOrEmpty(status.DataSubjectIdHash) || status.DataSubjectIdHash.Length != 64)
		{
			throw new TestFixtureAssertionException(
				$"DataSubjectIdHash should be a 64-character SHA256 hash. Actual length: {status.DataSubjectIdHash?.Length ?? 0}");
		}
	}

	/// <summary>
	/// Verifies that GetStatusAsync returns null for non-existent request.
	/// </summary>
	public virtual async Task GetStatusAsync_NonExistent_ShouldReturnNull()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var nonExistentId = GenerateRequestId();

		var status = await store.GetStatusAsync(nonExistentId, CancellationToken.None).ConfigureAwait(false);

		if (status is not null)
		{
			throw new TestFixtureAssertionException(
				"GetStatusAsync should return null for non-existent RequestId");
		}
	}

	/// <summary>
	/// Verifies that the tenant PARTITION a store assigns to a request survives a fresh read unchanged.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Why this arm exists, and why it is a round-trip rather than a value check.</b> An erasure request
	/// carries two tenancy facts that are different values: the tenant IDENTITY it was filed as, which
	/// decides which key decrypts the data, and the tenant PARTITION, which decides whose legal
	/// obligations apply. In a single-tenant deployment the identity is a real tenant term while the
	/// partition is the untenanted sentinel — so they are not interchangeable, and joining a declaration
	/// against the wrong one silently finds a slice nothing was ever written to.
	/// </para>
	/// <para>
	/// <b>The partition is <c>required</c>, which compels a store to ASSIGN it and does not compel the
	/// value to be RIGHT.</b> The retention-staleness decision on the erasure path is keyed on this value,
	/// so a store that assigns a constant, recomputes it from ambient state on each read, or loses it
	/// across persistence makes that decision answer the wrong question — and the failure is silent,
	/// because an empty slice is indistinguishable from a deployment that has declared no retentions.
	/// </para>
	/// <para>
	/// <b>WHICH PART OF THAT GAP THIS ARM CLOSES, STATED EXACTLY, BECAUSE IT IS ONE OF THREE.</b> A
	/// conformant store owes three things: (i) it assigns the partition from the request it was handed
	/// rather than from ambient state; (ii) the partition it assigned on write is the partition a later
	/// read returns; (iii) it does not derive the partition from the shape of the tenant term. <b>This arm
	/// binds (ii) ONLY.</b> It takes two independent reads across a status transition and requires them to
	/// agree, so a store deriving the value from ambient context rather than from the persisted row fails
	/// even when the first read happens to agree. <b>A store that assigns a single constant partition to
	/// every request passes this arm</b>, because a constant is perfectly stable.
	/// </para>
	/// <para>
	/// <b>WHERE THE OTHER TWO CLAUSES STAND, so nobody reads this kit as certifying more than it does.</b>
	/// Clause (i) is bound by <see cref="SaveRequestAsync_UnderRequiredTenancy_ShouldVaryTheTenantPartitionByOwner"/>,
	/// which requires two owner scopes to receive different partitions and so excludes the constant store
	/// this arm admits. <b>Clause (iii) is NOT BOUND BY ANY ARM IN THIS KIT.</b> The predicate that would
	/// bind it — two requests under one owner scope naming different tenant terms must receive the same
	/// partition — is not freely available, because a request naming a tenant the deployment did not
	/// resolve is refused before it is ever stored, which is the behaviour
	/// <see cref="SaveRequestAsync_ShouldRefuseARequestNamingATenantTheDeploymentDidNotResolve"/> asserts.
	/// Writing that arm without first settling which tenant terms are legal under a given scope produces
	/// an arm that fails against correct stores, and an arm that fails against correct code is worse than
	/// a missing one: it sends a provider author to fix a working guard. <b>So clause (iii) is a stated
	/// gap, not an oversight.</b>
	/// <i>(Superseded wording, quoted so a reader who absorbed it recognises it: "clauses (i) and (iii)
	/// are what exclude it, and they are bound by the two differential arms beside this one, not here."
	/// Clause (i) is; clause (iii) is not, and that sentence was written in the same pass that corrected a
	/// larger overclaim — a correction introducing a smaller version of the error it was fixing.)</i>
	/// <i>(Superseded wording, quoted so a reader who absorbed it recognises it: "That is the gap this arm
	/// closes" — it is not; it is one third of it, and the sentence credited one arm with all three.
	/// The same overclaim is in this change's commit body, which cannot be edited.)</i>
	/// </para>
	/// <para>
	/// <b>It asserts an INVARIANT, not a value, deliberately.</b> Which partition is correct depends on
	/// whether the store requires a tenant, which this kit cannot know and must not prescribe.
	/// </para>
	/// <para>
	/// <b>THE NON-EMPTY CHECK IS A GUARD AGAINST ONE NARROW CASE, NOT A LIVENESS PAIRING.</b> The state it
	/// excludes is already inexpressible for any store compiled in a nullable-enabled context:
	/// <c>ErasureStatus.TenantPartition</c> is <c>required</c> and non-nullable, and
	/// <c>KeyedTenantPartition</c> has a private constructor with no default, binds a concrete sentinel
	/// term for the untenanted case, and rejects an empty, whitespace-only, reserved or overlong term at
	/// its factory. So the TYPE excludes an empty partition — this check does not. The one input that
	/// reddens it is a nullable-oblivious consumer assigning <c>null!</c>, which is real but narrow, and
	/// is why the check is kept rather than deleted.
	/// <i>(Superseded wording, quoted for the same reason: "Liveness is asserted alongside safety … An arm
	/// that only compared two reads would be satisfied by a store returning the same empty or default
	/// value every time, which is the inert case this pairing exists to exclude." There is no default and
	/// an empty term is unconstructible, so the pairing was not what excluded that case. This change's
	/// commit body carries the same claim and cannot be edited.)</i>
	/// </para>
	/// </remarks>
	public virtual async Task SaveRequestAsync_ShouldRoundTripTheTenantPartitionUnchanged()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		// DueForExecution, not a future time: this arm drives a real status transition between its two
		// reads, and a request scheduled in the future is refused with NotDue before it can be claimed.
		var scheduledTime = DueForExecution;

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		var first = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (first is null)
		{
			throw new TestFixtureAssertionException(
				$"Request {request.RequestId} was not found after SaveRequestAsync, so the tenant "
				+ "partition could not be read back.");
		}

		// NARROW GUARD, NOT A LIVENESS PAIRING. An EMPTY partition is unconstructible:
		// KeyedTenantPartition has a private ctor and no default, Untenanted binds a concrete sentinel
		// term, and Scoped rejects empty, whitespace, the reserved sentinel and overlength. So the type
		// excludes that case, not this check. What this catches is a nullable-oblivious consumer
		// assigning null! -- narrow, but real, which is why it stays.
		// (Superseded comment, quoted so a reader who absorbed it recognises it: "LIVENESS: a store
		// returning a null or empty partition on every read would satisfy a comparison of two reads
		// while carrying no tenancy information at all.")
		if (first.TenantPartition is null || string.IsNullOrWhiteSpace(first.TenantPartition.TenantId))
		{
			throw new TestFixtureAssertionException(
				"TenantPartition must be non-null and carry a non-empty term. The retention-staleness "
				+ "decision on the erasure path is keyed on this value, and an absent partition makes "
				+ "that decision read a slice nothing was written to — which is indistinguishable from "
				+ "a deployment that declared no retentions.");
		}

		// DRIVE A REAL TRANSITION BETWEEN THE TWO READS. Without this the two reads are one moment
		// sampled twice: the same unchanged row, which no realistic defect distinguishes. The way a
		// provider actually loses the partition is a status transition whose UPDATE rebuilds the column
		// from ambient tenant context instead of leaving the stored value alone. The specification's
		// promise is a HISTORY CONSTRAINT -- assigned once at filing, changed by no later operation --
		// and a constraint about "later operations" is only bound if a later operation runs. The
		// obligation is stated for exactly this moment: the partition is persisted so a certificate
		// stays reproducible if the deployment is reconfigured between filing and execution, and the
		// read that matters happens at EXECUTION, on the far side of the transitions.
		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var transitioned = await store.UpdateStatusAsync(
			request.RequestId,
			ErasureRequestStatus.Failed,
			expectedStatus: null,
			"conformance",
			identity,
			CancellationToken.None).ConfigureAwait(false);

		if (transitioned != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"The status transition this arm drives between its two reads returned {transitioned} "
				+ "rather than Applied, so the arm could not observe whether the transition preserves "
				+ "the tenant partition. This is a fixture failure, not a partition defect.");
		}

		// SAFETY: a SECOND independent read must agree, now ACROSS a transition. A store that derives
		// the partition from ambient context rather than from the persisted row can satisfy a single
		// read and fail here -- and so can a store whose UPDATE rebuilds the column.
		var second = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (second is null)
		{
			throw new TestFixtureAssertionException(
				$"Request {request.RequestId} was found on the first read and not the second, so the "
				+ "store is not durable for this request.");
		}

		if (!string.Equals(
			first.TenantPartition.TenantId,
			second.TenantPartition?.TenantId,
			StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"TenantPartition changed between two reads of the same request: first read returned "
				+ $"'{first.TenantPartition.TenantId}', second returned "
				+ $"'{second.TenantPartition?.TenantId}'. The partition must be persisted with the "
				+ "request, not recomputed from ambient state, or the retention decision depends on "
				+ "which process happens to read it.");
		}
	}

	/// <summary>
	/// Verifies a store REFUSES a request whose own tenant term disagrees with the resolved owner, rather
	/// than filing it into whichever partition the caller named.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The ambient term is authoritative on the write, and this arm binds that the store enforces
	/// it.</b> If a store accepted a request naming a tenant the deployment did not resolve, a caller
	/// could file an erasure into another tenant's partition — and the retention-staleness decision would
	/// then judge that erasure against the wrong tenant's declarations.
	/// </para>
	/// <para>
	/// <b>Why a refusal rather than a comparison of two partitions.</b> This arm was first written to save
	/// two requests with different tenant terms under one owner and require their partitions to agree. That
	/// scenario is UNREACHABLE: the owner resolution refuses the mismatch before any partition is assigned,
	/// so the comparison could never run. Asserting the refusal binds the property that actually holds, at
	/// the layer that actually holds it — and it is the stronger statement, because a store that refuses
	/// cannot assign a wrong partition at all.
	/// </para>
	/// <para>
	/// <b>Value-free, so it imposes nothing on a store's choice of partition</b> — only on what it must
	/// reject. It needs no tenancy mode, no owner scope and no skip path, so it runs on every deriver.
	/// </para>
	/// </remarks>
	public virtual async Task SaveRequestAsync_ShouldRefuseARequestNamingATenantTheDeploymentDidNotResolve()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		var mismatched = CreateErasureRequest(tenantId: "partition-probe-not-the-resolved-owner");

		// The fixture's own precondition, asserted rather than assumed: if the supplied term does not reach
		// the request, this arm proves nothing about mismatch handling.
		if (!string.Equals(
			mismatched.TenantId,
			"partition-probe-not-the-resolved-owner",
			StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"CreateErasureRequest did not carry the supplied tenantId onto the request, so this arm "
				+ "cannot construct the mismatch it exists to test. Override CreateErasureRequest so the "
				+ "tenantId argument reaches ErasureRequest.TenantId.");
		}

		var refused = false;

		try
		{
			await store.SaveRequestAsync(
				mismatched, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);
		}
		catch (ErasureOperationException)
		{
			refused = true;
		}
		catch (TenantRequiredException)
		{
			// Also a refusal, and the correct one for a store that requires a tenant and has none ambient.
			refused = true;
		}

		if (!refused)
		{
			throw new TestFixtureAssertionException(
				"A request naming a tenant this deployment did not resolve was ACCEPTED. The ambient term "
				+ "must be authoritative on the write: accepting the caller's term lets a request be filed "
				+ "into another tenant's partition, and the retention-staleness decision would then judge "
				+ "the erasure against the wrong tenant's declarations.");
		}
	}

	/// <summary>
	/// Verifies that under required tenancy the partition actually tracks the owner, rather than being a
	/// constant the store assigns to everything.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This is the arm that rejects the constant-partition store.</b> A store assigning one fixed
	/// partition to every request satisfies a round-trip check and a
	/// not-derived-from-the-request check, and still breaks the retention-staleness decision: the gate
	/// joins declarations against a slice nothing was ever written to, finds nothing, and cannot
	/// distinguish that from a deployment that declared no retentions. Two saves under two different
	/// owners must therefore yield two different partitions.
	/// </para>
	/// <para>
	/// <b>It asks the deriver for itself under a named configuration rather than asking what its
	/// configuration is.</b> <see cref="CreateTenantRequiringStore"/> is that question, and a suite that
	/// does not answer it is skipped with an honest reason — under optional tenancy the partition
	/// legitimately does not vary by owner, so the arm could not fail and must not pretend to.
	/// </para>
	/// <para>
	/// <b>KNOWN GAP, stated rather than implied.</b> This pair binds the reachable harm: a partition that
	/// is constant, and a partition that is the caller's identity. It does NOT bind the other direction
	/// of the specification — that a host WITHOUT multi-tenancy yields exactly
	/// <see cref="KeyedTenantPartition.Untenanted"/> — because asserting that requires the kit to know it
	/// is looking at a non-multi-tenant store, and nothing in this contract tells it. That direction is
	/// UNVERIFIED by this kit.
	/// </para>
	/// </remarks>
	public virtual async Task SaveRequestAsync_UnderRequiredTenancy_ShouldVaryTheTenantPartitionByOwner()
	{
		// Through CreateStoreForArmAsync first so a deriver's cleanup runs for this arm as for every other.
		_ = await CreateStoreForArmAsync().ConfigureAwait(false);
		var store = CreateTenantRequiringStore();

		if (store is null)
		{
			SkipArm(
				nameof(SaveRequestAsync_UnderRequiredTenancy_ShouldVaryTheTenantPartitionByOwner),
				capability: null,
				"the suite does not override CreateTenantRequiringStore, so this arm cannot run with tenancy "
				+ "required -- and under optional tenancy the partition legitimately does not vary by owner, "
				+ "so the arm could not fail. Whether this store's partition tracks the owner rather than "
				+ "being a constant is UNVERIFIED.");
			return;
		}

		var partitions = new string?[2];
		var owners = new[] { FirstOwner, SecondOwner };

		for (var i = 0; i < owners.Length; i++)
		{
			using var scope = BeginOwnerScope(owners[i]);
			_ = scope;

			var request = CreateErasureRequest();
			await store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None)
				.ConfigureAwait(false);

			var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
				.ConfigureAwait(false);

			if (status is null)
			{
				throw new TestFixtureAssertionException(
					$"A request saved under owner '{owners[i]}' was not readable back, so this arm cannot "
					+ "compare partitions across owners.");
			}

			partitions[i] = status.TenantPartition?.TenantId;
		}

		if (string.Equals(partitions[0], partitions[1], StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"Two requests saved under two DIFFERENT owners both received partition "
				+ $"'{partitions[0]}'. Under required tenancy the partition must track the owner; a store "
				+ "assigning one constant partition passes a round-trip check while the "
				+ "retention-staleness decision joins declarations against a slice nothing was ever "
				+ "written to — which is indistinguishable from a deployment that declared no retentions, "
				+ "so the resulting destruction of a legally retained key is silent.");
		}
	}

	#endregion

	#region Status Update Tests

	/// <summary>
	/// Verifies that the general status member applies a write presented by the holder of the claim.
	/// </summary>
	/// <remarks>
	/// The request is claimed first because the write is FENCED: a status write that advances the
	/// attestation is applied only for the identity the request currently carries. An arm that wrote
	/// without claiming would be measuring the refusal rather than the write.
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ShouldUpdateStatus()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DueForExecution;

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var updated = await store.UpdateStatusAsync(
			request.RequestId,
			ErasureRequestStatus.Failed,
			expectedStatus: null,
			"conformance",
			identity,
			CancellationToken.None).ConfigureAwait(false);

		if (updated != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"UpdateStatusAsync must apply a terminal write presented by the claim holder. Actual: {updated}");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null)
		{
			throw new TestFixtureAssertionException(
				"Request should be found after update");
		}

		if (status.Status != ErasureRequestStatus.Failed)
		{
			throw new TestFixtureAssertionException(
				$"Status should be Failed after update. Actual: {status.Status}");
		}
	}

	/// <summary>
	/// Verifies that taking execution custody stamps ExecutedAt.
	/// </summary>
	/// <remarks>
	/// ExecutedAt is the only record of WHEN an erasure began, and a store that leaves it null gives an
	/// operator no way to tell a request that started an hour ago from one that started last week -- so
	/// a stalled erasure becomes indistinguishable from a fresh one. It is stamped by the claim rather
	/// than by a status write because the claim is the moment execution begins.
	/// </remarks>
	public virtual async Task ClaimForExecutionAsync_ShouldSetExecutedAt()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DueForExecution;

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		// Check initial state - ExecutedAt should be null
		var initialStatus = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);
		if (initialStatus?.ExecutedAt is not null)
		{
			throw new TestFixtureAssertionException(
				"ExecutedAt should be null before the request is claimed for execution");
		}

		_ = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null)
		{
			throw new TestFixtureAssertionException(
				"Request should be found after update");
		}

		if (status.ExecutedAt is null)
		{
			throw new TestFixtureAssertionException(
				"ExecutedAt should be stamped when execution custody is taken");
		}
	}

	/// <summary>
	/// Verifies that the general status member reports NOT FOUND for a request that does not exist.
	/// </summary>
	/// <remarks>
	/// A terminal status is written rather than the claimed one, deliberately: taking custody has its
	/// own member, so this arm would otherwise be refused for the wrong reason and would pass against a
	/// store that never looks the request up at all.
	/// </remarks>
	public virtual async Task UpdateStatusAsync_NonExistent_ShouldReportNotFound()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var nonExistentId = GenerateRequestId();

		var updated = await store.UpdateStatusAsync(
			nonExistentId,
			ErasureRequestStatus.Failed,
			expectedStatus: null,
			"conformance",
			claimIdentity: null,
			CancellationToken.None).ConfigureAwait(false);

		if (updated == ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"UpdateStatusAsync should return false for non-existent RequestId");
		}
	}

	/// <summary>
	/// Verifies that a scheduled request cannot be claimed before its grace period has elapsed, and that it
	/// can be once it has.
	/// </summary>
	public virtual async Task ClaimForExecutionAsync_InsideTheGracePeriod_ShouldBeRefusedAsNotDue()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		// SAFETY. A request whose grace period has not elapsed must not be claimable. The grace period is the
		// window in which an erasure can still be cancelled; a claim granted inside it lets the caller destroy
		// keys while a cancellation is still owed, after which the cancellation can no longer succeed.
		var notYetDue = CreateErasureRequest();
		await store.SaveRequestAsync(notYetDue, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None)
			.ConfigureAwait(false);

		var refused = await store.ClaimForExecutionAsync(
			notYetDue.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (refused.Outcome != ErasureClaimOutcome.NotDue)
		{
			throw new TestFixtureAssertionException(
				$"A request scheduled seven days from now must be refused as NotDue; the store answered "
				+ $"{refused.Outcome}. Granting it lets a caller destroy keys inside the grace period.");
		}

		if (refused.ClaimIdentity is not null)
		{
			throw new TestFixtureAssertionException("A refused claim must carry no identity.");
		}

		var stillScheduled = await store.GetStatusAsync(notYetDue.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (stillScheduled?.Status != ErasureRequestStatus.Scheduled)
		{
			throw new TestFixtureAssertionException(
				$"A NotDue refusal must leave the request Scheduled, so it can still be cancelled; it is now "
				+ $"{stillScheduled?.Status}.");
		}

		// LIVENESS. The same store must still grant a request whose scheduled time has passed, or a store
		// that refuses every claim would satisfy the arm above.
		var due = CreateErasureRequest();
		await store.SaveRequestAsync(due, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var granted = await store.ClaimForExecutionAsync(
			due.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (granted.Outcome != ErasureClaimOutcome.Granted)
		{
			throw new TestFixtureAssertionException(
				$"A request whose scheduled time has passed must be granted; the store answered {granted.Outcome}.");
		}
	}

	/// <summary>
	/// A scheduled-execution instant already in the past, for arms that claim the request they file.
	/// </summary>
	/// <remarks>
	/// A store refuses to claim a request inside its grace period, so an arm that needs custody must file
	/// the request as already due.
	/// </remarks>
	protected static DateTimeOffset DueForExecution => DateTimeOffset.UtcNow.AddMinutes(-5);

	/// <summary>
	/// Verifies that custody is EXCLUSIVE: of two callers that both try to claim the same scheduled
	/// request, exactly one is granted it.
	/// </summary>
	/// <remarks>
	/// This is the SAFETY half. A store that grants the claim unconditionally passes every other arm in
	/// this region and fails here, because both callers are told they own the request — and each then
	/// erases the same subject and writes its own completion certificate, one of which attests to
	/// destroying keys that the other had already destroyed.
	/// <para>
	/// The arm also binds WHICH refusal the loser is given, because the two refusals oblige opposite
	/// behaviour of the caller and the wrong one strands the erasure. See the comments at the assertion.
	/// </para>
	/// </remarks>
	public virtual async Task ClaimForExecutionAsync_SecondClaimOfTheSameRequest_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var first = await store.ClaimForExecutionAsync(
			request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		// Asserted here rather than left to a sibling arm: without it, a store that refuses EVERY claim
		// passes the refusal below while being entirely inert.
		if (first.Outcome != ErasureClaimOutcome.Granted)
		{
			throw new TestFixtureAssertionException(
				$"The first claim of a Scheduled request must be granted; the store answered {first.Outcome}.");
		}

		var second = await store.ClaimForExecutionAsync(
			request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (second.Outcome == ErasureClaimOutcome.Granted)
		{
			throw new TestFixtureAssertionException(
				"The second claim of an already-claimed request must be refused. This store granted it, "
				+ "so two concurrent callers would both execute the erasure and both write a certificate.");
		}

		// THE REFUSAL MUST BE ALREADY-CLAIMED, NOT WRONG-STATUS, and the difference is not cosmetic: the
		// two oblige opposite behaviour of the caller. Already-claimed means another instance holds the
		// request and it is COMING BACK when that lease elapses, so the caller should keep offering it.
		// A status mismatch means the request has moved on and the caller should STOP. A store that
		// reports the mismatch -- which is tempting, because granting the claim advances the status --
		// tells the second contender to abandon a request that is still live. That strands the erasure,
		// which is the exact defect the lease exists to remove, reintroduced one level up.
		if (second.Outcome != ErasureClaimOutcome.AlreadyClaimed)
		{
			throw new TestFixtureAssertionException(
				$"The second claim must be refused as AlreadyClaimed; this store answered {second.Outcome}. "
				+ "A status mismatch tells the caller to stop offering a request that is still coming back.");
		}

		if (second.ClaimIdentity is not null)
		{
			throw new TestFixtureAssertionException(
				"A refused claim must carry no identity. This store handed one to a caller it refused, "
				+ "and the fence would then accept it as proof of custody.");
		}
	}

	/// <summary>
	/// Verifies that a request another caller has CLAIMED cannot be put back to
	/// <see cref="ErasureRequestStatus.Scheduled" />.
	/// </summary>
	/// <remarks>
	/// <para>
	/// THE ARM ABOVE GUARDS THE CLAIM. THIS ONE GUARDS THE CLAIM'S ENABLING STATE, and without it the
	/// pair is defeated from the other side. <c>Scheduled</c> is the single state the claim succeeds
	/// from, so a store that writes it unconditionally does not record an outcome -- it hands the claim
	/// to the next caller. The second claim is then refused by nobody, because it is not a second claim
	/// at all: it is a first claim of a request that was silently re-offered while its owner was still
	/// erasing.
	/// </para>
	/// <para>
	/// The consequence is the one the arm above already names, reached by a different route: two callers
	/// erase the same subject and each writes its own completion certificate, one of them attesting that
	/// keys were destroyed when its own pass found nothing left to destroy. A signed certificate is
	/// evidence a consumer hands an auditor, so the false one is an authenticated false statement.
	/// </para>
	/// <para>
	/// A READ-THEN-WRITE GUARD IN THE CALLER DOES NOT DISCHARGE THIS. The scheduler's retry path reads
	/// the current status and declines to reset a claimed request, which narrows the window and cannot
	/// close it: the claim may land between that read and the write. The refusal has to be the store's,
	/// in one indivisible operation, which is why this arm belongs here and not beside the caller.
	/// </para>
	/// <para>
	/// Its liveness twin is <see cref="UpdateStatusAsync_ResetToScheduledOfAFailedRequest_ShouldSucceed" />.
	/// Without that twin a store could pass this arm by refusing every reset, which would break the
	/// retry path completely and leave every transient failure terminal.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ResetToScheduledOfAClaimedRequest_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// THE HOLDER'S OWN IDENTITY IS PRESENTED, DELIBERATELY. Omitting it would also be refused, but by
		// the CLAIM FENCE rather than by the transition partition -- so the arm would pass against a store
		// whose partition permits the reset, which is the property it exists to bind. Presenting the
		// identity takes the fence out of the question and leaves only the partition to answer it.
		var reset = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.Scheduled, expectedStatus: null, "retry", identity, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		// The status is checked as well as the return value, and deliberately: a store that returns false
		// and writes anyway is the worst of the three outcomes, because the caller is told it was refused.
		if (reset == ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.InProgress)
		{
			throw new TestFixtureAssertionException(
				"Putting a CLAIMED request back to Scheduled must be refused and must leave the status "
				+ $"InProgress. This store returned {reset} and left the status {status?.Status}. "
				+ "Scheduled is the state the claim succeeds from, so writing it over InProgress offers "
				+ "the request to a second caller while the first is still erasing the subject: both "
				+ "complete, and both sign a certificate.");
		}
	}

	/// <summary>
	/// Verifies that a legal hold cannot be written over a request that has already reached
	/// <see cref="ErasureRequestStatus.Completed" />.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A write of <c>BlockedByLegalHold</c> deliberately bypasses the claim fence, because a hold recorded
	/// while an executor holds the claim MUST land or the hold is silently dropped. That exemption is
	/// correct and this arm does not challenge it. What the exemption must NOT also bypass is
	/// TERMINALITY.
	/// </para>
	/// <para>
	/// The route this binds is two legal steps composing into a forbidden one. <c>Completed</c> is refused
	/// as a source for <c>Scheduled</c>, and correctly so. But nothing refused <c>Completed</c> as a source
	/// for <c>BlockedByLegalHold</c>, and <c>BlockedByLegalHold</c> is a permitted source for
	/// <c>Scheduled</c> — that is how a hold is released and it must stay permitted. So a hold written over
	/// a finished request LAUNDERED a terminal status into a resettable one, and the legitimate release
	/// path then re-offered it. The request is claimed again, erased again, and a SECOND completion
	/// certificate is written for one erasure. A signed certificate is evidence a consumer hands an
	/// auditor, so the duplicate is an authenticated false statement about what happened.
	/// </para>
	/// <para>
	/// Neither step is wrong on its own, which is why no single-step transition table detects this and why
	/// a store can hold a correct table and still admit it. The property is one of the relation's CLOSURE,
	/// not of any pair in it.
	/// </para>
	/// <para>
	/// A hold over a finished erasure also cannot DO anything: the keys are destroyed and the records are
	/// gone, so there is nothing left for the hold to withhold. Refusing it costs the controller no
	/// capability.
	/// </para>
	/// <para>
	/// Its liveness twin is <see cref="UpdateStatusAsync_LegalHoldOverAClaimedRequest_ShouldLand" />.
	/// Without that twin a store could pass this arm by refusing every hold that meets a non-resettable
	/// status, which would break the exemption this arm exists to preserve.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_LegalHoldOverATerminalRequest_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// DRIVEN TO Completed THROUGH THE REAL COMPLETION PATH, not by writing the status directly.
		// RecordCompletionAsync is what sets CompletedAt and the certificate id alongside the status, so a
		// request completed any other way would not be in the state this arm is about.
		var completed = await store.RecordCompletionAsync(
				request.RequestId, keysDeleted: 3, recordsAffected: 30, Guid.NewGuid(), identity, CancellationToken.None)
			.ConfigureAwait(false);

		if (completed != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"This arm's PREMISE failed rather than its assertion: the request could not be driven to "
				+ $"Completed, because RecordCompletionAsync answered {completed}. Nothing about the hold "
				+ "has been tested. Fix the fixture before reading this as a pass or a failure.");
		}

		// NO IDENTITY IS PRESENTED, deliberately, and it is the realistic shape: a compliance officer
		// recording a hold holds no execution claim. It also keeps the claim fence out of the question,
		// because the exemption lets a hold through it — so only terminality can answer this write.
		var held = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.BlockedByLegalHold, expectedStatus: null,
				"hold raised after completion", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		// The resulting status is asserted as well as the return value: a store that reports a refusal and
		// writes anyway is the worst outcome of the three, because the caller is told it was refused.
		if (held == ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.Completed)
		{
			throw new TestFixtureAssertionException(
				"A legal hold must not be written over a COMPLETED request, and must leave the status "
				+ $"Completed. This store returned {held} and left the status {status?.Status}. "
				+ "BlockedByLegalHold is a permitted source for Scheduled, so admitting it here turns a "
				+ "terminal request back into a resettable one: the erasure is re-offered, executed a "
				+ "second time, and a second completion certificate is signed for one erasure.");
		}
	}

	/// <summary>
	/// Verifies that a request which already holds a completion certificate is never re-offered for
	/// execution, WHATEVER status it currently carries.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the arm that generalises
	/// <see cref="UpdateStatusAsync_LegalHoldOverATerminalRequest_ShouldBeRefused" />, and it exists because
	/// that arm is not enough on its own. The legal hold was never the hole. The mechanism is that ANY
	/// target which is unconditional and not itself terminal is a one-step exit from the terminal set, and
	/// the hold is only one of several: <c>Failed</c>, <c>PartiallyCompleted</c> and
	/// <c>CompletedExceptConcurrentWrites</c> are all unconditional and all absent from the owned-or-terminal
	/// set. So a provider can refuse the hold route and still admit
	/// <c>Completed -> Failed -> Scheduled</c>, which needs no hold, no exemption, and two ordinary
	/// supervisor writes.
	/// </para>
	/// <para>
	/// <b>And that route cannot be closed by forbidding its second step.</b> Resetting a genuinely failed
	/// request to <c>Scheduled</c> is how a transient failure is ever retried, and
	/// <see cref="UpdateStatusAsync_ResetToScheduledOfAFailedRequest_ShouldSucceed" /> positively requires
	/// it. The only thing that separates "failed, retry it" from "completed, then relabelled failed" is
	/// what happened BEFORE the current status — which is history, and no predicate over the status pair
	/// can see it.
	/// </para>
	/// <para>
	/// So the invariant is stated over the EVIDENCE instead: a request that already has a completion
	/// certificate is never re-offered. That is the property the certificate guarantee actually needs — at
	/// most one certificate per request — expressed as a durable, monotone fact rather than as a set of
	/// statuses, and it closes every laundering route at once because it never consults the status at all.
	/// It also leaves the retry path intact: a request that <c>Failed</c> with nothing succeeding has no
	/// certificate, because the certificate is persisted only when something succeeded.
	/// </para>
	/// <para>
	/// The fixture drives the request to <c>Completed</c> and then relabels it <c>Failed</c> — a status a
	/// supervisor may legitimately write — so the arm binds the general property and not the hold.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ReOfferingACertifiedRequest_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var completed = await store.RecordCompletionAsync(
				request.RequestId, keysDeleted: 5, recordsAffected: 50, Guid.NewGuid(), identity, CancellationToken.None)
			.ConfigureAwait(false);

		if (completed != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"This arm's PREMISE failed rather than its assertion: the request could not be driven to "
				+ $"Completed, because RecordCompletionAsync answered {completed}. Nothing has been tested.");
		}

		// NO LEGAL HOLD ANYWHERE IN THIS ROUTE. Failed is an ordinary unconditional outcome a supervisor
		// may write, and it is absent from the owned-or-terminal set, so it is a one-step exit from
		// terminality that a hold-specific guard does not see.
		_ = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.Failed, expectedStatus: null,
				"relabelled after completion", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var reoffered = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, expectedStatus: null,
				"retry", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (reoffered == ErasureWriteOutcome.Applied || status?.Status == ErasureRequestStatus.Scheduled)
		{
			throw new TestFixtureAssertionException(
				"A request that already holds a completion certificate must never be re-offered for "
				+ $"execution. This store returned {reoffered} and left the status {status?.Status}. The "
				+ "route used no legal hold: Completed was relabelled Failed, which a supervisor may do, "
				+ "and Failed is resettable because that is how a transient failure is retried. Only the "
				+ "EXISTENCE OF THE CERTIFICATE distinguishes the two cases, so the refusal has to rest on "
				+ "that rather than on the status pair. Admitting it re-executes a finished erasure and "
				+ "signs a second certificate over one erasure.");
		}
	}

	/// <summary>
	/// Verifies that a PARTIALLY completed erasure can still be re-offered, so the personal data it did
	/// not reach is eventually erased.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The LIVENESS twin of <see cref="UpdateStatusAsync_ReOfferingACertifiedRequest_ShouldBeRefused" />,
	/// and it exists because the obvious reading of that arm is too strong. A partial erasure DOES hold a
	/// certificate — the framework persists one whenever any work succeeded, precisely so a partial outcome
	/// is evidenced rather than merely logged — so a guard keyed on "any certificate exists" refuses to
	/// re-offer it, and the records the pass could not reach are then never erased by anybody.
	/// </para>
	/// <para>
	/// That failure direction is the opposite of the duplicate-certificate one and it is not obviously
	/// less serious: one re-erases data that is already gone, the other leaves a data subject's records in
	/// place after they asked for erasure. A guard has to separate them, and the discriminator is whether
	/// the erasure is FINISHED rather than whether evidence exists — two certificates for one request are
	/// legitimate when the first attests a partial outcome and the second the completion.
	/// </para>
	/// <para>
	/// So the marker is the completion instant, written only by the genuinely final completion path, and
	/// never by a partial one. A store that keys its refusal on certificate existence instead passes the
	/// safety twin and fails this arm.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ReOfferingAPartiallyCompletedRequest_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// A certificate FOR THIS REQUEST, which is what makes this arm non-vacuous: without it the arm
		// passes under a certificate-keyed guard as well as a completion-keyed one and distinguishes
		// nothing. The service writes one exactly here — whenever some work succeeded and a location was
		// left uncovered — so a partial outcome is evidenced rather than merely logged. The request is NOT
		// completed: nothing sets a completion instant on this path.
		await GetCertificateStore(store)
			.SaveCertificateAsync(CreateErasureCertificate(requestId: request.RequestId), CancellationToken.None)
			.ConfigureAwait(false);

		var partial = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.PartiallyCompleted, expectedStatus: null,
				"one location uncovered", identity, CancellationToken.None)
			.ConfigureAwait(false);

		if (partial != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"This arm's PREMISE failed rather than its assertion: the request could not be put into "
				+ $"PartiallyCompleted, because the store answered {partial}. Nothing has been tested.");
		}

		var reoffered = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, expectedStatus: null,
				"retry the uncovered locations", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (reoffered != ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.Scheduled)
		{
			throw new TestFixtureAssertionException(
				"A PARTIALLY completed erasure must remain re-offerable, and this store answered "
				+ $"{reoffered} leaving the status {status?.Status}. A partial erasure carries a "
				+ "certificate for the work that DID succeed, so a refusal keyed on certificate existence "
				+ "strands it: the locations the pass could not reach are then never erased by anybody, "
				+ "which is a data subject's erasure request going unfulfilled. The refusal must key on "
				+ "whether the erasure FINISHED, not on whether evidence exists.");
		}
	}

	/// <summary>
	/// Verifies that a legal hold DOES land on a request an executor currently owns.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The LIVENESS twin of <see cref="UpdateStatusAsync_LegalHoldOverATerminalRequest_ShouldBeRefused" />,
	/// and the arm that stops its fix from over-refusing. A hold recorded while an executor holds the claim
	/// MUST land. Withholding an erasure is recoverable by releasing the hold; destroying records the
	/// controller has asserted a legal basis to retain is not, so the asymmetry is resolved in favour of
	/// the hold landing.
	/// </para>
	/// <para>
	/// Without this arm, a store could satisfy the safety twin by refusing a hold over anything that is not
	/// freely resettable — which would include the claimed, mid-run request that is the single most
	/// important case for a hold to reach.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_LegalHoldOverAClaimedRequest_ShouldLand()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		// Claimed and NOT completed, so the request is OWNED — an executor is mid-run. This is the state a
		// hold most needs to reach, and the one the claim fence would refuse without the exemption.
		_ = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var held = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.BlockedByLegalHold, expectedStatus: null,
				"hold raised mid-run", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (held != ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.BlockedByLegalHold)
		{
			throw new TestFixtureAssertionException(
				"A legal hold raised while an executor owns the request MUST land, and must leave the "
				+ $"status BlockedByLegalHold. This store returned {held} and left the status "
				+ $"{status?.Status}. A dropped hold lets the run complete over records the controller "
				+ "asserted a legal basis to retain, which is the one outcome this subsystem may never "
				+ "produce.");
		}
	}

	/// <summary>
	/// Verifies that an executor completing after a mid-run legal hold is told the request LEFT THE RUN,
	/// rather than that a successor took it over.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the outcome.</returns>
	/// <remarks>
	/// <para>
	/// <b>The two refusals oblige different things, which is why one value cannot serve both.</b> Both are
	/// stood down from silently, so neither is an anomaly to report — but <c>ClaimLost</c> promises a
	/// successor that will finish the request, and after a hold there is none. A store answering
	/// <c>ClaimLost</c> here tells an operator the erasure is in hand when it is parked until a human
	/// releases the hold, which converts a visible stall into an invisible one. A store that instead
	/// THROWS makes a lawful sequence look like a defect, so a client correct against one store alarms
	/// while the same client against another stands down.
	/// </para>
	/// <para>
	/// <b>The hold must be written with a NULL claim identity, and that is what reaches the state at
	/// all.</b> A hold is admitted regardless of custody by design and releases both custody columns as it
	/// writes, so the executor then finds neither a legal status nor its own claim. Presenting the
	/// executor's identity on the hold would leave custody intact and the completion would simply be
	/// refused on status, which is a different outcome and a different question.
	/// </para>
	/// <para>
	/// <b>Why a store cannot answer this from the claim alone.</b> Distinguishing the two requires reading
	/// the request's STATUS in the same breath as its claim. A store whose refusal diagnostic selects only
	/// existence and custody has no information to produce this outcome from, and will report the handover
	/// value by construction.
	/// </para>
	/// </remarks>
	public virtual async Task RecordCompletionAsync_AfterAMidRunLegalHold_ShouldReportTheRequestLeftTheRun()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var claimIdentity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// NULL identity, deliberately: this is what placing a hold actually does, and it is the only way
		// to reach a request that is simultaneously out of the run and owned by nobody.
		var held = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.BlockedByLegalHold, expectedStatus: null,
				"hold raised mid-run", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		if (held != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"This arm's own precondition failed: the mid-run hold returned {held} rather than Applied, "
				+ "so the state under test was never constructed and the assertion below would pass or fail "
				+ "for an unrelated reason.");
		}

		var completion = await store.RecordCompletionAsync(
				request.RequestId, 1, 1, Guid.NewGuid(), claimIdentity, CancellationToken.None)
			.ConfigureAwait(false);

		if (completion != ErasureWriteOutcome.NoLongerInRun)
		{
			throw new TestFixtureAssertionException(
				"A completion presented after a mid-run legal hold MUST be answered NoLongerInRun. This "
				+ $"store answered {completion}. ClaimLost is wrong because no successor holds the request "
				+ "and none will complete it, so a caller standing down waits for an instance that does "
				+ "not exist; an exception is wrong because the sequence is lawful and a caller would "
				+ "report this framework as defective for honouring a legal hold. Distinguishing the two "
				+ "requires the refusal diagnostic to read the request's STATUS as well as its claim.");
		}
	}

	/// <summary>
	/// Verifies that a request finished as <c>CompletedExceptConcurrentWrites</c> is never re-offered, in
	/// ONE step, with no relabelling in between.
	/// </summary>
	/// <remarks>
	/// <para>
	/// WHY THIS IS NOT A DUPLICATE of
	/// <see cref="UpdateStatusAsync_ReOfferingACertifiedRequest_ShouldBeRefused" />, stated as two
	/// MEASURED mutants rather than as reasoning, because the first mutant anyone reaches for does not
	/// discriminate and would suggest this arm is redundant:
	/// </para>
	/// <para>
	/// DELETE the history guard outright and BOTH arms go red — so that mutant proves this arm is alive
	/// and proves nothing about whether it is needed. The mutant that separates them keys terminality on
	/// CERTIFICATE EXISTENCE instead of on the completion instant: the certified arm then still PASSES,
	/// because that route really does leave a certificate, while this arm FAILS. A request finished as
	/// <c>CompletedExceptConcurrentWrites</c> is finished through this very member and no certificate is
	/// written, so a provider keying on evidence-exists re-executes it. This arm is the only safety arm
	/// in the kit that catches that, and the liveness twin
	/// <see cref="UpdateStatusAsync_ReOfferingAPartiallyCompletedRequest_ShouldSucceed" /> catches the
	/// same mutant from the other direction.
	/// </para>
	/// <para>
	/// The routes also differ in length, which is what makes the above possible. The certified arm needs
	/// TWO steps — it relabels <c>Completed</c> to <c>Failed</c> first — because <c>Completed</c> sits in
	/// the forbidden-prior set for <c>Scheduled</c>, so the status partition refuses the direct write and
	/// the history term is never reached. This arm is a SINGLE step.
	/// </para>
	/// <para>
	/// <c>CompletedExceptConcurrentWrites</c> is different, and deliberately so. It is NOT in that
	/// forbidden-prior set, because excluding it is what lets a legal hold land on a request in this state
	/// — withholding an erasure is recoverable, destroying held records is not. So the partition ADMITS
	/// this write, and the only thing standing between a finished erasure and a second execution is the
	/// history guard reading the completion instant. A provider that drops that one term still passes
	/// every other arm in this kit.
	/// </para>
	/// <para>
	/// The instant is set by the write itself: all three shipped providers stamp the completion instant
	/// when the status becomes <c>CompletedExceptConcurrentWrites</c>, and leave it alone when it is
	/// already set. That is what makes this cell reachable in a single step at all, and the arm asserts
	/// the premise explicitly rather than assuming it.
	/// </para>
	/// <para>
	/// FIXTURE-STATE NOTE. The row this arm asserts against EXISTS and carries a completion instant. An
	/// arm using a fresh request id would only ever produce the not-found path, where a provider with the
	/// guard and a provider without it return the same answer.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ReOfferingARequestFinishedExceptConcurrentWrites_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// The write that FINISHES the request and stamps the completion instant in the same statement.
		var finished = await store.UpdateStatusAsync(
				request.RequestId,
				ErasureRequestStatus.CompletedExceptConcurrentWrites,
				expectedStatus: null,
				"finished; some rows were being written concurrently",
				identity,
				CancellationToken.None)
			.ConfigureAwait(false);

		if (finished != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"This arm's PREMISE failed rather than its assertion: the request could not be driven to "
				+ $"CompletedExceptConcurrentWrites, because UpdateStatusAsync answered {finished}. "
				+ "Nothing has been tested, and the refusal below has NOT been shown.");
		}

		var finishedStatus = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (finishedStatus?.CompletedAt is null)
		{
			throw new TestFixtureAssertionException(
				"This arm's PREMISE failed rather than its assertion: writing "
				+ "CompletedExceptConcurrentWrites left no completion instant, so the state this arm "
				+ "exists to test was never constructed and the refusal below would prove nothing. A "
				+ "provider that finishes a request without recording WHEN has lost the only monotone "
				+ "fact the history guard can read — the status field is not monotone and cannot carry "
				+ "terminality on its own.");
		}

		// ONE step, no relabel. The partition admits this write; only the history guard refuses it.
		var reoffered = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, expectedStatus: null,
				"retry", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (reoffered == ErasureWriteOutcome.Applied || status?.Status == ErasureRequestStatus.Scheduled)
		{
			throw new TestFixtureAssertionException(
				"A request finished as CompletedExceptConcurrentWrites must never be re-offered for "
				+ $"execution. This store returned {reoffered} and left the status {status?.Status}. "
				+ "CompletedExceptConcurrentWrites is deliberately absent from the forbidden-prior set "
				+ "for Scheduled so a legal hold can still land on it, which means the status partition "
				+ "ADMITS this write and the refusal rests entirely on the completion instant. A provider "
				+ "omitting the history term passes every other arm in this kit and re-executes a "
				+ "finished erasure here, signing a second certificate over one erasure.");
		}
	}

	/// <summary>
	/// Verifies that a CANCELLED request cannot be moved to
	/// <see cref="ErasureRequestStatus.AwaitingKeyDestruction" />.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>AwaitingKeyDestruction</c> is the completion pass's DISCOVERY predicate, so writing it does not
	/// record an outcome -- it enrolls the request in a pass that asks the key-management provider to
	/// confirm that keys are irrecoverable, and that completes and CERTIFIES the request. Writing it over
	/// a cancelled request therefore feeds a cancelled erasure into the destruction pipeline and can
	/// produce a signed certificate for an erasure the consumer called off.
	/// </para>
	/// <para>
	/// The status's own documentation already says this cannot happen -- a request awaiting key
	/// destruction is not cancellable -- and nothing enforced the converse: that a cancelled request
	/// cannot come to be awaiting key destruction.
	/// </para>
	/// <para>
	/// Its liveness twin is
	/// <see cref="UpdateStatusAsync_AwaitingKeyDestructionFromTheClaimedWindow_ShouldSucceed" />. Both
	/// legitimate writers sit in the permitted source set: the execution path records this status from
	/// the claimed window, and the completion pass REWRITES it with a fresh detail message when it
	/// cannot yet complete -- so a store that permitted only <c>InProgress</c> would break that second
	/// writer, which is why the permitted set includes the target itself.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ResetToAwaitingKeyDestructionOfACancelledRequest_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None)
			.ConfigureAwait(false);

		var cancelled = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.Cancelled, expectedStatus: null, "called off", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		// Asserted rather than assumed: a store that refused the cancellation would leave the request
		// Scheduled, where this transition is also refused, and the arm would pass while never reaching
		// the cancelled state it exists to test.
		if (cancelled != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"Cancelling a Scheduled request must succeed; the store refused it, so this arm never "
				+ "reached the cancelled state it exists to test.");
		}

		var enrolled = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.AwaitingKeyDestruction, expectedStatus: null, "awaiting provider", claimIdentity: null,
			CancellationToken.None).ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (enrolled == ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.Cancelled)
		{
			throw new TestFixtureAssertionException(
				"Moving a CANCELLED request to AwaitingKeyDestruction must be refused and must leave the "
				+ $"status Cancelled. This store returned {enrolled} and left the status {status?.Status}. "
				+ "AwaitingKeyDestruction is the completion pass's discovery predicate, so the cancelled "
				+ "request would be enrolled in key destruction and could be certified as erased.");
		}
	}

	/// <summary>
	/// Verifies that a claimed request CAN be recorded as awaiting key destruction, and that the record
	/// can be rewritten while it waits.
	/// </summary>
	/// <remarks>
	/// The LIVENESS twin of
	/// <see cref="UpdateStatusAsync_ResetToAwaitingKeyDestructionOfACancelledRequest_ShouldBeRefused" />.
	/// A store that refused every write of this status would satisfy the safety arm and strand every
	/// executed erasure whose keys the provider has only scheduled -- it could never be recorded as
	/// waiting, never discovered by the completion pass, and never completed. The second write in this
	/// arm is the completion pass's own rewrite, which a "from InProgress only" rule would refuse.
	/// </remarks>
	public virtual async Task UpdateStatusAsync_AwaitingKeyDestructionFromTheClaimedWindow_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var recorded = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.AwaitingKeyDestruction, expectedStatus: null, "awaiting provider", identity,
			CancellationToken.None).ConfigureAwait(false);

		if (recorded != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"A claimed request must be recordable as awaiting key destruction; this store refused it, "
				+ "so an executed erasure whose keys are only scheduled can never be completed.");
		}

		// The completion pass rewrites the detail while the provider still holds the keys.
		var rewritten = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.AwaitingKeyDestruction, expectedStatus: null, "still awaiting provider", claimIdentity: null,
			CancellationToken.None).ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (rewritten != ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.AwaitingKeyDestruction)
		{
			throw new TestFixtureAssertionException(
				"A request already awaiting key destruction must accept a rewritten detail while it "
				+ $"waits. This store returned {rewritten} and left the status {status?.Status}, so the "
				+ "completion pass cannot report why a request is still waiting.");
		}
	}

	/// <summary>
	/// Verifies that a FAILED request can still be put back to
	/// <see cref="ErasureRequestStatus.Scheduled" /> for another attempt.
	/// </summary>
	/// <remarks>
	/// The LIVENESS twin of <see cref="UpdateStatusAsync_ResetToScheduledOfAClaimedRequest_ShouldBeRefused" />.
	/// Retrying a transient failure is the one legitimate reason to write <c>Scheduled</c> after
	/// creation, and it is how a request that failed on a store outage or a provider timeout is ever
	/// attempted again. A store that refuses every reset satisfies the safety arm completely while
	/// making every transient failure permanent, and nothing else in this kit would notice.
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ResetToScheduledOfAFailedRequest_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);
		// ASSERTED, NOT ASSUMED. This is the arm's precondition: if the store refuses it the request is
		// still claimed rather than Failed, and the reset below is then a reset of the wrong state, which
		// a provider could pass for a reason this arm is not about.
		if (await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.Failed, expectedStatus: null, "transient", identity, CancellationToken.None)
				.ConfigureAwait(false) != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"A terminal write by the claim holder must be applied; without it this arm never reaches "
				+ "the failed state whose reset it exists to test.");
		}

		var reset = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.Scheduled, expectedStatus: null, "retry 1/3", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (reset != ErasureWriteOutcome.Applied || status?.Status != ErasureRequestStatus.Scheduled)
		{
			throw new TestFixtureAssertionException(
				"A FAILED request must be resettable to Scheduled so it can be retried. This store "
				+ $"returned {reset} and left the status {status?.Status}, so a request that failed on a "
				+ "transient fault can never be attempted again.");
		}
	}

	/// <summary>
	/// Verifies that the claim guard refuses ONLY the claim: recording a terminal outcome on a request
	/// that is already InProgress still succeeds.
	/// </summary>
	/// <remarks>
	/// This is the LIVENESS half of the arm above. A store that refused every update would satisfy the
	/// refusal assertion while being unable to record any outcome at all, leaving every request stuck in
	/// InProgress with no way to report what happened to it.
	/// </remarks>
	public virtual async Task UpdateStatusAsync_TerminalTransitionAfterClaim_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var recorded = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.Failed, expectedStatus: null, "erasure failed", identity, CancellationToken.None)
			.ConfigureAwait(false);

		if (recorded != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"A terminal transition from InProgress must succeed; the claim guard is over-refusing "
				+ "and no outcome can be recorded.");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
			.ConfigureAwait(false);

		if (status?.Status != ErasureRequestStatus.Failed)
		{
			throw new TestFixtureAssertionException(
				$"Status should be Failed after the terminal transition. Actual: {status?.Status}");
		}
	}

	/// <summary>
	/// Verifies that a request recorded as awaiting key destruction round-trips, is found by a status-filtered
	/// listing, is NOT offered for execution again, and cannot be
	/// cancelled.
	/// </summary>
	/// <remarks>
	/// A store that dropped the status, mapped it to another value, returned it from the scheduled-execution query,
	/// or let it be cancelled would each break the erasure lifecycle differently: the request would be lost, be
	/// executed a second time against keys already scheduled for destruction, or be marked cancelled beside a key
	/// that is being destroyed anyway.
	/// </remarks>
	public virtual async Task AwaitingKeyDestruction_ShouldBeListable_NotRescheduled_AndNotCancellable()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		// Due now, so the scheduled-execution query WOULD return it if it only looked at the time.
		await store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None)
			.ConfigureAwait(false);
		var identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var recorded = await store.UpdateStatusAsync(
			request.RequestId, ErasureRequestStatus.AwaitingKeyDestruction, expectedStatus: null, "awaiting provider", identity, CancellationToken.None)
			.ConfigureAwait(false);
		if (recorded != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException("The transition to AwaitingKeyDestruction must succeed.");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);
		if (status?.Status != ErasureRequestStatus.AwaitingKeyDestruction)
		{
			throw new TestFixtureAssertionException(
				$"Status should round-trip as AwaitingKeyDestruction. Actual: {status?.Status}");
		}

		var queryStore = (IErasureQueryStore?)store.GetService(typeof(IErasureQueryStore))
			?? throw new TestFixtureAssertionException("The store must expose IErasureQueryStore.");

		var listed = await queryStore.ListRequestsAsync(
			ErasureRequestStatus.AwaitingKeyDestruction, null, null, null, 1, 100, CancellationToken.None)
			.ConfigureAwait(false);
		if (!listed.Any(r => r.RequestId == request.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Ordinary tenant-scoped listing must preserve the recorded awaiting status.");
		}

		var scheduled = await queryStore.GetScheduledRequestsAsync(100, CancellationToken.None).ConfigureAwait(false);
		if (scheduled.Any(r => r.RequestId == request.RequestId))
		{
			throw new TestFixtureAssertionException(
				"A request awaiting key destruction must not be returned for execution.");
		}

		var cancelled = await store.RecordCancellationAsync(
			request.RequestId, "operator", "operator", CancellationToken.None).ConfigureAwait(false);
		if (cancelled)
		{
			throw new TestFixtureAssertionException(
				"A request awaiting key destruction must not be cancellable: its keys are already being destroyed.");
		}
	}

	/// <summary>
	/// Verifies that estate-wide background discovery returns EVERY row of its own status, under every
	/// owner, while the caller holds no ambient tenant scope -- and that its page boundary is stable when
	/// requested times tie.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This one arm binds BOTH background discovery members</b>, by being parameterised over the member
	/// and run twice. The members are not one operation with a different constant -- each is a named
	/// discovery predicate owned by one background worker -- but what drifts between two hand-copied
	/// discovery statements is the paging, the ordering and the tenancy rather than the predicate. So the
	/// test is parameterised where the interface is not.
	/// </para>
	/// <para>
	/// <b>THE AMBIENT TERM IS WHAT THIS ARM EXISTS FOR, and its failure mode is the worst kind.</b> The
	/// nearest sibling statements in each provider DO apply an ambient-tenant match; these members must
	/// NOT. A provider author who copies the sibling gets the term, and under multi-tenancy the ambient
	/// scope then either throws or resolves to a tenant matching nothing -- so discovery returns an EMPTY
	/// SET, the background work is silently never done, and nothing anywhere reports it. An in-memory
	/// reference store cannot catch this, because its ambient match short-circuits to true under single
	/// tenancy, which is how most callers exercise it. Hence: two owners, and both rows asserted present
	/// under NO scope.
	/// </para>
	/// <para>
	/// <b>THE FIXTURE REACHES EACH STATUS THROUGH THE REAL TRANSITIONS.</b> Writing the status directly
	/// would succeed against a store whose conditional write is broken, so the fixture claims the request
	/// first and is therefore blind to nothing. The requested times are seeded EQUAL across the rows on
	/// purpose: without a tie, a dropped unique tie-breaker in the ORDER BY leaves the page boundary
	/// stable by accident and the paging half of this arm passes vacuously.
	/// </para>
	/// <para>
	/// <b>Mutants, RUN rather than recorded -- and two of the three first written here were FALSE.</b>
	/// RED: an ambient-tenant term added to either member, in both the unguarded form and the form the
	/// nearest sibling writes (which is why this arm requires tenancy -- under optional tenancy the
	/// sibling's guarded form compiles to nothing and the arm stayed GREEN on both SQL providers).
	/// RED: pointing either member at the other member's status.
	/// <b>NOT detected, stated rather than implied:</b> dropping the unique tie-breaker from the ORDER BY
	/// left this arm GREEN on real PostgreSQL and real SQL Server. A non-unique ordering PERMITS an
	/// unstable page boundary without requiring one, so no assertion can reliably redden on it. The
	/// paging assertions below are kept because they do catch a broken OFFSET or LIMIT, but they are NOT
	/// evidence that the tie-breaker is present -- reading the ORDER BY is.
	/// </para>
	/// </remarks>
	public virtual async Task BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped()
	{
		// Deliberately NOT CreateStoreForArmAsync: this arm needs tenancy REQUIRED, because the realistic
		// form of the defect it detects is inert under optional tenancy. ResetDataAsync is still called so
		// a deriver's cleanup runs for this arm as it does for every other.
		_ = await CreateStoreForArmAsync().ConfigureAwait(false);
		var store = CreateTenantRequiringStore();

		if (store is null)
		{
			SkipArm(
				nameof(BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped),
				capability: null,
				"the suite does not override CreateTenantRequiringStore, so this arm cannot run with tenancy "
				+ "required -- and under optional tenancy the ambient-tenant term it exists to detect "
				+ "compiles to nothing, so the arm could not fail. Estate-wide background discovery across "
				+ "owners is UNVERIFIED for this store.");
			return;
		}

		using (var probeScope = BeginOwnerScope(FirstOwner))
		{
			if (probeScope is null)
			{
				SkipArm(
					nameof(BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped),
					capability: null,
					"the suite does not override BeginOwnerScope, so this store resolves no named tenant and "
					+ "two rows under two owners cannot be created. Estate-wide background discovery across "
					+ "owners is UNVERIFIED for this store, and the ambient-term defect it detects would not "
					+ "be visible under a single tenant.");
				return;
			}
		}

		RecordArmExecuted(nameof(BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped));

		var queryStore = (IErasureBackgroundQueryStore?)store.GetService(typeof(IErasureBackgroundQueryStore))
			?? throw new TestFixtureAssertionException(
				"The store must expose IErasureBackgroundQueryStore. Background workers run under no tenant "
				+ "scope, and ordinary tenant-scoped listing cannot substitute for estate-wide discovery.");

		await AssertBackgroundDiscoveryAsync(
			store,
			queryStore.GetAwaitingKeyDestructionRequestsAsync,
			ErasureRequestStatus.AwaitingKeyDestruction,
			ErasureRequestStatus.BlockedByLegalHold,
			nameof(IErasureBackgroundQueryStore.GetAwaitingKeyDestructionRequestsAsync)).ConfigureAwait(false);

		await AssertBackgroundDiscoveryAsync(
			store,
			queryStore.GetHoldDeferredRequestsAsync,
			ErasureRequestStatus.BlockedByLegalHold,
			ErasureRequestStatus.AwaitingKeyDestruction,
			nameof(IErasureBackgroundQueryStore.GetHoldDeferredRequestsAsync)).ConfigureAwait(false);
	}

	/// <summary>
	/// The body both background discovery members are asserted with.
	/// </summary>
	/// <param name="store">The store under test.</param>
	/// <param name="discover">The member being bound, as a page reader.</param>
	/// <param name="discovered">The status this member must return.</param>
	/// <param name="excluded">A status it must NOT return, used as the cross-status control.</param>
	/// <param name="memberName">The member's name, for the failure messages.</param>
	private async Task AssertBackgroundDiscoveryAsync(
		IErasureStore store,
		Func<int, int, CancellationToken, Task<IReadOnlyList<ErasureStatus>>> discover,
		ErasureRequestStatus discovered,
		ErasureRequestStatus excluded,
		string memberName)
	{
		// EQUAL on purpose: a tie is what makes the unique tie-breaker in the ORDER BY load-bearing, so
		// dropping it reddens the page-boundary assertions below instead of passing by accident.
		var requestedAt = DateTimeOffset.UtcNow.AddMinutes(-30);

		var owners = new[] { FirstOwner, SecondOwner };
		var ids = new Guid[owners.Length];
		var recordedOwners = new string[owners.Length];

		for (var i = 0; i < owners.Length; i++)
		{
			using var scope = BeginOwnerScope(owners[i])
				?? throw new TestFixtureAssertionException(
					"BeginOwnerScope returned a scope for one tenant and null for another. It must either "
					+ "support every tenant it is asked for or none, or the arms cannot tell an unsupported "
					+ "suite from a partially wired one.");

			var request = CreateErasureRequest() with { RequestedAt = requestedAt };
			await store.SaveRequestAsync(request, requestedAt, CancellationToken.None).ConfigureAwait(false);
			await MoveToAsync(store, request.RequestId, discovered).ConfigureAwait(false);

			ids[i] = request.RequestId;
			recordedOwners[i] = await RecordedOwnerAsync(store, request.RequestId).ConfigureAwait(false);
		}

		// The fixture's own precondition, asserted rather than assumed. With both owners equal this arm
		// would measure one tenant twice and the ambient-term defect would be invisible to it.
		if (string.Equals(recordedOwners[0], recordedOwners[1], StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"Two saves made under two different owner scopes both recorded '{recordedOwners[0]}'. Until "
				+ "they differ this arm cannot detect an ambient-tenant term in " + memberName + ", which is "
				+ "the defect it exists to catch.");
		}

		// A row in the OTHER background status, so the arm fails against a member that ignores its own
		// predicate or is pointed at the sibling's status.
		Guid excludedId;
		using (var scope = BeginOwnerScope(FirstOwner))
		{
			_ = scope;
			var other = CreateErasureRequest() with { RequestedAt = requestedAt };
			await store.SaveRequestAsync(other, requestedAt, CancellationToken.None).ConfigureAwait(false);
			await MoveToAsync(store, other.RequestId, excluded).ConfigureAwait(false);
			excludedId = other.RequestId;
		}

		// EVERY read below happens with NO ambient scope established, which is how a background worker
		// actually calls these members.
		var all = await discover(1, 100, CancellationToken.None).ConfigureAwait(false);

		for (var i = 0; i < ids.Length; i++)
		{
			if (!all.Any(row => row.RequestId == ids[i]))
			{
				throw new TestFixtureAssertionException(
					$"{memberName} did not return the request owned by '{recordedOwners[i]}' while the caller "
					+ "held no ambient tenant scope. This member is estate-wide and must carry no "
					+ "ambient-tenant term: with one, discovery returns an empty set under multi-tenancy and "
					+ "the background work is silently never done.");
			}
		}

		if (all.Any(row => row.RequestId == excludedId))
		{
			throw new TestFixtureAssertionException(
				$"{memberName} returned a request in {excluded}, which is not its predicate. Each background "
				+ "member discovers for one worker; returning another status hands that worker rows it has no "
				+ "business acting on.");
		}

		// PAGE BOUNDARY, with the requested times tied. Two single-row pages must together cover both
		// owners' rows exactly once. A non-unique ORDER BY can repeat one row and omit the other while
		// each page looks perfectly well formed on its own.
		var firstPage = await discover(1, 1, CancellationToken.None).ConfigureAwait(false);
		var secondPage = await discover(2, 1, CancellationToken.None).ConfigureAwait(false);

		if (firstPage.Count != 1 || secondPage.Count != 1)
		{
			throw new TestFixtureAssertionException(
				$"{memberName} must return exactly one row per page when asked for a page size of one and at "
				+ $"least two rows match. Page 1 returned {firstPage.Count} and page 2 returned "
				+ $"{secondPage.Count}.");
		}

		if (firstPage[0].RequestId == secondPage[0].RequestId)
		{
			throw new TestFixtureAssertionException(
				$"{memberName} returned the SAME request on page 1 and page 2 while three rows had identical "
				+ "requested times. The ORDER BY needs a unique tie-breaker; without one a tie makes the page "
				+ "boundary arbitrary, so a row is served twice and another is never served at all -- and "
				+ "every individual page still looks well formed.");
		}
	}

	/// <summary>
	/// Takes execution custody of a freshly scheduled request and returns the identity the store minted.
	/// </summary>
	/// <remarks>
	/// <para>
	/// CUSTODY HAS EXACTLY ONE DOOR. <see cref="IErasureStore.ClaimForExecutionAsync" /> is the only
	/// member that mints the identity a fenced write presents, so an arm needing a request in the
	/// claimed state claims it here. Writing that status through the general status member is refused
	/// outright, because a second door would advance a request into the claimed state for a caller
	/// holding no identity, and every fenced write it then made would compare against nothing.
	/// </para>
	/// <para>
	/// The identity is RETURNED rather than discarded because every later write that advances the
	/// attestation must present it. An arm that dropped it would be refused at its next write, and the
	/// failure would read as a broken provider rather than a fixture that lost its claim.
	/// </para>
	/// <para>
	/// The grant is asserted rather than assumed: a store that refuses every claim would otherwise
	/// reach the arm's real assertion with the request still scheduled, where most transitions
	/// legitimately behave differently, and the arm would pass while measuring nothing.
	/// </para>
	/// </remarks>
	private static async Task<string> ClaimForArmAsync(IErasureStore store, Guid requestId)
	{
		var claim = await store.ClaimForExecutionAsync(
			requestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (claim.Outcome != ErasureClaimOutcome.Granted)
		{
			throw new TestFixtureAssertionException(
				$"The first claim of a Scheduled request must be granted; the store answered {claim.Outcome}. "
				+ "Without the claim the fixture cannot reach the claimed state the way production does.");
		}

		if (string.IsNullOrEmpty(claim.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				"A granted claim must carry the identity it minted. This store granted custody and "
				+ "returned no identity, so no later write could ever present one and the fence would "
				+ "refuse every attestation the holder makes.");
		}

		return claim.ClaimIdentity;
	}

	/// <summary>
	/// Moves a freshly saved request into a background-discoverable status through the real transitions.
	/// </summary>
	/// <remarks>
	/// Custody is taken first rather than the status written directly. A direct write succeeds even
	/// against a store whose conditional write is broken -- so a fixture that took the shortcut would be
	/// blind to a provider that refuses the transition in production, and would still be green. It is
	/// also no longer expressible: the claimed status may only be written by the claim member.
	/// </remarks>
	private static async Task MoveToAsync(IErasureStore store, Guid requestId, ErasureRequestStatus status)
	{
		var identity = await ClaimForArmAsync(store, requestId).ConfigureAwait(false);

		if (ErasureWriteOutcome.Applied != await store.UpdateStatusAsync(requestId, status, expectedStatus: null, "conformance", identity, CancellationToken.None)
			.ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				$"Recording {status} on request {requestId} from the claimed window must succeed. That is the "
				+ "only path production reaches it by.");
		}
	}

	#endregion

	#region Completion Tests

	/// <summary>
	/// REFUSE A COMPLETION PRESENTING A SUPERSEDED CLAIM, and apply the current holder's.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the fence itself, and it is the arm a provider is most likely to pass by accident. A
	/// store that ignores the identity entirely satisfies every other arm in this region: the happy path
	/// still completes, the claim is still exclusive, and the status still moves. Only a SECOND claim
	/// existing makes the two implementations diverge, and then the divergence is a signed full-coverage
	/// certificate sitting beside a partial status -- the artifact a regulated consumer hands an auditor.
	/// </para>
	/// <para>
	/// BOTH HALVES ARE ASSERTED. A store that refused EVERY completion would pass the refusal and leave
	/// every erasure permanently unattested, so the current holder's completion must also apply.
	/// </para>
	/// <para>
	/// The fixture state that discriminates is a claim duration of ZERO, which the contract admits for
	/// exactly this purpose: it yields a claim that has already lapsed, so the request is re-claimable
	/// without waiting. A fresh request per arm only ever produces "nothing is claimed", and in that
	/// state the fenced and unfenced implementations agree.
	/// </para>
	/// </remarks>
	public virtual async Task RecordCompletionAsync_PresentingASupersededClaim_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var superseded = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None)
			.ConfigureAwait(false);

		if (superseded.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(superseded.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				$"The first claim must be granted with an identity; the store answered {superseded.Outcome}. "
				+ "A zero claim duration is legal and yields an already-lapsed claim.");
		}

		var holder = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (holder.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(holder.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				"A request whose claim has LAPSED must be re-claimable; the store answered "
				+ $"{holder.Outcome}. Without this the arm never reaches the superseded state it tests.");
		}

		if (string.Equals(superseded.ClaimIdentity, holder.ClaimIdentity, StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A re-claim must mint a FRESH identity. This store reused the first one, which leaves the "
				+ "fence structurally present and semantically inert: a superseded writer still compares equal.");
		}

		var refused = await store.RecordCompletionAsync(
				request.RequestId, keysDeleted: 1, recordsAffected: 1, Guid.NewGuid(),
				superseded.ClaimIdentity!, CancellationToken.None)
			.ConfigureAwait(false);

		if (refused == ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"A completion presenting a SUPERSEDED claim must not be applied. This store applied it, so "
				+ "two executors can each sign a certificate over coverage neither established.");
		}

		var applied = await store.RecordCompletionAsync(
				request.RequestId, keysDeleted: 7, recordsAffected: 70, Guid.NewGuid(),
				holder.ClaimIdentity!, CancellationToken.None)
			.ConfigureAwait(false);

		if (applied != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"The CURRENT holder's completion must be applied; the store answered {applied}. A store "
				+ "that refuses every completion passes the refusal above and attests nothing, ever.");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status?.Status != ErasureRequestStatus.Completed || status.KeysDeleted != 7)
		{
			throw new TestFixtureAssertionException(
				"After the holder's completion the request must be Completed and carry the HOLDER'S counts. "
				+ $"Actual status {status?.Status}, keysDeleted {status?.KeysDeleted} (expected 7). A store "
				+ "recording the superseded writer's counts has applied the write it reported as refused.");
		}
	}

	/// <summary>
	/// APPLY A COMPLETION FROM A HOLDER WHOSE LEASE ELAPSED BUT WHOM NOBODY SUPERSEDED.
	/// </summary>
	/// <remarks>
	/// A LAPSE DOES NOT REVOKE; only a re-claim does. This is the arm that stops a provider from
	/// implementing the fence as an expiry check, which is the obvious reading and the dangerous one: an
	/// executor that had already destroyed a subject's keys would be refused its own completion, leaving
	/// the erasure performed and no certificate able to attest it. The keys cannot come back, so the
	/// request becomes permanently uncertifiable.
	/// </remarks>
	public virtual async Task RecordCompletionAsync_FromALapsedButUnsupersededHolder_ShouldSucceed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var claim = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None)
			.ConfigureAwait(false);

		if (claim.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(claim.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				$"The claim must be granted with an identity; the store answered {claim.Outcome}.");
		}

		var applied = await store.RecordCompletionAsync(
				request.RequestId, keysDeleted: 3, recordsAffected: 30, Guid.NewGuid(),
				claim.ClaimIdentity!, CancellationToken.None)
			.ConfigureAwait(false);

		if (applied != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"A holder whose lease elapsed, but whom nobody superseded, must still be able to complete. "
				+ $"The store answered {applied}, so it is comparing the EXPIRY rather than the IDENTITY -- "
				+ "which refuses an executor that has already destroyed the subject's keys.");
		}
	}

	/// <summary>
	/// ADMIT A LEGAL HOLD REGARDLESS OF CUSTODY, and release custody when it lands.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A hold is a superior authority and the one write that is deliberately OUTSIDE the fence. Refusing
	/// it would drop it silently and let the run complete over data the controller has asserted a legal
	/// basis to retain. The asymmetry is this subsystem's own: withholding an erasure is recoverable by
	/// releasing the hold, and destroying held records is not.
	/// </para>
	/// <para>
	/// The worst a stale actor can do through this door is DENY an erasure another instance owns, which
	/// is visible in the status and reversible.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_ALegalHoldUnderALiveClaim_ShouldBeAdmitted()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var claim = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (claim.Outcome != ErasureClaimOutcome.Granted)
		{
			throw new TestFixtureAssertionException(
				$"The claim must be granted; the store answered {claim.Outcome}. Without a LIVE claim this "
				+ "arm does not reach the state it exists to test.");
		}

		// NO identity is presented, which is the stricter argument everywhere else: it asserts that
		// nobody holds the request. Here it must be admitted anyway.
		var held = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.BlockedByLegalHold, expectedStatus: null,
				"Legal hold active", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		if (held != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"A legal hold must be admitted regardless of custody; the store answered {held}. A fence "
				+ "here drops the hold silently and the run completes over retained data.");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status?.Status != ErasureRequestStatus.BlockedByLegalHold)
		{
			throw new TestFixtureAssertionException(
				$"The request must be blocked after the hold write. Actual: {status?.Status}.");
		}

		// Custody is released by the write, so the request is claimable again once the hold is lifted.
		// Without this the hold would strand the request for a whole claim duration.
		var afterHold = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.BlockedByLegalHold, TimeSpan.FromMinutes(5),
				CancellationToken.None)
			.ConfigureAwait(false);

		if (afterHold.Outcome == ErasureClaimOutcome.AlreadyClaimed)
		{
			throw new TestFixtureAssertionException(
				"The hold write must RELEASE custody. This store still reports the request as claimed, so "
				+ "the executor's lease outlives a hold it did not write and nothing can act until it lapses.");
		}
	}

	/// <summary>
	/// Verifies that RecordCompletionAsync marks request as completed.
	/// </summary>
	public virtual async Task RecordCompletionAsync_ShouldMarkCompleted()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DueForExecution;
		var certificateId = Guid.NewGuid();

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		// A completion is a FENCED write: the run takes custody first and presents the identity the store
		// granted it. Nothing else can obtain one, which is what makes the fence a property of the design
		// rather than a convention every provider has to remember.
		var claim = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (claim.Outcome != ErasureClaimOutcome.Granted)
		{
			throw new TestFixtureAssertionException(
				"ClaimForExecutionAsync must grant a freshly scheduled request; it answered "
				+ claim.Outcome);
		}

		await store.RecordCompletionAsync(
			request.RequestId,
			keysDeleted: 10,
			recordsAffected: 500,
			certificateId,
			claim.ClaimIdentity!,
			CancellationToken.None).ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null)
		{
			throw new TestFixtureAssertionException(
				"Request should be found after completion");
		}

		if (status.Status != ErasureRequestStatus.Completed)
		{
			throw new TestFixtureAssertionException(
				$"Status should be Completed after RecordCompletionAsync. Actual: {status.Status}");
		}

		if (status.KeysDeleted != 10)
		{
			throw new TestFixtureAssertionException(
				$"KeysDeleted should be 10. Actual: {status.KeysDeleted}");
		}

		if (status.RecordsAffected != 500)
		{
			throw new TestFixtureAssertionException(
				$"RecordsAffected should be 500. Actual: {status.RecordsAffected}");
		}

		if (status.CertificateId != certificateId)
		{
			throw new TestFixtureAssertionException(
				$"CertificateId mismatch. Expected: {certificateId}, Actual: {status.CertificateId}");
		}

		if (status.CompletedAt is null)
		{
			throw new TestFixtureAssertionException(
				"CompletedAt should be set after RecordCompletionAsync");
		}
	}

	/// <summary>
	/// Verifies that a destroyed key handle recorded against a request survives, appends, and is idempotent.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Why a store must carry this.</b> Asking a key store to destroy a key it has ALREADY destroyed
	/// reports the key as absent — the same answer it gives for a key that never existed. So an erasure that
	/// destroyed some keys and then failed part-way through the rest attested those keys on its first pass
	/// and, on the retry, attested nothing for them: the subject's data destroyed and their erasure
	/// permanently uncertifiable. These rows are what let a retry attest the coverage its own earlier pass
	/// achieved, so a store that loses them cannot complete an interrupted erasure.
	/// </para>
	/// <para>
	/// Append-only and idempotent are both load-bearing. A pass that TRUNCATED the set would erase the
	/// evidence of every earlier pass — the same defect by another route — and re-recording a handle happens
	/// on any retry.
	/// </para>
	/// </remarks>
	public virtual async Task RecordKeyDestroyedAsync_ShouldAppendIdempotentlyAndSurvive()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		// Every write below presents the claim, because each is refused without the one the request carries.
		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// Guard: a request that has destroyed nothing reports an empty set rather than null, or the
		// assertions below could pass over a store that never returns anything.
		var before = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (before is null || before.DestroyedKeyHandles.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"A request that has destroyed no keys must report an empty destroyed-handle set, but reported "
				+ (before is null ? "no request at all." : $"{before.DestroyedKeyHandles.Count} handle(s)."));
		}

		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key-a", "gen-a", claim, CancellationToken.None)
			.ConfigureAwait(false);
		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key-b", "gen-b", claim, CancellationToken.None)
			.ConfigureAwait(false);

		// Idempotent on the GENERATION: a retry re-records the same generation the store already holds. Note
		// that this is the SAME generation, not merely the same handle -- two different generations at one
		// handle are two destructions and must both be kept, which the dedicated arm below covers.
		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key-a", "gen-a", claim, CancellationToken.None)
			.ConfigureAwait(false);

		var after = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (after is null)
		{
			throw new TestFixtureAssertionException("Request should be found after recording destroyed keys.");
		}

		if (!after.DestroyedKeyHandles.Contains("subject-key-a")
			|| !after.DestroyedKeyHandles.Contains("subject-key-b"))
		{
			throw new TestFixtureAssertionException(
				"Both recorded handles must be readable back. A later record must ADD to what earlier ones "
				+ $"wrote, never replace it. Got: {string.Join(", ", after.DestroyedKeyHandles)}");
		}

		if (after.DestroyedKeyHandles.Count != 2)
		{
			throw new TestFixtureAssertionException(
				"Recording a handle twice must leave one entry for it, so a retry does not duplicate coverage. "
				+ $"Expected 2 distinct handles, got {after.DestroyedKeyHandles.Count}.");
		}
	}

	/// <summary>
	/// Verifies that recording a destroyed key against a request that does not exist throws.
	/// </summary>
	/// <remarks>
	/// The caller attests a destruction on the strength of this record existing, so a silent no-op here hands
	/// it a false assurance and leaves the retry unable to attest the destruction either. This is also the
	/// arm that stops the one above being satisfied by a store that accepts every write and stores nothing.
	/// </remarks>
	public virtual async Task RecordKeyDestroyedAsync_NonExistentRequest_ShouldThrowKeyNotFoundException()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var nonExistentId = GenerateRequestId();

		try
		{
			await store.RecordKeyDestroyedAsync(nonExistentId, "subject-key", "gen-a", "an-identity-no-claim-minted", CancellationToken.None)
				.ConfigureAwait(false);
		}
		catch (KeyNotFoundException)
		{
			return;
		}

		throw new TestFixtureAssertionException(
			"Expected RecordKeyDestroyedAsync to throw KeyNotFoundException for a request that does not exist. "
			+ "Accepting the record quietly would let a caller attest a destruction on evidence no request holds.");
	}

	/// <summary>
	/// Verifies that a destroyed key handle is compared ordinally, so case alone distinguishes two handles.
	/// </summary>
	/// <remarks>
	/// A key handle is an opaque identifier, not text to be folded. A store whose comparison folded case would
	/// treat two distinct subjects' handles as one and attest coverage for a key that was never destroyed —
	/// which on a SQL store is decided by the column's COLLATION rather than by any framework code.
	/// </remarks>
	public virtual async Task RecordKeyDestroyedAsync_ShouldTreatHandlesDifferingOnlyInCaseAsDistinct()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		// Every write below presents the claim, because each is refused without the one the request carries.
		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		await store.RecordKeyDestroyedAsync(request.RequestId, "Subject-Key", "gen-upper", claim, CancellationToken.None)
			.ConfigureAwait(false);
		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key", "gen-lower", claim, CancellationToken.None)
			.ConfigureAwait(false);

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null || status.DestroyedKeyHandles.Count != 2)
		{
			throw new TestFixtureAssertionException(
				"Two handles differing only in case are two handles. Folding them would attest coverage for a "
				+ "key that was never destroyed. Expected 2, got "
				+ (status is null ? "no request" : status.DestroyedKeyHandles.Count.ToString()));
		}
	}

	/// <summary>
	/// Verifies that TWO generations destroyed at ONE handle produce TWO ledger records, not one.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This arm is RED against a store whose conflict clause names the request and the handle rather than the
	/// generation. That was the live shape: the clause reasoned only about "two passes recording the same
	/// handle", so a SECOND destruction at one handle -- a different generation, a real destruction -- was
	/// silently absorbed as a duplicate and never recorded. The failure is silent and it lands on the
	/// catastrophic side: a read of ciphertext produced under the second generation finds no record and cannot
	/// report the subject's erasure, so a destruction that happened is not on file anywhere.
	/// </para>
	/// <para>
	/// Observed through the ledger predicate rather than by counting rows, because that predicate is the thing
	/// consumers actually depend on: both generations must independently answer "destroyed". A store that
	/// collapsed them answers for the first and not the second.
	/// </para>
	/// <para>
	/// The instants are deliberately NOT asserted to differ. Two writes microseconds apart can legitimately
	/// read the same clock, so a strict-inequality assertion would be a wall-clock race rather than a statement
	/// about the store. What this arm pins is that the second destruction produced its own record instead of
	/// being discarded; whether its timestamp differs from the first is a property of the clock.
	/// </para>
	/// </remarks>
	public virtual async Task RecordKeyDestroyedAsync_TwoGenerationsAtOneHandle_ShouldRecordBoth()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = RequireLedger(store);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		// Every write below presents the claim, because each is refused without the one the request carries.
		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// Unique per run, so a shared database cannot let an earlier run's rows satisfy this arm. The ledger is
		// keyed on (handle, generation) and is deliberately not scoped by request, so a fixed literal here
		// would be answered by any previous execution and the arm could never fail.
		var first = $"gen-first-{Guid.NewGuid():N}";
		var second = $"gen-second-{Guid.NewGuid():N}";

		// Guard: neither generation is on file before this arm writes it. Without this the assertions below
		// could pass over a ledger that answers true for everything.
		if (await ledger.IsGenerationDestroyedAsync("subject-key", first, CancellationToken.None).ConfigureAwait(false)
			|| await ledger.IsGenerationDestroyedAsync("subject-key", second, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"Neither generation may be reported destroyed before it is recorded. A ledger that answers "
				+ "true for an unrecorded generation would produce a tombstone over live personal data.");
		}

		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key", first, claim, CancellationToken.None)
			.ConfigureAwait(false);
		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key", second, claim, CancellationToken.None)
			.ConfigureAwait(false);

		var firstRecorded = await ledger.IsGenerationDestroyedAsync("subject-key", first, CancellationToken.None)
			.ConfigureAwait(false);
		var secondRecorded = await ledger.IsGenerationDestroyedAsync("subject-key", second, CancellationToken.None)
			.ConfigureAwait(false);

		if (!firstRecorded || !secondRecorded)
		{
			throw new TestFixtureAssertionException(
				"Two generations destroyed at one handle are two destructions and both must be recorded. "
				+ $"First recorded: {firstRecorded}; second recorded: {secondRecorded}. A store keying this "
				+ "record on the handle silently drops the second, and every read of ciphertext produced under "
				+ "that generation then fails to report the subject's erasure.");
		}
	}

	/// <summary>
	/// Verifies that a destruction recorded at ONE handle does not report a DIFFERENT handle's identically
	/// named generation as destroyed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The ledger's whole key is (handle, generation). Keyed on the generation alone, the tombstone oracle
	/// would rest on an invariant nothing enforces: that one generation identifies material uniquely across
	/// every handle. Every shipped provider satisfies it, because they mint generations from a cryptographic
	/// random source -- but a CONSUMER-SUPPLIED provider that DERIVED its generation from the data subject
	/// would hand two tenants' distinct keys one identifier. One ledger row would then answer for both, and
	/// one tenant's erasure would report the other tenant's live personal data as lawfully erased, silently
	/// and irreversibly.
	/// </para>
	/// <para>
	/// RED input: key this store's ledger on the generation alone. The second assertion below then reports a
	/// handle nobody destroyed as destroyed, which is the defect verbatim. The first assertion is its liveness
	/// twin -- a store that reports nothing destroyed satisfies the safety half perfectly.
	/// </para>
	/// <para>
	/// The two handles are distinct VALUES, not two spellings of one: a store that folded case or trimmed would
	/// pass this arm while still collapsing two real handles, which is a different defect and is not what this
	/// arm claims to detect.
	/// </para>
	/// </remarks>
	public virtual async Task IsGenerationDestroyedAsync_ShouldNotReportOneHandlesDestructionForAnother()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = RequireLedger(store);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// ONE generation at TWO handles -- exactly what a provider deriving its generations produces, and the
		// state the composite key exists to keep separate. Unique per run so an earlier execution's rows cannot
		// satisfy the arm.
		var sharedGeneration = $"gen-shared-{Guid.NewGuid():N}";
		var destroyedHandle = $"handle-destroyed-{Guid.NewGuid():N}";
		var untouchedHandle = $"handle-untouched-{Guid.NewGuid():N}";

		// Guard: neither pair is on file before this arm writes one. Without it both assertions could pass over
		// a ledger that answers false for everything, or be satisfied by a previous run.
		if (await ledger.IsGenerationDestroyedAsync(destroyedHandle, sharedGeneration, CancellationToken.None)
				.ConfigureAwait(false)
			|| await ledger.IsGenerationDestroyedAsync(untouchedHandle, sharedGeneration, CancellationToken.None)
				.ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"Neither handle may report this generation destroyed before the arm records one. A ledger that "
				+ "answers true for an unrecorded pair would produce a tombstone over live personal data.");
		}

		await store.RecordKeyDestroyedAsync(
				request.RequestId, destroyedHandle, sharedGeneration, claim, CancellationToken.None)
			.ConfigureAwait(false);

		var destroyedReported = await ledger
			.IsGenerationDestroyedAsync(destroyedHandle, sharedGeneration, CancellationToken.None)
			.ConfigureAwait(false);
		var untouchedReported = await ledger
			.IsGenerationDestroyedAsync(untouchedHandle, sharedGeneration, CancellationToken.None)
			.ConfigureAwait(false);

		// LIVENESS first: the destruction that DID happen must be reported, or the safety half below is
		// satisfied by a store that reports nothing at all.
		if (!destroyedReported)
		{
			throw new TestFixtureAssertionException(
				"The handle whose key was destroyed must report its generation as destroyed. Without this the "
				+ "safety assertion below is satisfied by a ledger that answers false for everything, and a "
				+ "genuinely erased subject's reads would fail forever instead of reporting their erasure.");
		}

		// SAFETY: the untouched handle must not inherit the answer.
		if (untouchedReported)
		{
			throw new TestFixtureAssertionException(
				"A destruction recorded at one handle must NOT report a different handle's identically named "
				+ "generation as destroyed. This store is keying the ledger on the generation alone, so two "
				+ "handles share one row -- and a read of the untouched handle's ciphertext returns a tombstone, "
				+ "asserting a lawful erasure over personal data that was never erased and whose key is still "
				+ "live. Key the ledger on (handle, generation).");
		}
	}

	/// <summary>
	/// Verifies that STAGING a destruction does not make the generation report as destroyed.
	/// </summary>
	/// <remarks>
	/// The safety arm for the whole two-table design. A staged row is written BEFORE the destruction, so
	/// between the stage and the destroy it names LIVE material. If the ledger predicate could see it, a live
	/// key would report as destroyed and the read would tombstone recoverable personal data while reporting a
	/// lawful erasure -- silent in both directions. Its liveness twin is the arm above: a store that never
	/// reports anything destroyed satisfies this arm and fails that one.
	/// </remarks>
	public virtual async Task StageKeyDestructionAsync_ShouldNotReportTheGenerationAsDestroyed()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = RequireLedger(store);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		// Every write below presents the claim, because each is refused without the one the request carries.
		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var generation = $"gen-staged-{Guid.NewGuid():N}";

		await store.StageKeyDestructionAsync(request.RequestId, "subject-key", generation, claim, CancellationToken.None)
			.ConfigureAwait(false);

		// The stage must be readable back -- otherwise this arm is satisfied by a store that drops the write,
		// which would be the opposite defect: a destruction performed with no recoverable generation.
		var staged = await store.GetStagedKeyGenerationsAsync(request.RequestId, "subject-key", CancellationToken.None)
			.ConfigureAwait(false);

		if (!staged.Contains(generation, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A staged destruction must be readable back. It is the only copy of the generation that "
				+ "survives the destruction, so a store that drops it leaves a crashed pass with nothing to "
				+ $"recover from. Got: {string.Join(", ", staged)}");
		}

		if (await ledger.IsGenerationDestroyedAsync("subject-key", generation, CancellationToken.None)
			.ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A STAGED generation must NOT report as destroyed. The stage happens before the destruction, so "
				+ "it names material that is still live -- reporting it destroyed would tombstone recoverable "
				+ "personal data and attest an erasure that has not happened.");
		}
	}

	/// <summary>
	/// Verifies that recording a destruction removes its staged intent, and ONLY its own.
	/// </summary>
	/// <remarks>
	/// <para>
	/// SAFETY and LIVENESS in one arm, because either half alone is satisfied by a wrong implementation. A
	/// store that deletes nothing passes the second assertion and fails the first; a store that clears every
	/// intent for the handle passes the first and fails the second — and that second failure is the dangerous
	/// one, because the generations it would wipe are destructions NOT yet recorded, and a staged intent is
	/// the only copy of a generation that survives its own destruction.
	/// </para>
	/// <para>
	/// The ordering this protects is not asserted here and cannot be from outside: that the delete happens
	/// AFTER the ledger row exists is a property of the write path, not of the observable state afterwards.
	/// What this arm pins is that the cleanup is scoped to the generation that was recorded.
	/// </para>
	/// </remarks>
	public virtual async Task RecordKeyDestroyedAsync_ShouldClearOnlyTheRecordedIntent()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
			.ConfigureAwait(false);

		// Every write below presents the claim, because each is refused without the one the request carries.
		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var recorded = $"gen-recorded-{Guid.NewGuid():N}";
		var stillStaged = $"gen-pending-{Guid.NewGuid():N}";

		await store.StageKeyDestructionAsync(request.RequestId, "subject-key", recorded, claim, CancellationToken.None)
			.ConfigureAwait(false);
		await store.StageKeyDestructionAsync(request.RequestId, "subject-key", stillStaged, claim, CancellationToken.None)
			.ConfigureAwait(false);

		// Guard: both are staged before anything is recorded, or the assertions below could pass over a store
		// that never staged the second one at all.
		var staged = await store.GetStagedKeyGenerationsAsync(request.RequestId, "subject-key", CancellationToken.None)
			.ConfigureAwait(false);

		if (!staged.Contains(recorded, StringComparer.Ordinal)
			|| !staged.Contains(stillStaged, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"Both generations must be staged before this arm records one. A store that dropped either "
				+ $"would make the assertions below meaningless. Got: {string.Join(", ", staged)}");
		}

		await store.RecordKeyDestroyedAsync(request.RequestId, "subject-key", recorded, claim, CancellationToken.None)
			.ConfigureAwait(false);

		var after = await store.GetStagedKeyGenerationsAsync(request.RequestId, "subject-key", CancellationToken.None)
			.ConfigureAwait(false);

		// SAFETY: the recorded generation's intent is gone, so the table does not grow without bound.
		if (after.Contains(recorded, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A staged intent must be removed once its destruction is recorded in the ledger. It then "
				+ "carries nothing the ledger does not, and leaving it grows this table by one row per key per "
				+ "request forever.");
		}

		// LIVENESS: the unrecorded generation's intent SURVIVES. This is the half that matters — it is the
		// only remaining copy of a generation whose destruction has not been recorded.
		if (!after.Contains(stillStaged, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"Recording ONE generation must not clear the intents of generations that are still unrecorded. "
				+ "A staged intent is the only copy of a generation that survives its own destruction, so "
				+ $"clearing it early makes that destruction permanently unrecordable. Got: {string.Join(", ", after)}");
		}
	}

	/// <summary>
	/// Claims a due request with a claim that has already lapsed, then has a successor take it over.
	/// </summary>
	/// <returns>The superseded identity and the identity now holding the request.</returns>
	/// <remarks>
	/// A zero claim duration is the only lever a provider-agnostic arm has to build a superseded claim without
	/// a clock. Each step is asserted, because an arm that never reached the superseded state would pass every
	/// refusal below by presenting an identity that was simply never granted.
	/// </remarks>
	private static async Task<(string Superseded, string Holder)> SupersedeForArmAsync(IErasureStore store, Guid requestId)
	{
		var superseded = await store.ClaimForExecutionAsync(
				requestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None)
			.ConfigureAwait(false);

		if (superseded.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(superseded.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				$"The first claim must be granted with an identity; the store answered {superseded.Outcome}.");
		}

		var holder = await SucceedForArmAsync(store, requestId).ConfigureAwait(false);

		if (string.Equals(superseded.ClaimIdentity, holder, StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A re-claim must mint a FRESH identity. This store reused the first one, so a superseded writer "
				+ "still compares equal and no write below could be refused.");
		}

		return (superseded.ClaimIdentity, holder);
	}

	/// <summary>Takes over a request whose current claim has lapsed.</summary>
	private static async Task<string> SucceedForArmAsync(IErasureStore store, Guid requestId)
	{
		var holder = await store.ClaimForExecutionAsync(
				requestId, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		if (holder.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(holder.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				"A request whose claim has LAPSED must be re-claimable; the store answered "
				+ $"{holder.Outcome}. Without this the arm never reaches the superseded state it tests.");
		}

		return holder.ClaimIdentity;
	}

	/// <summary>
	/// Verifies that a superseded claim cannot stage a key for destruction, and that the holder still can.
	/// </summary>
	/// <remarks>
	/// <para>
	/// SAFETY: the staged row is the commit of a decision to destroy a key. An executor paused past its lease
	/// resumes not knowing a successor has the request; if this write is not refused it stages and then
	/// destroys whatever the handle holds by then. The refusal must also leave NOTHING staged, or the refused
	/// executor's intent would later be recorded as a destruction that the holder never performed.
	/// </para>
	/// <para>
	/// LIVENESS: a store that refuses every staging passes the first half and erases nothing, so the holder's
	/// staging must still apply.
	/// </para>
	/// </remarks>
	public virtual async Task StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var (superseded, holder) = await SupersedeForArmAsync(store, request.RequestId).ConfigureAwait(false);
		var generation = $"gen-{Guid.NewGuid():N}";

		var refused = await store
			.StageKeyDestructionAsync(request.RequestId, "subject-key", generation, superseded, CancellationToken.None)
			.ConfigureAwait(false);

		if (refused != ErasureJournalWriteOutcome.ClaimLost)
		{
			throw new TestFixtureAssertionException(
				$"Staging a key for destruction with a superseded claim must be refused as ClaimLost; got {refused}. "
				+ "An executor that lost the request would stage and then destroy a key the holder is responsible for.");
		}

		var afterRefusal = await store
			.GetStagedKeyGenerationsAsync(request.RequestId, "subject-key", CancellationToken.None)
			.ConfigureAwait(false);

		if (afterRefusal.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"A refused staging must leave nothing staged. This store reported the refusal and wrote the row "
				+ $"anyway: {string.Join(", ", afterRefusal)}");
		}

		var applied = await store
			.StageKeyDestructionAsync(request.RequestId, "subject-key", generation, holder, CancellationToken.None)
			.ConfigureAwait(false);
		var afterHolder = await store
			.GetStagedKeyGenerationsAsync(request.RequestId, "subject-key", CancellationToken.None)
			.ConfigureAwait(false);

		if (applied != ErasureJournalWriteOutcome.Applied || !afterHolder.Contains(generation, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"The holder of the request must still be able to stage a key; got {applied} and "
				+ $"[{string.Join(", ", afterHolder)}]. A store that refuses every staging erases nothing.");
		}
	}

	/// <summary>
	/// Verifies that a superseded claim still records a destruction THIS REQUEST staged, is told
	/// <see cref="ErasureJournalWriteOutcome.ClaimLost"/> all the same, and records nothing it did not stage.
	/// </summary>
	/// <remarks>
	/// <para>
	/// LIVENESS: an executor that staged a generation, was told by the key provider that it is destroyed, and
	/// then lost its claim is the only holder of that answer. A store that refuses its record loses a
	/// destruction no later pass can recover when the key provider cannot be asked again, and the request can
	/// never complete.
	/// </para>
	/// <para>
	/// SAFETY, two halves. The answer must still be ClaimLost, which is what stops the superseded executor
	/// before its next key. And a superseded claim must write NOTHING for a generation this request never
	/// staged: the staged intent is the only thing that entitles a caller without the claim to write.
	/// </para>
	/// </remarks>
	public virtual async Task RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = RequireLedger(store);
		var request = CreateErasureRequest();
		var handle = $"handle-{Guid.NewGuid():N}";
		var generation = $"gen-{Guid.NewGuid():N}";
		var neverStaged = $"gen-{Guid.NewGuid():N}";

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var first = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None)
			.ConfigureAwait(false);

		if (first.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(first.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				$"The first claim must be granted with an identity; the store answered {first.Outcome}.");
		}

		// Staged while the first claim is still the one the request carries, as an executor does before it
		// destroys. A lapsed claim nobody superseded still holds the request.
		var staged = await store
			.StageKeyDestructionAsync(request.RequestId, handle, generation, first.ClaimIdentity, CancellationToken.None)
			.ConfigureAwait(false);

		if (staged != ErasureJournalWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"A lapsed claim that nobody superseded must still stage; got {staged}. A lapse does not revoke.");
		}

		var holder = await SucceedForArmAsync(store, request.RequestId).ConfigureAwait(false);

		var unstaged = await store
			.RecordKeyDestroyedAsync(request.RequestId, handle, neverStaged, first.ClaimIdentity, CancellationToken.None)
			.ConfigureAwait(false);

		if (unstaged != ErasureJournalWriteOutcome.ClaimLost
			|| await ledger.IsGenerationDestroyedAsync(handle, neverStaged, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A superseded claim must write no destruction record for a generation this request never staged, "
				+ $"and must be answered ClaimLost; got {unstaged}. Without the claim, the staged intent is the only "
				+ "thing that entitles a caller to write, and a record without one is a destruction nobody decided.");
		}

		var superseded = await store
			.RecordKeyDestroyedAsync(request.RequestId, handle, generation, first.ClaimIdentity, CancellationToken.None)
			.ConfigureAwait(false);

		if (superseded != ErasureJournalWriteOutcome.ClaimLost)
		{
			throw new TestFixtureAssertionException(
				$"Recording a destruction with a superseded claim must be answered ClaimLost; got {superseded}. "
				+ "That answer is how a superseded executor learns to stop before its next key.");
		}

		if (!await ledger.IsGenerationDestroyedAsync(handle, generation, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				"A superseded claim must still record a destruction this request staged. The executor that lost "
				+ "the claim was told by the key provider that the material is gone and nobody else was; a store "
				+ "that refuses the record loses that destruction for good.");
		}

		var applied = await store
			.RecordKeyDestroyedAsync(request.RequestId, handle, generation, holder, CancellationToken.None)
			.ConfigureAwait(false);
		var cleared = await store.GetStagedKeyGenerationsAsync(request.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (applied != ErasureJournalWriteOutcome.Applied || cleared.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"The holder recording the same pair must be answered Applied and leave no intent; got {applied}, "
				+ $"with [{string.Join(", ", cleared)}] still staged.");
		}
	}
	/// <summary>
	/// Verifies that a request's per-handle outcomes are kept, that the latest one stands for each handle, and
	/// that a superseded claim cannot write one.
	/// </summary>
	/// <remarks>
	/// <para>
	/// LIVENESS: the erasure service completes a request only when every handle it enumerated is recorded as
	/// Destroyed or Absent on the request's record, so a store that drops outcomes makes completion unreachable, and one that keeps the
	/// FIRST outcome for a handle leaves it awaiting for ever after the provider has confirmed it.
	/// </para>
	/// <para>
	/// SAFETY: a superseded executor must not settle a handle on a request somebody else holds.
	/// </para>
	/// <para>
	/// The handle carries a quote, a backslash and a space on purpose. A handle is consumer-supplied through
	/// the data inventory, and a store that builds its stored form by concatenation corrupts the record for
	/// exactly such a handle.
	/// </para>
	/// </remarks>
	public virtual async Task RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		const string AwkwardHandle = "handle \"quoted\" \\ and 'spaced'";
		const string PlainHandle = "handle-plain";
		const string Detail = "The key provider cannot report whether the staged generation is irrecoverable.";

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var before = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (before is null || before.HandleOutcomes.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"A request that has enumerated no handle must report an empty outcome list, never null.");
		}

		var first = await store.ClaimForExecutionAsync(
				request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None)
			.ConfigureAwait(false);

		if (first.Outcome != ErasureClaimOutcome.Granted || string.IsNullOrEmpty(first.ClaimIdentity))
		{
			throw new TestFixtureAssertionException(
				$"The first claim must be granted with an identity; the store answered {first.Outcome}.");
		}

		foreach (var outcome in new[]
		{
			new ErasureHandleOutcome(AwkwardHandle, ErasureHandleDisposition.AwaitingProviderDestruction, null),
			new ErasureHandleOutcome(PlainHandle, ErasureHandleDisposition.Absent, null),
			new ErasureHandleOutcome(AwkwardHandle, ErasureHandleDisposition.Destroyed, null),
		})
		{
			var written = await store
				.RecordHandleOutcomeAsync(request.RequestId, outcome, first.ClaimIdentity, CancellationToken.None)
				.ConfigureAwait(false);

			if (written != ErasureJournalWriteOutcome.Applied)
			{
				throw new TestFixtureAssertionException(
					$"The holder of the request must be able to record a handle outcome; got {written}.");
			}
		}

		var recorded = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);
		var expected = new[]
		{
			new ErasureHandleOutcome(AwkwardHandle, ErasureHandleDisposition.Destroyed, null),
			new ErasureHandleOutcome(PlainHandle, ErasureHandleDisposition.Absent, null),
		};

		if (recorded is null || !recorded.HandleOutcomes.SequenceEqual(expected))
		{
			throw new TestFixtureAssertionException(
				"Each handle must report its LATEST outcome, once, in the order the handles were first recorded. "
				+ $"Got: {(recorded is null ? "no request" : string.Join("; ", recorded.HandleOutcomes))}");
		}

		var holder = await SucceedForArmAsync(store, request.RequestId).ConfigureAwait(false);
		var unconfirmable = new ErasureHandleOutcome(PlainHandle, ErasureHandleDisposition.CannotBeConfirmed, Detail);

		var refused = await store
			.RecordHandleOutcomeAsync(request.RequestId, unconfirmable, first.ClaimIdentity, CancellationToken.None)
			.ConfigureAwait(false);
		var afterRefusal = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (refused != ErasureJournalWriteOutcome.ClaimLost
			|| afterRefusal is null
			|| !afterRefusal.HandleOutcomes.SequenceEqual(expected))
		{
			throw new TestFixtureAssertionException(
				$"A superseded claim must be refused as ClaimLost and must change nothing; got {refused}.");
		}

		var applied = await store
			.RecordHandleOutcomeAsync(request.RequestId, unconfirmable, holder, CancellationToken.None)
			.ConfigureAwait(false);
		var afterHolder = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (applied != ErasureJournalWriteOutcome.Applied
			|| afterHolder is null
			|| !afterHolder.HandleOutcomes.SequenceEqual([expected[0], unconfirmable]))
		{
			throw new TestFixtureAssertionException(
				$"The holder must be able to settle a handle, detail included; got {applied} and "
				+ $"{(afterHolder is null ? "no request" : string.Join("; ", afterHolder.HandleOutcomes))}");
		}
	}

	/// <summary>
	/// Verifies that a staged intent is readable from another erasure request of the SAME data subject, is not
	/// readable from a request of a different one, and is cleared for the whole subject once recorded.
	/// </summary>
	/// <remarks>
	/// <para>
	/// LIVENESS: a handle one request scheduled for destruction is deleted-but-recoverable when the next
	/// request of the same subject reaches it, so that request can read no generation of its own. If it cannot
	/// see the earlier intent it has nothing to record once the material is gone and can never complete.
	/// </para>
	/// <para>
	/// SAFETY: a staged generation is a backend token for live material, so widening the read to the subject
	/// must not widen it to anybody else's. A store that answers every request with every intent passes the
	/// first half.
	/// </para>
	/// </remarks>
	public virtual async Task GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var subject = $"user-{Guid.NewGuid():N}";
		var earlier = CreateErasureRequest(dataSubjectId: subject);
		var later = CreateErasureRequest(dataSubjectId: subject);
		var stranger = CreateErasureRequest();
		var handle = $"handle-{Guid.NewGuid():N}";
		var generation = $"gen-{Guid.NewGuid():N}";

		foreach (var request in new[] { earlier, later, stranger })
		{
			await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None).ConfigureAwait(false);
		}

		var earlierClaim = await ClaimForArmAsync(store, earlier.RequestId).ConfigureAwait(false);
		var staged = await store
			.StageKeyDestructionAsync(earlier.RequestId, handle, generation, earlierClaim, CancellationToken.None)
			.ConfigureAwait(false);

		if (staged != ErasureJournalWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException($"The earlier request must stage its key; got {staged}.");
		}

		var seenByLater = await store.GetStagedKeyGenerationsAsync(later.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (!seenByLater.SequenceEqual([generation]))
		{
			throw new TestFixtureAssertionException(
				"A later request of the same data subject must see the generation an earlier request staged at "
				+ $"the handle. Got: [{string.Join(", ", seenByLater)}]. Without it the later request has nothing "
				+ "to record once the material is gone.");
		}

		var seenByStranger = await store
			.GetStagedKeyGenerationsAsync(stranger.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (seenByStranger.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"A request of a DIFFERENT data subject must not see another subject's staged generation. Got: "
				+ $"[{string.Join(", ", seenByStranger)}]");
		}

		var laterClaim = await ClaimForArmAsync(store, later.RequestId).ConfigureAwait(false);
		var recorded = await store
			.RecordKeyDestroyedAsync(later.RequestId, handle, generation, laterClaim, CancellationToken.None)
			.ConfigureAwait(false);
		var leftForEarlier = await store
			.GetStagedKeyGenerationsAsync(earlier.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (recorded != ErasureJournalWriteOutcome.Applied || leftForEarlier.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"Once the later request records the destruction, the earlier request's intent for that same "
				+ $"generation is redundant and must be cleared; got {recorded} with "
				+ $"[{string.Join(", ", leftForEarlier)}] still staged.");
		}
	}

	/// <summary>
	/// Verifies that every key journal write is refused for an identity whose claim a status write CLEARED,
	/// not only for one a later claim replaced.
	/// </summary>
	/// <remarks>
	/// <para>
	/// SAFETY: a legal-hold block written over a claimed request clears the claim. The executor that held it
	/// does not know, and its next journal write presents the old identity against a request that now carries
	/// none. A store that refuses only when it finds a DIFFERENT identity admits that write, and the executor
	/// stages and destroys a key on a request a hold has just blocked.
	/// </para>
	/// <para>
	/// LIVENESS is the precondition, asserted: the same identity stages successfully before the block.
	/// </para>
	/// </remarks>
	public virtual async Task KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = RequireLedger(store);
		var request = CreateErasureRequest();
		var handle = $"handle-{Guid.NewGuid():N}";
		var generation = $"gen-{Guid.NewGuid():N}";

		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var claim = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);
		var whileHeld = await store
			.StageKeyDestructionAsync(request.RequestId, "held-handle", "held-generation", claim, CancellationToken.None)
			.ConfigureAwait(false);

		if (whileHeld != ErasureJournalWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				$"The holder must stage before the block; got {whileHeld}. Without it the refusals below prove "
				+ "nothing about the block.");
		}

		var blocked = await store.UpdateStatusAsync(
				request.RequestId, ErasureRequestStatus.BlockedByLegalHold, expectedStatus: null,
				"Legal hold active", claimIdentity: null, CancellationToken.None)
			.ConfigureAwait(false);

		if (blocked != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException($"The legal-hold block must be admitted; got {blocked}.");
		}

		var stagedAfter = await store
			.StageKeyDestructionAsync(request.RequestId, handle, generation, claim, CancellationToken.None)
			.ConfigureAwait(false);
		var staged = await store.GetStagedKeyGenerationsAsync(request.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (stagedAfter != ErasureJournalWriteOutcome.ClaimLost || staged.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Staging with an identity whose claim was CLEARED must be refused as ClaimLost and stage nothing; "
				+ $"got {stagedAfter} with [{string.Join(", ", staged)}]. The request carries no claim at all now, "
				+ "and a store that only refuses a DIFFERENT identity lets a blocked request's key be destroyed.");
		}

		var recordedAfter = await store
			.RecordKeyDestroyedAsync(request.RequestId, handle, generation, claim, CancellationToken.None)
			.ConfigureAwait(false);

		if (recordedAfter != ErasureJournalWriteOutcome.ClaimLost
			|| await ledger.IsGenerationDestroyedAsync(handle, generation, CancellationToken.None).ConfigureAwait(false))
		{
			throw new TestFixtureAssertionException(
				$"Recording an unstaged destruction with a cleared claim must be answered ClaimLost and write "
				+ $"nothing; got {recordedAfter}.");
		}

		var outcomeAfter = await store
			.RecordHandleOutcomeAsync(
				request.RequestId,
				new ErasureHandleOutcome(handle, ErasureHandleDisposition.Destroyed, null),
				claim,
				CancellationToken.None)
			.ConfigureAwait(false);
		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (outcomeAfter != ErasureJournalWriteOutcome.ClaimLost || status is null || status.HandleOutcomes.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Recording a handle outcome with a cleared claim must be refused as ClaimLost and change nothing; "
				+ $"got {outcomeAfter}.");
		}
	}

	/// <summary>
	/// Verifies that the staged read is scoped to the TENANT as well as to the data subject.
	/// </summary>
	/// <remarks>
	/// <para>
	/// SAFETY: the same subject identifier can exist under two tenants, and they are two different people's
	/// data. A staged generation is a backend token for live material, so a read that joins on the subject
	/// alone hands one tenant another tenant's token, and a caller that records what it reads writes a
	/// destruction record for material it never destroyed.
	/// </para>
	/// <para>
	/// LIVENESS: within the owning tenant the staged generation is read back.
	/// </para>
	/// </remarks>
	public virtual async Task GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant()
	{
		const string Arm = nameof(GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant);
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		using var firstScope = BeginOwnerScope(FirstOwner);
		if (firstScope is null)
		{
			SkipArm(
				Arm,
				capability: null,
				"the suite does not override BeginOwnerScope, so this store resolves no named tenant and the same "
				+ "subject cannot be filed under two owners. Tenant scoping of staged generations is UNVERIFIED "
				+ "for this store.");
			return;
		}

		RecordArmExecuted(Arm);

		var subject = $"user-{Guid.NewGuid():N}";
		var handle = $"handle-{Guid.NewGuid():N}";
		var generation = $"gen-{Guid.NewGuid():N}";
		var mine = CreateErasureRequest(dataSubjectId: subject);

		await store.SaveRequestAsync(mine, DueForExecution, CancellationToken.None).ConfigureAwait(false);
		var claim = await ClaimForArmAsync(store, mine.RequestId).ConfigureAwait(false);
		var staged = await store
			.StageKeyDestructionAsync(mine.RequestId, handle, generation, claim, CancellationToken.None)
			.ConfigureAwait(false);
		var seenByOwner = await store.GetStagedKeyGenerationsAsync(mine.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (staged != ErasureJournalWriteOutcome.Applied || !seenByOwner.SequenceEqual([generation]))
		{
			throw new TestFixtureAssertionException(
				$"The owning tenant must read back what it staged; got {staged} and [{string.Join(", ", seenByOwner)}].");
		}

		using var secondScope = BeginOwnerScope(SecondOwner);
		if (secondScope is null)
		{
			throw new TestFixtureAssertionException(
				"BeginOwnerScope returned a scope for one tenant and null for another.");
		}

		var theirs = CreateErasureRequest(dataSubjectId: subject);
		await store.SaveRequestAsync(theirs, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var seenByOtherTenant = await store
			.GetStagedKeyGenerationsAsync(theirs.RequestId, handle, CancellationToken.None)
			.ConfigureAwait(false);

		if (seenByOtherTenant.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"A request of the same subject identifier under ANOTHER tenant must not see this tenant's staged "
				+ $"generation. Got: [{string.Join(", ", seenByOtherTenant)}]. They are different people's data.");
		}
	}

	/// <summary>
	/// Verifies that every key journal write raises <see cref="KeyNotFoundException"/> for a request that does
	/// not exist, rather than answering with a value.
	/// </summary>
	/// <remarks>
	/// A missing request is not a lost claim. A store that answers ClaimLost for it tells the executor that
	/// another instance has the request, and the executor stands down from a request nobody holds; one that
	/// answers Applied lets it destroy a key believing the generation is on file.
	/// </remarks>
	public virtual async Task KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var missing = GenerateRequestId();
		var claim = $"claim-{Guid.NewGuid():N}";

		var writes = new (string Name, Func<Task> Write)[]
		{
			("StageKeyDestructionAsync", () => store.StageKeyDestructionAsync(
				missing, "handle", "generation", claim, CancellationToken.None)),
			("RecordKeyDestroyedAsync", () => store.RecordKeyDestroyedAsync(
				missing, "handle", "generation", claim, CancellationToken.None)),
			("RecordHandleOutcomeAsync", () => store.RecordHandleOutcomeAsync(
				missing,
				new ErasureHandleOutcome("handle", ErasureHandleDisposition.Absent, null),
				claim,
				CancellationToken.None)),
		};

		foreach (var (name, write) in writes)
		{
			try
			{
				await write().ConfigureAwait(false);
			}
			catch (KeyNotFoundException)
			{
				continue;
			}

			throw new TestFixtureAssertionException(
				$"{name} must throw KeyNotFoundException for a request that does not exist. It returned a value, "
				+ "which reports a request nobody filed as either written or taken over.");
		}
	}

	/// <summary>
	/// Gets a value indicating whether the store under test presents the hold-ordered staging of a key's
	/// destruction decision. Declared by the suite so that a store which silently stops presenting it fails
	/// instead of passing with the arm unexercised.
	/// </summary>
	/// <value><see langword="false"/> unless a suite for one of the framework's SQL stores overrides it.</value>
	protected virtual bool PresentsHoldOrderedStaging => false;

	/// <summary>
	/// Verifies the hold-ordered staging: a hold stages nothing, a lost claim stages nothing, the hold read
	/// runs exactly once, and an unheld holder stages.
	/// </summary>
	/// <remarks>
	/// <para>
	/// SAFETY: under a hold nothing may be staged, and under a lost claim nothing may be staged. The hold
	/// read must run EXACTLY ONCE per decision: a store that reads it twice can act on two different answers,
	/// and one that never reads it orders nothing.
	/// </para>
	/// <para>
	/// LIVENESS: a holder with no hold in force stages. A store that answers Held for everything is safe and
	/// erases nothing.
	/// </para>
	/// <para>
	/// When the suite declares the capability absent, the arm asserts exactly that and exercises nothing
	/// else. An arm count therefore says nothing about whether this capability was covered; the suite's
	/// declaration does.
	/// </para>
	/// </remarks>
	public virtual async Task HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ordered = store.GetService(typeof(IHoldOrderedKeyDestructionStore)) as IHoldOrderedKeyDestructionStore;

		if (!PresentsHoldOrderedStaging)
		{
			if (ordered is not null)
			{
				throw new TestFixtureAssertionException(
					$"{store.GetType().Name} presents hold-ordered staging but its suite declares it does not, so "
					+ "the capability would ship unexercised. Override PresentsHoldOrderedStaging.");
			}

			return;
		}

		if (ordered is null)
		{
			throw new TestFixtureAssertionException(
				$"The suite declares that {store.GetType().Name} presents hold-ordered staging, and it does not.");
		}

		var request = CreateErasureRequest();
		var handle = $"handle-{Guid.NewGuid():N}";
		var generation = $"gen-{Guid.NewGuid():N}";
		await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None).ConfigureAwait(false);
		var (superseded, holder) = await SupersedeForArmAsync(store, request.RequestId).ConfigureAwait(false);

		async Task<(HoldOrderedStageOutcome Outcome, int HoldReads, IReadOnlyList<string> Staged)> DecideAsync(
			string claim, bool held)
		{
			var reads = 0;
			var outcome = await ordered
				.StageKeyDestructionUnlessHeldAsync(
					request.RequestId,
					handle,
					generation,
					claim,
					null,
					_ =>
					{
						reads++;
						return Task.FromResult(held);
					},
					CancellationToken.None)
				.ConfigureAwait(false);
			var staged = await store.GetStagedKeyGenerationsAsync(request.RequestId, handle, CancellationToken.None)
				.ConfigureAwait(false);

			return (outcome, reads, staged);
		}

		var underHold = await DecideAsync(holder, held: true).ConfigureAwait(false);

		if (underHold.Outcome != HoldOrderedStageOutcome.Held || underHold.Staged.Count != 0 || underHold.HoldReads != 1)
		{
			throw new TestFixtureAssertionException(
				$"Under a hold the decision must be Held, stage nothing and read the hold once; got "
				+ $"{underHold.Outcome}, [{string.Join(", ", underHold.Staged)}], {underHold.HoldReads} read(s).");
		}

		// PRECEDENCE: the hold is read before the claim is tested, so a superseded caller under a hold is told
		// about the hold.
		var lostUnderHold = await DecideAsync(superseded, held: true).ConfigureAwait(false);

		if (lostUnderHold.Outcome != HoldOrderedStageOutcome.Held || lostUnderHold.Staged.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"A superseded claim under a hold must be answered Held and stage nothing; got {lostUnderHold.Outcome}.");
		}

		var lost = await DecideAsync(superseded, held: false).ConfigureAwait(false);

		if (lost.Outcome != HoldOrderedStageOutcome.ClaimLost || lost.Staged.Count != 0 || lost.HoldReads != 1)
		{
			throw new TestFixtureAssertionException(
				$"A superseded claim must be answered ClaimLost, stage nothing and still read the hold once; got "
				+ $"{lost.Outcome}, [{string.Join(", ", lost.Staged)}], {lost.HoldReads} read(s).");
		}

		var decided = await DecideAsync(holder, held: false).ConfigureAwait(false);

		if (decided.Outcome != HoldOrderedStageOutcome.Staged
			|| !decided.Staged.SequenceEqual([generation])
			|| decided.HoldReads != 1)
		{
			throw new TestFixtureAssertionException(
				$"The holder with no hold in force must stage, reading the hold once; got {decided.Outcome}, "
				+ $"[{string.Join(", ", decided.Staged)}], {decided.HoldReads} read(s).");
		}
	}


	/// <summary>
	/// Resolves the destruction ledger from the store under test, failing the arm if the store has none.
	/// </summary>
	/// <remarks>
	/// Required rather than optional: without a ledger no read of a crypto-shredded field can ever report the
	/// subject's erasure, so a store that cannot answer this is not a conforming erasure store. The cast is
	/// explicit here so the failure names the missing capability instead of surfacing as a null-reference.
	/// </remarks>
	private static IKeyDestructionLedger RequireLedger(IErasureStore store) =>
		store as IKeyDestructionLedger
		?? store.GetService(typeof(IKeyDestructionLedger)) as IKeyDestructionLedger
		?? throw new TestFixtureAssertionException(
			$"{store.GetType().Name} does not implement IKeyDestructionLedger. Without it no read of a "
			+ "crypto-shredded field can report an erasure this store recorded, so the destruction records it "
			+ "writes are unreachable by the only consumer that needs them.");

	/// <summary>
	/// Resolves the mint ledger from the store under test, or <see langword="null"/> when the store has none.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A conforming erasure store MUST supply this: the mint ledger is the enumeration an erasure destroys
	/// from, so a store that cannot answer it leaves every handle beyond the data subject's own one
	/// undiscoverable — a key nothing looks for, under a certificate reporting the subject erased.
	/// </para>
	/// <para>
	/// It returns null rather than throwing so the arms can record a VISIBLE SKIP against a store that does
	/// not yet supply one. That is deliberately not the same as passing: a skip says the property is
	/// UNVERIFIED for that store and keeps the gap in the suite's own output, where a throw would make the
	/// whole suite red for a capability the store has not claimed yet and a silent pass would hide it.
	/// </para>
	/// </remarks>
	private static IKeyMintLedger? TryGetMintLedger(IErasureStore store) =>
		store as IKeyMintLedger
		?? store.GetService(typeof(IKeyMintLedger)) as IKeyMintLedger;

	/// <summary>
	/// Verifies that every handle recorded for one data subject is enumerated for them — all of them, not
	/// just the first.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the enumeration.</returns>
	/// <remarks>
	/// <para>
	/// <b>LIVENESS, and it is the arm the erasure's correctness rests on.</b> A data subject's fields are
	/// placed under one handle per obligation class they appear in, so a subject in two classes has two
	/// handles. The erasure destroys what this enumeration returns; a store returning one row where two
	/// exist leaves a live key for a subject reported erased, and nothing downstream learns.
	/// </para>
	/// <para>
	/// RED input: return only the first matching row, or cap the result. The count assertion fails.
	/// </para>
	/// <para>
	/// <b>Scope — this arm does NOT establish that a paging store fails.</b> It records two handles, and any
	/// realistic page size exceeds two, so a provider that pages internally passes here. The contract requires
	/// every continuation to be drained; binding that would need an arm large enough to cross a real page
	/// boundary, and there is none. Paging behaviour is UNVERIFIED by this suite.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_ShouldEnumerateEveryHandleRecordedForTheSubject()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_ShouldEnumerateEveryHandleRecordedForTheSubject),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so the complete enumeration of one subject's handles is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot enumerate the handles holding "
				+ "a subject's personal fields.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_ShouldEnumerateEveryHandleRecordedForTheSubject));

		var subject = NewSubjectHash();
		var plainHandle = NewHandle();
		var classHandle = NewHandle();

		await ledger.RecordMintIntentAsync(plainHandle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.RecordMintIntentAsync(classHandle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		// CONFIRMED, exactly as the write path confirms after the key is created. Without this the rows
		// stay PENDING, which is a different property with its own arm below -- this arm is about whether
		// the enumeration is complete.
		await ledger.MarkMintedAsync(plainHandle, 0, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(classHandle, 0, CancellationToken.None).ConfigureAwait(false);

		var handles = await ledger.ListHandlesAsync(FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		if (handles is null || handles.Minted.Count != 2 || !handles.Minted.Contains(plainHandle) || !handles.Minted.Contains(classHandle))
		{
			throw new TestFixtureAssertionException(
				$"Two handles were recorded for one data subject and the enumeration returned "
				+ $"{handles?.Minted.Count.ToString(CultureInfo.InvariantCulture) ?? "null"}. A subject appearing "
				+ "in two obligation classes has two handles, and the erasure destroys exactly what this "
				+ "returns -- so one row where two exist is a live key for a subject whose certificate "
				+ "reports them erased, and nothing downstream can tell.");
		}
	}

	/// <summary>
	/// Verifies that a handle recorded for one owner is never enumerated for another.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted both halves.</returns>
	/// <remarks>
	/// <para>
	/// <b>SAFETY, and it needs two owners to be expressible at all.</b> This enumeration is addressed by
	/// (owner, subject) rather than by the ledger's own key, so unlike every other read on this store the
	/// owner term is load-bearing rather than redundant: without it the enumeration returns every subject's
	/// handles, and one owner's erasure would destroy another owner's keys.
	/// </para>
	/// <para>
	/// The two owners are chosen so the first is a strict PREFIX of the second, so a store matching by
	/// prefix or "starts with" fails here rather than looking correct.
	/// </para>
	/// <para>
	/// <b>Both halves, because the safety half alone is satisfied by a store that enumerates nothing.</b>
	/// The liveness assertion is what fails if the owner term is tightened into a filter that can never
	/// match.
	/// </para>
	/// <para>
	/// RED input: drop the owner term from the enumeration, or match it by prefix. The cross-owner
	/// assertion fails.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_ShouldNotEnumerateAnotherOwnersHandle()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_ShouldNotEnumerateAnotherOwnersHandle),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so cross-owner isolation of the mint ledger is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot enumerate the handles holding "
				+ "a subject's personal fields.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_ShouldNotEnumerateAnotherOwnersHandle));

		// ONE subject token under TWO owners, which is the reachable case rather than a contrived one:
		// data-subject identifiers are consumer-supplied from their own entities, so a customer number or
		// an e-mail address repeats across tenants in ordinary multi-tenant deployments.
		var subject = NewSubjectHash();
		var firstOwnersHandle = NewHandle();
		var secondOwnersHandle = NewHandle();

		await ledger.RecordMintIntentAsync(firstOwnersHandle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.RecordMintIntentAsync(secondOwnersHandle, SecondOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		await ledger.MarkMintedAsync(firstOwnersHandle, 0, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(secondOwnersHandle, 0, CancellationToken.None).ConfigureAwait(false);

		var firstOwnersHandles = await ledger.ListHandlesAsync(FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		// THE LIVENESS HALF FIRST, because the isolation assertion below is satisfied by a store that
		// enumerates nothing at all -- which is safe, useless, and indistinguishable from correct.
		if (firstOwnersHandles is null || !firstOwnersHandles.Minted.Contains(firstOwnersHandle))
		{
			throw new TestFixtureAssertionException(
				"An owner's enumeration did not return their OWN handle. A store that enumerates nothing "
				+ "satisfies every isolation assertion while leaving every key alive, so this half is what "
				+ "distinguishes isolation from inaction.");
		}

		if (firstOwnersHandles.Minted.Contains(secondOwnersHandle))
		{
			throw new TestFixtureAssertionException(
				"An enumeration for one owner returned a handle recorded for ANOTHER owner. The owner term "
				+ "is what stops one owner's erasure destroying keys in a partition they do not hold. The "
				+ "first owner is a strict PREFIX of the second, so a store matching by prefix or "
				+ "'starts with' fails here rather than looking correct.");
		}
	}

	/// <summary>
	/// Verifies that the owner and subject terms are matched ORDINALLY — no case folding, no trimming, no
	/// prefix.
	/// </summary>
    /// <returns>A task that completes when the arm has asserted the ordinal match.</returns>
	/// <remarks>
	/// <para>
	/// <b>SAFETY.</b> A key-vault object name is case-insensitive, which is why the handle is a digest
	/// rather than a readable composition — but the OWNER recorded beside it is consumer-supplied text, and
	/// a database whose default collation folds case would let one owner's handles be enumerated for
	/// another. That is the cross-tenant direction this subsystem has already shipped once.
	/// </para>
	/// <para>
	/// RED input: compare the owner with a culture-aware or case-insensitive comparison, or declare the
	/// column without a binary collation. This arm reddens and the cross-owner arm above does not, which is
	/// what makes the two separable rather than one assertion written twice.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_ShouldMatchTheOwnerOrdinally()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_ShouldMatchTheOwnerOrdinally),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so ordinal matching of the owner and subject terms is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot enumerate the handles holding "
				+ "a subject's personal fields.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_ShouldMatchTheOwnerOrdinally));

		var subject = NewSubjectHash();
		var handle = NewHandle();

		await ledger.RecordMintIntentAsync(handle, MixedCaseOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(handle, 0, CancellationToken.None).ConfigureAwait(false);

		var asRecorded = await ledger.ListHandlesAsync(
			MixedCaseOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		if (asRecorded is null || !asRecorded.Minted.Contains(handle))
		{
			throw new TestFixtureAssertionException(
				"The handle was not enumerable under the owner it was recorded with, so the two ordinal "
				+ "assertions below would hold vacuously against a store that enumerates nothing.");
		}

		var underADifferentCase = await ledger.ListHandlesAsync(
			new TenantId(MixedCaseOwner.ToUpperInvariant()), subject, CancellationToken.None).ConfigureAwait(false);

		if (underADifferentCase is not null && underADifferentCase.Minted.Contains(handle))
		{
			throw new TestFixtureAssertionException(
				"A handle recorded for one owner was enumerated for an owner differing only in CASE. An "
				+ "owner is consumer-supplied text and two spellings are two owners; folding the "
				+ "distinction lets one owner's erasure enumerate -- and destroy -- another's keys. A "
				+ "column declared without a binary collation fails here.");
		}

		// THE PADDED OWNER IS NOW INEXPRESSIBLE, AND THAT IS A STRONGER GUARANTEE THAN THE ONE THIS ARM USED
		// TO PROBE FOR. The earlier revision asked the STORE whether a trailing space on the owner folded into
		// a different owner -- the right question while a padded owner could be constructed, because the ANSI
		// trailing-blank rule applies to `=` on NVARCHAR and no schema inspection answers it.
		//
		// TenantId now refuses leading and trailing whitespace at construction, so no caller -- ours or a
		// consumer's -- can hand this ledger a padded owner through any overload that takes one. The property
		// the old probe defended therefore holds by construction rather than by each store implementing a
		// comparison correctly, which is what this suite should prefer: a store cannot fold a value it can
		// never receive.
		//
		// The assertion moves to the boundary rather than disappearing. Deleting it outright would leave the
		// suite silent about the owner-padding case, and silence reads as "not considered" to whoever next
		// extends a store.
		try
		{
			_ = new TenantId(MixedCaseOwner + " ");

			throw new TestFixtureAssertionException(
				"A padded owner identifier was CONSTRUCTED. This suite relies on a padded owner being "
				+ "impossible to express, because a store that pads would otherwise enumerate -- and an erasure "
				+ "then destroy -- handles belonging to somebody else. If the construction guard has been "
				+ "relaxed, the store-side probe this replaced must be restored before that happens.");
		}
		catch (ArgumentException)
		{
			// Expected: the owner cannot carry padding, so the store is never asked to compare one.
		}

		var underAPaddedToken = await ledger.ListHandlesAsync(
			MixedCaseOwnerId, subject + " ", CancellationToken.None).ConfigureAwait(false);

		if (underAPaddedToken is not null && underAPaddedToken.Minted.Contains(handle))
		{
			throw new TestFixtureAssertionException(
				"A handle was enumerated for a subject token with a trailing space. A padded token is a "
				+ "different token, and on several collations a padded comparison is the DEFAULT -- so a "
				+ "store that trims enumerates handles for a subject nobody asked about.");
		}
	}

	/// <summary>
	/// Verifies that recording a handle already on file is a no-op rather than an error or a duplicate.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the idempotence.</returns>
	/// <remarks>
	/// <para>
	/// <b>The first write per subject and obligation class races with every other, so this is the ordinary
	/// path rather than an edge case.</b> The row carries nothing a later call could legitimately change,
	/// so a second record must insert nothing and must not throw: a throw here would fail a perfectly good
	/// personal-data write, and this ledger is on the write path and fails closed.
	/// </para>
	/// <para>
	/// RED input: insert unconditionally, or raise a duplicate-key error. The count assertion fails on the
	/// first, the call throws on the second.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_RecordingTheSameHandleTwice_ShouldBeANoOp()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_RecordingTheSameHandleTwice_ShouldBeANoOp),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so idempotent recording is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot enumerate the handles holding "
				+ "a subject's personal fields.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_RecordingTheSameHandleTwice_ShouldBeANoOp));

		var subject = NewSubjectHash();
		var handle = NewHandle();

		await ledger.RecordMintIntentAsync(handle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.RecordMintIntentAsync(handle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(handle, 0, CancellationToken.None).ConfigureAwait(false);

		var handles = await ledger.ListHandlesAsync(FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		if (handles is null || handles.Minted.Count != 1)
		{
			throw new TestFixtureAssertionException(
				$"Recording one handle twice left {handles?.Minted.Count.ToString(CultureInfo.InvariantCulture) ?? "null"} "
				+ "rows. The entry is keyed by the handle and is immutable once written, so a second record "
				+ "inserts nothing. A duplicate makes the erasure destroy one handle twice and report a "
				+ "coverage count it did not achieve; a throw would fail a perfectly good personal-data "
				+ "write, and the first write per subject and obligation class races with every other.");
		}
	}

	/// <summary>
	/// Verifies that re-recording one handle under a DIFFERENT owner is refused loudly, rather than silently
	/// keeping the first spelling.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the refusal and the survivor.</returns>
	/// <remarks>
	/// <para>
	/// <b>SAFETY, and it is the arm that binds the row to the HANDLE ALONE.</b> The idempotence arm records
	/// one handle under one owner twice, so it is satisfied by a store keyed on the whole triple — which
	/// would admit two rows for one handle under two owners, exactly what the handle-only primary key exists
	/// to forbid. This arm is what makes that keying observable through the interface.
	/// </para>
	/// <para>
	/// <b>Silently keeping the first spelling is worse than having no row.</b> The handle would be recorded
	/// while the enumeration for the owner whose data it actually holds returned nothing — so the erasure
	/// destroys what it found and certifies. A handle is derived from the owner and the subject, so a
	/// collision between two of them is a derivation defect or a hash collision, and both must be loud.
	/// </para>
	/// <para>
	/// RED input: use an unconditional insert-if-absent and drop the comparison. The refusal never happens.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_RerecordingAHandleUnderAnotherOwner_ShouldBeRefused()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_RerecordingAHandleUnderAnotherOwner_ShouldBeRefused),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so the disagreeing-enumeration-key refusal is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot enumerate the handles holding "
				+ "a subject's personal fields.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_RerecordingAHandleUnderAnotherOwner_ShouldBeRefused));

		var subject = NewSubjectHash();
		var handle = NewHandle();

		await ledger.RecordMintIntentAsync(handle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(handle, 0, CancellationToken.None).ConfigureAwait(false);

		var refused = false;
		try
		{
			await ledger.RecordMintIntentAsync(handle, SecondOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		}
		catch (InvalidOperationException)
		{
			refused = true;
		}

		if (!refused)
		{
			throw new TestFixtureAssertionException(
				"Re-recording one handle under a DIFFERENT owner was accepted. Either the store kept the "
				+ "first spelling silently -- leaving the handle unenumerable for the owner whose data it "
				+ "holds, so that owner's erasure destroys what it found and certifies -- or it admitted a "
				+ "second row for one handle, which the handle-only primary key forbids.");
		}

		// THE LIVENESS HALF: the refusal must not have destroyed the row that was already correct.
		var firstOwnersHandles = await ledger.ListHandlesAsync(FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		if (firstOwnersHandles is null || !firstOwnersHandles.Minted.Contains(handle))
		{
			throw new TestFixtureAssertionException(
				"The refused second record removed or altered the first owner's row. Rows are insert-only "
				+ "and permanent, so a refusal must leave the existing row exactly as it was -- otherwise "
				+ "the refusal itself is the omission from the enumeration.");
		}
	}

	/// <summary>
	/// Verifies that a subject with no recorded handles enumerates empty rather than failing.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the empty enumeration.</returns>
	/// <remarks>
	/// <para>
	/// <b>LIVENESS for the commonest case there is.</b> Most erasure requests name a subject who never had
	/// an annotated field written, and such a request must still reach a terminal state. An enumeration
	/// that threw on an unknown subject would make every one of those requests fail.
	/// </para>
	/// <para>
	/// The empty answer is NOT evidence that the subject's data was covered — it also describes a subject
	/// whose fields predate this ledger — and the contract says so. This arm binds only that the answer is
	/// empty rather than an error.
	/// </para>
	/// <para>
	/// RED input: throw, or return null, when no row matches.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_UnknownSubject_ShouldEnumerateEmpty()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_UnknownSubject_ShouldEnumerateEmpty),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so the empty enumeration for an unknown subject is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot enumerate the handles holding "
				+ "a subject's personal fields.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_UnknownSubject_ShouldEnumerateEmpty));

		var handles = await ledger.ListHandlesAsync(
			FirstOwnerId, NewSubjectHash(), CancellationToken.None).ConfigureAwait(false);

		if (handles is null || handles.Minted.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"A subject with no recorded handles did not enumerate empty. Most erasure requests name a "
				+ "subject who never had an annotated field written, and every one of those must still "
				+ "reach a terminal state -- so an unknown subject answers an empty list, never null and "
				+ "never an error.");
		}
	}

	/// <summary>
	/// Verifies that a handle whose key creation has NOT been confirmed is reported as PENDING and not as
	/// minted.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the pending state.</returns>
	/// <remarks>
	/// <para>
	/// <b>SAFETY, and it is the arm the concurrent-write property rests on.</b> A mint-ledger row is
	/// written BEFORE the key is created, so between those two moments a write is invisible to both
	/// observables an erasure has: the handle set has not changed since the erasure read it, and the key
	/// material reads absent because it genuinely is not there yet. That state is observationally
	/// identical to a writer that crashed between its row and its mint -- which is SAFE and correctly
	/// ignored -- and the two diverge only after the certificate is signed.
	/// </para>
	/// <para>
	/// So no re-reading of the handle set and no number of material probes can separate them. The row has
	/// to say which side of the mint it is on, and this arm is what binds that it does. A store that
	/// reports a pending row as minted lets an erasure sign a clean completion over personal data that is
	/// about to become readable.
	/// </para>
	/// <para>
	/// RED input: mark a row minted on insert, or report the pending set as empty, or fold both sets into
	/// one. Any of the three makes a pending row indistinguishable from a confirmed one, which is the
	/// whole defect.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_AnUnconfirmedHandle_ShouldBeReportedAsPending()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_AnUnconfirmedHandle_ShouldBeReportedAsPending),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so the pending state of an unconfirmed mint is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one: without it an erasure cannot tell a write in flight from a write "
				+ "that was abandoned.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_AnUnconfirmedHandle_ShouldBeReportedAsPending));

		var subject = NewSubjectHash();
		var pendingHandle = NewHandle();
		var confirmedHandle = NewHandle();

		await ledger.RecordMintIntentAsync(pendingHandle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.RecordMintIntentAsync(confirmedHandle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		// Only one of the two is confirmed, so the arm binds the SPLIT rather than merely that both sets
		// are populated -- a store that put every row in one set would otherwise pass.
		await ledger.MarkMintedAsync(confirmedHandle, 0, CancellationToken.None).ConfigureAwait(false);

		var snapshot = await ledger.ListHandlesAsync(
			FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		if (snapshot is null)
		{
			throw new TestFixtureAssertionException(
				"The enumeration returned null. A conforming store answers with a snapshot, always.");
		}

		if (!snapshot.PendingMint.Contains(pendingHandle, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A handle recorded but never confirmed was NOT reported as pending. The row is written "
				+ "before the key is created, so an unconfirmed row is the only evidence that a write is "
				+ "in flight -- and an erasure that cannot see it signs a clean completion over personal "
				+ "data that is about to become readable.");
		}

		if (snapshot.Minted.Contains(pendingHandle, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A handle recorded but never confirmed was reported as MINTED. That is the catastrophic "
				+ "direction: an erasure reads the minted set as the set it must cover, destroys it, and "
				+ "certifies -- while the key behind this handle is still about to be created.");
		}

		if (!snapshot.Minted.Contains(confirmedHandle, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A handle whose mint WAS confirmed is missing from the minted set. Without it the erasure "
				+ "does not destroy a handle that genuinely holds this subject's personal data.");
		}

		if (snapshot.PendingMint.Contains(confirmedHandle, StringComparer.Ordinal))
		{
			throw new TestFixtureAssertionException(
				"A confirmed handle is still reported as pending. Confirming a mint must move the row, or "
				+ "every erasure for this subject reports a concurrent write forever and never completes.");
		}
	}

	/// <summary>
	/// Verifies that confirming a mint is idempotent and that confirming a handle with no row is refused.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted both.</returns>
	/// <remarks>
	/// <para>
	/// <b>The idempotence half is LIVENESS:</b> the confirmation is fail-open and therefore retried, so a
	/// second confirmation must be a no-op rather than an error. The refusal half is SAFETY: the row is
	/// written before the key, always, so confirming a handle with NO row means the caller skipped the
	/// intent step -- and a key may then exist at a handle no erasure can enumerate. Inserting a row at
	/// that point would paper over it and would have no owner or subject to record.
	/// </para>
	/// <para>
	/// RED input: throw on the second confirmation, or silently insert a row when none exists.
	/// </para>
	/// </remarks>
	public virtual async Task MintLedger_ConfirmingAMint_ShouldBeIdempotentAndRefuseAnAbsentRow()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var ledger = TryGetMintLedger(store);
		if (ledger is null)
		{
			SkipArm(
				nameof(MintLedger_ConfirmingAMint_ShouldBeIdempotentAndRefuseAnAbsentRow),
				capability: typeof(IKeyMintLedger),
				"this store does not supply a mint ledger, so the idempotence of a mint confirmation is UNVERIFIED for this store. A conforming erasure "
				+ "store must supply one.");
			return;
		}

		RecordArmExecuted(nameof(MintLedger_ConfirmingAMint_ShouldBeIdempotentAndRefuseAnAbsentRow));

		var subject = NewSubjectHash();
		var handle = NewHandle();

		await ledger.RecordMintIntentAsync(handle, FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(handle, 0, CancellationToken.None).ConfigureAwait(false);
		await ledger.MarkMintedAsync(handle, 0, CancellationToken.None).ConfigureAwait(false);

		var snapshot = await ledger.ListHandlesAsync(
			FirstOwnerId, subject, CancellationToken.None).ConfigureAwait(false);

		if (snapshot.Minted.Count != 1 || snapshot.PendingMint.Count != 0)
		{
			throw new TestFixtureAssertionException(
				"Confirming one mint twice did not leave exactly one minted row and no pending row. A "
				+ "write for the same subject confirms the same handle again, so a second confirmation "
				+ "must be a no-op.");
		}

		var refused = false;

		try
		{
			await ledger.MarkMintedAsync(NewHandle(), 0, CancellationToken.None).ConfigureAwait(false);
		}
		catch (InvalidOperationException)
		{
			refused = true;
		}

		if (!refused)
		{
			throw new TestFixtureAssertionException(
				"Confirming a mint for a handle with NO row was accepted. The row is written before the "
				+ "key, always, so its absence means the intent step was skipped -- and a key may exist at "
				+ "a handle no erasure can enumerate. Accepting it silently loses the only signal that "
				+ "happened.");
		}
	}

	/// <summary>
	/// Produces a handle value unique to this arm, shaped like the digest the derivation actually produces.
	/// </summary>
	/// <remarks>
	/// Unique per call so the arms share a store without colliding, and <b>81 characters</b> because that is
	/// the real maximum the shipped derivation produces — a 64-character digest, a separator, and a
	/// 16-character obligation-class discriminator. A 64-character fixture would leave a store whose column
	/// is too narrow for a RETAINED handle passing here and failing in a consumer's deployment, on the write
	/// path, fail-closed.
	/// </remarks>
	private static string NewHandle() =>
		Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") + "-" + Guid.NewGuid().ToString("N")[..16];

	/// <summary>
	/// Produces a data-subject pseudonymisation token unique to this arm.
	/// </summary>
	private static string NewSubjectHash() => "conformance-subject-" + Guid.NewGuid().ToString("N");

	/// <inheritdoc cref="RecordCompletionAsync_ShouldMarkCompleted"/>
	public virtual async Task RecordCompletionAsync_NonExistent_ShouldThrowKeyNotFoundException()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var nonExistentId = GenerateRequestId();
		var certificateId = Guid.NewGuid();

		try
		{
			await store.RecordCompletionAsync(
				nonExistentId,
				keysDeleted: 0,
				recordsAffected: 0,
				certificateId,
				// Any identity: there is no row to carry one, and "no such request" must be reported
				// ahead of any claim comparison -- a caller has to tell it from a lost claim.
				"an-identity-no-request-carries",
				CancellationToken.None).ConfigureAwait(false);

			throw new TestFixtureAssertionException(
				"Expected KeyNotFoundException for non-existent RequestId but no exception was thrown");
		}
		catch (KeyNotFoundException)
		{
			// Expected
		}
	}

	#endregion

	#region Cancellation Tests (STATE MACHINE)

	/// <summary>
	/// Verifies that RecordCancellationAsync succeeds for Scheduled status.
	/// </summary>
	public virtual async Task RecordCancellationAsync_Scheduled_ShouldCancel()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DateTimeOffset.UtcNow.AddDays(7);

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		// Initial status is Scheduled
		var cancelled = await store.RecordCancellationAsync(
			request.RequestId,
			reason: "User requested cancellation",
			cancelledBy: "admin",
			CancellationToken.None).ConfigureAwait(false);

		if (!cancelled)
		{
			throw new TestFixtureAssertionException(
				"RecordCancellationAsync should return true for Scheduled request");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null)
		{
			throw new TestFixtureAssertionException(
				"Request should be found after cancellation");
		}

		if (status.Status != ErasureRequestStatus.Cancelled)
		{
			throw new TestFixtureAssertionException(
				$"Status should be Cancelled. Actual: {status.Status}");
		}

		if (status.CancellationReason != "User requested cancellation")
		{
			throw new TestFixtureAssertionException(
				$"CancellationReason mismatch. Expected: 'User requested cancellation', Actual: '{status.CancellationReason}'");
		}

		if (status.CancelledBy != "admin")
		{
			throw new TestFixtureAssertionException(
				$"CancelledBy mismatch. Expected: 'admin', Actual: '{status.CancelledBy}'");
		}

		if (status.CancelledAt is null)
		{
			throw new TestFixtureAssertionException(
				"CancelledAt should be set after cancellation");
		}
	}

	/// <summary>
	/// Verifies that RecordCancellationAsync succeeds for Pending status.
	/// </summary>
	public virtual async Task RecordCancellationAsync_Pending_ShouldCancel()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DateTimeOffset.UtcNow.AddDays(7);

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		// Change status to Pending first (SaveRequest sets Scheduled), and ASSERT it: a refused
		// precondition leaves the request Scheduled, which is also cancellable, so the arm would pass
		// while testing a state it did not mean to construct.
		if (await store.UpdateStatusAsync(
				request.RequestId,
				ErasureRequestStatus.Pending,
				expectedStatus: null,
				null,
				claimIdentity: null,
				CancellationToken.None).ConfigureAwait(false) != ErasureWriteOutcome.Applied)
		{
			throw new TestFixtureAssertionException(
				"Moving a freshly saved request to Pending must be applied; this arm tests cancellation "
				+ "FROM Pending and cannot construct that state otherwise.");
		}

		var cancelled = await store.RecordCancellationAsync(
			request.RequestId,
			reason: "Pending cancellation",
			cancelledBy: "admin",
			CancellationToken.None).ConfigureAwait(false);

		if (!cancelled)
		{
			throw new TestFixtureAssertionException(
				"RecordCancellationAsync should return true for Pending request");
		}

		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null || status.Status != ErasureRequestStatus.Cancelled)
		{
			throw new TestFixtureAssertionException(
				"Status should be Cancelled for Pending request after cancellation");
		}
	}

	/// <summary>
	/// Verifies that RecordCancellationAsync returns false for InProgress status (STATE MACHINE).
	/// </summary>
	public virtual async Task RecordCancellationAsync_InProgress_ShouldReturnFalse()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var request = CreateErasureRequest();
		var scheduledTime = DueForExecution;

		await store.SaveRequestAsync(request, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		// Take execution custody, which is the only way production reaches the claimed state
		_ = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

		// Attempt to cancel - should fail (state machine)
		var cancelled = await store.RecordCancellationAsync(
			request.RequestId,
			reason: "Should fail",
			cancelledBy: "admin",
			CancellationToken.None).ConfigureAwait(false);

		if (cancelled)
		{
			throw new TestFixtureAssertionException(
				"RecordCancellationAsync should return false for InProgress request (STATE MACHINE)");
		}

		// Status should remain InProgress
		var status = await store.GetStatusAsync(request.RequestId, CancellationToken.None).ConfigureAwait(false);

		if (status is null || status.Status != ErasureRequestStatus.InProgress)
		{
			throw new TestFixtureAssertionException(
				"Status should remain InProgress after failed cancellation attempt");
		}
	}

	/// <summary>
	/// Verifies that RecordCancellationAsync returns false for non-existent request.
	/// </summary>
	public virtual async Task RecordCancellationAsync_NonExistent_ShouldReturnFalse()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var nonExistentId = GenerateRequestId();

		var cancelled = await store.RecordCancellationAsync(
			nonExistentId,
			reason: "Test",
			cancelledBy: "admin",
			CancellationToken.None).ConfigureAwait(false);

		if (cancelled)
		{
			throw new TestFixtureAssertionException(
				"RecordCancellationAsync should return false for non-existent RequestId");
		}
	}

	#endregion

	#region Scheduled Query Tests

	/// <summary>
	/// Verifies that GetScheduledRequestsAsync returns due requests.
	/// </summary>
	public virtual async Task GetScheduledRequestsAsync_ShouldReturnDueRequests()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		// Request that is due (scheduled time in the past)
		var dueRequest = CreateErasureRequest();
		await store.SaveRequestAsync(dueRequest, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None).ConfigureAwait(false);

		// Request that is not due (scheduled time in the future)
		var futureRequest = CreateErasureRequest();
		await store.SaveRequestAsync(futureRequest, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);

		var scheduled = await GetQueryStore(store).GetScheduledRequestsAsync(100, CancellationToken.None).ConfigureAwait(false);

		if (!scheduled.Any(r => r.RequestId == dueRequest.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Due request should be returned by GetScheduledRequestsAsync");
		}

		if (scheduled.Any(r => r.RequestId == futureRequest.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Future request should NOT be returned by GetScheduledRequestsAsync");
		}
	}

	/// <summary>
	/// Verifies that GetScheduledRequestsAsync orders by scheduled time.
	/// </summary>
	public virtual async Task GetScheduledRequestsAsync_ShouldOrderByScheduledTime()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		// Create requests with different scheduled times (all in the past)
		var laterRequest = CreateErasureRequest();
		await store.SaveRequestAsync(laterRequest, DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None).ConfigureAwait(false);

		var earlierRequest = CreateErasureRequest();
		await store.SaveRequestAsync(earlierRequest, DateTimeOffset.UtcNow.AddMinutes(-10), CancellationToken.None).ConfigureAwait(false);

		var scheduled = await GetQueryStore(store).GetScheduledRequestsAsync(100, CancellationToken.None).ConfigureAwait(false);

		if (scheduled.Count < 2)
		{
			throw new TestFixtureAssertionException(
				$"Expected at least 2 scheduled requests, got {scheduled.Count}");
		}

		// Earlier request should appear before later request (ordered by ScheduledExecutionAt ascending)
		var earlierIndex = -1;
		var laterIndex = -1;

		for (var i = 0; i < scheduled.Count; i++)
		{
			if (scheduled[i].RequestId == earlierRequest.RequestId)
			{
				earlierIndex = i;
			}

			if (scheduled[i].RequestId == laterRequest.RequestId)
			{
				laterIndex = i;
			}
		}

		if (earlierIndex < 0 || laterIndex < 0)
		{
			throw new TestFixtureAssertionException(
				"Both requests should be in the result");
		}

		if (earlierIndex > laterIndex)
		{
			throw new TestFixtureAssertionException(
				"Earlier request should appear before later request (ordered by ScheduledExecutionAt)");
		}
	}

	#endregion

	#region List Query Tests

	/// <summary>
	/// Verifies that ListRequestsAsync filters by status.
	/// </summary>
	public virtual async Task ListRequestsAsync_WithStatusFilter_ShouldFilterByStatus()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		var scheduledRequest = CreateErasureRequest();
		await store.SaveRequestAsync(scheduledRequest, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var completedRequest = CreateErasureRequest();
		await store.SaveRequestAsync(completedRequest, DueForExecution, CancellationToken.None).ConfigureAwait(false);

		var completedClaim = await store.ClaimForExecutionAsync(
				completedRequest.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
			.ConfigureAwait(false);

		await store.RecordCompletionAsync(completedRequest.RequestId, 0, 0, Guid.NewGuid(), completedClaim.ClaimIdentity!, CancellationToken.None).ConfigureAwait(false);

		var results = await GetQueryStore(store).ListRequestsAsync(
			status: ErasureRequestStatus.Completed,
			tenantId: null,
			fromDate: null,
			toDate: null,
			pageNumber: 1,
			pageSize: 100,
			CancellationToken.None).ConfigureAwait(false);

		if (!results.Any(r => r.RequestId == completedRequest.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Completed request should be returned when filtering by Completed status");
		}

		if (results.Any(r => r.RequestId == scheduledRequest.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Scheduled request should NOT be returned when filtering by Completed status");
		}
	}

	/// <summary>
	/// Verifies that a supplied tenant filter narrows the result: it is neither ignored nor inverted.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted both halves.</returns>
	/// <remarks>
	/// <para>
	/// <b>The request names no tenant, deliberately, and this arm previously named two.</b> A request's
	/// owning tenant is resolved by the host and a request naming a different one is refused, so the
	/// earlier shape of this arm — two requests carrying two caller-supplied tenants — asserted a
	/// behaviour that no correct store can produce. It certified, as a published requirement, the very
	/// defect that let an erasure destroy a key the write path never minted and still report completion.
	/// A store that passes the old shape has that defect; a correct store failed our own kit.
	/// </para>
	/// <para>
	/// So the owner is read back from the store rather than assumed. This arm then asserts the two halves
	/// that make the argument load-bearing: naming the recorded owner still returns the row, and naming
	/// any other tenant returns nothing. The first half is what fails against a store that returns the
	/// empty set to everybody; the second is what fails against a store that drops the argument, or
	/// inverts it. Neither half can be satisfied by the other.
	/// </para>
	/// <para>
	/// <b>Scope — what this arm does NOT establish.</b> It uses one row, so it cannot see a filter that
	/// matches too widely across rows: prefix matching, or a comparison that folds case. Those are
	/// covered by <see cref="ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest"/> and
	/// <see cref="ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding"/>, both of which
	/// need <see cref="BeginOwnerScope"/> and report a skip when a suite cannot supply it.
	/// </para>
	/// </remarks>
	public virtual async Task ListRequestsAsync_WithTenantFilter_ShouldFilterByTenant()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		var request = CreateErasureRequest();
		await store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);

		var owner = await RecordedOwnerAsync(store, request.RequestId).ConfigureAwait(false);

		if (string.Equals(owner, ForeignTenant, StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"This suite's store resolved '{owner}' as its owner, which is the value this arm uses as the "
				+ "tenant it must NOT match. Override CreateStore to resolve a different tenant; with these "
				+ "two equal, the arm's safety half would be asserting that a tenant does not match itself.");
		}

		// LIVENESS. Without this half the safety assertion below is satisfied by a store that returns the
		// empty set to every caller, which is the cheapest way to never return another tenant's row.
		var byOwner = await ListByTenantAsync(store, owner).ConfigureAwait(false);
		if (!byOwner.Any(r => r.RequestId == request.RequestId))
		{
			throw new TestFixtureAssertionException(
				$"A request whose recorded owner is '{owner}' must be returned when listing is filtered by "
				+ $"'{owner}'. A supplied tenant filter narrows the result; it must not exclude the rows that "
				+ "own it, or no caller can list their own erasure requests.");
		}

		// SAFETY. Fails against a store that ignores the argument (the row comes back for any tenant) and
		// against one that inverts it (the row comes back for every tenant except its owner).
		var byForeignTenant = await ListByTenantAsync(store, ForeignTenant).ConfigureAwait(false);
		if (byForeignTenant.Any(r => r.RequestId == request.RequestId))
		{
			throw new TestFixtureAssertionException(
				$"A request whose recorded owner is '{owner}' must NOT be returned when listing is filtered "
				+ $"by '{ForeignTenant}'. A supplied tenant filter that is ignored, or applied as an "
				+ "inequality, hands one tenant's erasure requests to another.");
		}
	}

	/// <summary>
	/// Verifies that a request owned by one tenant never reaches a listing made for another.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted both halves, or reported a skip.</returns>
	/// <remarks>
	/// <para>
	/// <b>This is the isolation property the tenant filter exists for, and it needs two owners.</b> The
	/// owner decides which per-subject key protects a data subject's fields, so a listing that returned
	/// another owner's request would offer an operator a request whose execution destroys a key in a
	/// partition they do not hold. One row cannot establish it: a filter that matches too widely — by
	/// prefix, or by folding a distinction — looks correct until a second owner exists to be matched
	/// wrongly.
	/// </para>
	/// <para>
	/// The two owners are chosen so that the first is a strict PREFIX of the second. Filtering by the
	/// shorter one then fails against a store that matches by prefix or by "starts with", which an
	/// equality comparison and this arm agree must return one row rather than two.
	/// </para>
	/// <para>
	/// <b>Scope — what this arm does NOT establish.</b> It lists from inside the first owner's own scope,
	/// so that it works against a store that applies an ambient tenant term as well as the argument. On
	/// such a store the exclusion may be the ambient term's work rather than the argument's; the argument
	/// itself is bound by <see cref="ListRequestsAsync_WithTenantFilter_ShouldFilterByTenant"/>, which
	/// runs for every suite. Read the two together: this arm establishes the isolation property, that one
	/// establishes that the argument is what carries it.
	/// </para>
	/// </remarks>
	public virtual async Task ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		using var firstScope = BeginOwnerScope(FirstOwner);
		if (firstScope is null)
		{
			SkipArm(
				nameof(ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest),
				capability: null,
				"the suite does not override BeginOwnerScope, so this store resolves no named tenant and two "
				+ "requests under two owners cannot be created. Cross-owner list isolation is UNVERIFIED for "
				+ "this store.");
			return;
		}

		RecordArmExecuted(nameof(ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest));

		var firstRequest = CreateErasureRequest();
		await store.SaveRequestAsync(firstRequest, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);
		var firstOwner = await RecordedOwnerAsync(store, firstRequest.RequestId).ConfigureAwait(false);

		Guid secondRequestId;
		string secondOwner;
		using (var secondScope = BeginOwnerScope(SecondOwner))
		{
			if (secondScope is null)
			{
				throw new TestFixtureAssertionException(
					"BeginOwnerScope returned a scope for one tenant and null for another. It must either "
					+ "support every tenant it is asked for or none, or the arms cannot tell an unsupported "
					+ "suite from a partially wired one.");
			}

			var secondRequest = CreateErasureRequest();
			await store.SaveRequestAsync(secondRequest, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);
			secondRequestId = secondRequest.RequestId;
			secondOwner = await RecordedOwnerAsync(store, secondRequest.RequestId).ConfigureAwait(false);
		}

		// The fixture's own precondition, asserted rather than assumed: a scope that did not change the
		// recorded owner would make both assertions below pass while measuring one tenant twice.
		if (string.Equals(firstOwner, secondOwner, StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"Two saves made under two different owner scopes both recorded '{firstOwner}'. Either the "
				+ "store does not resolve its owner from the scope BeginOwnerScope establishes, or it takes "
				+ "the owner from somewhere the scope does not reach. Until they differ this arm compares a "
				+ "tenant with itself.");
		}

		var forFirstOwner = await ListByTenantAsync(store, firstOwner).ConfigureAwait(false);

		// LIVENESS: the owner's own request is still reachable. A store that returned nothing would satisfy
		// the isolation assertion below and serve no caller at all.
		if (!forFirstOwner.Any(r => r.RequestId == firstRequest.RequestId))
		{
			throw new TestFixtureAssertionException(
				$"A listing filtered by '{firstOwner}' must return that owner's own request.");
		}

		// SAFETY: the other owner's request is not reachable. Fails against a prefix or "starts with" match,
		// and against any comparison that treats the two owners as one.
		if (forFirstOwner.Any(r => r.RequestId == secondRequestId))
		{
			throw new TestFixtureAssertionException(
				$"A listing filtered by '{firstOwner}' returned a request owned by '{secondOwner}'. The owner "
				+ "decides which per-subject key an erasure destroys, so a cross-owner listing offers an "
				+ "operator a request whose execution reaches a partition they do not hold. Note that "
				+ $"'{firstOwner}' is a prefix of '{secondOwner}': a filter applied as a prefix or "
				+ "\"starts with\" match, rather than as equality, fails here and passes a single-row check.");
		}
	}

	/// <summary>
	/// Verifies that the tenant filter compares ordinally: it folds neither case nor surrounding padding.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted every probe, or reported a skip.</returns>
	/// <remarks>
	/// <para>
	/// <b>Two tenant identifiers that differ only in case are two tenants.</b> The per-subject key handle
	/// is derived from the owner term, so a comparison that folded case would let a listing for one tenant
	/// return a request owned by another — and the key that request's execution destroys belongs to the
	/// other. The same holds for surrounding whitespace: a padded identifier is not the identifier.
	/// </para>
	/// <para>
	/// <b>This is a database-configuration trap as much as a code one, which is why it is a conformance
	/// arm rather than a unit test.</b> A store whose comparison is delegated to a database compares under
	/// that column's collation. A case-insensitive or otherwise non-deterministic collation folds the two
	/// identifiers inside the engine, with correct-looking code above it, so the divergence appears only
	/// on the deployment that configured it that way. Pin a binary or deterministic collation on the
	/// column that holds the owner, and this arm will tell you whether you did.
	/// </para>
	/// </remarks>
	public virtual async Task ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		using var scope = BeginOwnerScope(MixedCaseOwner);
		if (scope is null)
		{
			SkipArm(
				nameof(ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding),
				capability: null,
				"the suite does not override BeginOwnerScope, so this store resolves no named tenant and no "
				+ "owner with a case distinction can be recorded. Ordinal comparison of the tenant filter is "
				+ "UNVERIFIED for this store.");
			return;
		}

		RecordArmExecuted(nameof(ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding));

		var request = CreateErasureRequest();
		await store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);
		var owner = await RecordedOwnerAsync(store, request.RequestId).ConfigureAwait(false);

		if (string.Equals(owner, owner.ToUpperInvariant(), StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"The store recorded '{owner}' as the owner, which carries no case distinction, so the case "
				+ "probe below cannot discriminate. BeginOwnerScope must establish the tenant it is given "
				+ "rather than canonicalising it.");
		}

		// LIVENESS first: the exact term matches. Every probe below asserts a NON-match, and all of them are
		// satisfied by a store that matches nothing.
		var exact = await ListByTenantAsync(store, owner).ConfigureAwait(false);
		if (!exact.Any(r => r.RequestId == request.RequestId))
		{
			throw new TestFixtureAssertionException(
				$"A listing filtered by the exact recorded owner '{owner}' must return its request.");
		}

		// TRAILING-ONLY PADDING IS A SEPARATE PROBE AND IT IS THE ONE THAT BITES. SQL Server follows the
		// ANSI rule that TRAILING blanks are insignificant in a character comparison, and says nothing
		// about leading ones -- so the both-sides probe below differs for a reason the server honours
		// anyway (the leading space) and passes without ever testing the dangerous case. A store can
		// therefore fold a trailing space and satisfy this arm. Measured on real SQL Server.
		foreach (var probe in new[] { owner.ToUpperInvariant(), $" {owner} ", $"{owner} " })
		{
			if (string.Equals(probe, owner, StringComparison.Ordinal))
			{
				continue;
			}

			var results = await ListByTenantAsync(store, probe).ConfigureAwait(false);
			if (results.Any(r => r.RequestId == request.RequestId))
			{
				throw new TestFixtureAssertionException(
					$"A listing filtered by '{probe}' returned a request owned by '{owner}'. These are two "
					+ "different tenants: the owner term is composed into the per-subject key handle exactly "
					+ "as stored, so folding case or padding here hands one tenant's erasure requests to "
					+ "another. If the comparison runs in a database, check the collation on the column "
					+ "holding the owner.");
			}
		}
	}

	/// <summary>
	/// Verifies that ListRequestsAsync filters by date range.
	/// </summary>
	public virtual async Task ListRequestsAsync_WithDateRange_ShouldFilterByDates()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var now = DateTimeOffset.UtcNow;

		var oldRequest = CreateErasureRequest();
		// Create request with older RequestedAt by manipulating the test data
		var oldRequestData = new ErasureRequest
		{
			RequestId = GenerateRequestId(),
			DataSubjectId = $"user-{Guid.NewGuid():N}",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.DataSubjectRequest,
			RequestedBy = "test-admin",
			RequestedAt = now.AddDays(-10)
		};
		await store.SaveRequestAsync(oldRequestData, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);

		var recentRequest = CreateErasureRequest();
		await store.SaveRequestAsync(recentRequest, DateTimeOffset.UtcNow.AddDays(7), CancellationToken.None).ConfigureAwait(false);

		var results = await GetQueryStore(store).ListRequestsAsync(
			status: null,
			tenantId: null,
			fromDate: now.AddDays(-1),
			toDate: now.AddDays(1),
			pageNumber: 1,
			pageSize: 100,
			CancellationToken.None).ConfigureAwait(false);

		if (!results.Any(r => r.RequestId == recentRequest.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Recent request should be returned within date range");
		}

		if (results.Any(r => r.RequestId == oldRequestData.RequestId))
		{
			throw new TestFixtureAssertionException(
				"Old request should NOT be returned outside date range");
		}
	}

	/// <summary>
	/// Verifies that the page window is taken over the FILTERED and ORDERED set, not over an unfiltered page
	/// that is then filtered.
	/// </summary>
	/// <returns>A task that completes when the arm has asserted the window's extent.</returns>
	/// <remarks>
	/// <para>
	/// <b>The page size is the arm.</b> It must be strictly less than the number of non-matching rows that
	/// sort ahead of the first matching row — here 2 against 3 — or a store that applies its page window
	/// BEFORE the filter still returns the matching rows by coincidence and the arm proves nothing. Seeding
	/// many rows against a large page size is the same vacuity in a larger costume.
	/// </para>
	/// <para>
	/// A store that pages first and filters second loses matching rows silently: it returns a well-formed,
	/// short page and no error, and only once the matching set exceeds one page. Nothing outside the store
	/// can detect it, which is why the property is asserted here rather than left to each provider.
	/// </para>
	/// <para>
	/// <b>Each assertion kills a different wrong implementation.</b> That both matches appear kills
	/// page-then-filter; that the count does not exceed the page size kills a store that ignores paging and
	/// returns the whole filtered set, which would satisfy the first assertion for free; that the second
	/// page is empty and disjoint kills an offset computed over the unfiltered set; and the ordering check
	/// keeps ORDER BY ahead of the window rather than after it.
	/// </para>
	/// <para>
	/// <b>Explicit, distinct <see cref="ErasureRequest.RequestedAt"/> values are load-bearing.</b> Rows
	/// created in a loop can share an instant, leaving the descending order unspecified between them, and
	/// the arm would then flake or pass by luck.
	/// </para>
	/// </remarks>
	public virtual async Task ListRequestsAsync_WhenTheFilteredSetExceedsOnePage_ShouldPageOverTheFilteredSet()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var now = DateTimeOffset.UtcNow;
		const int PageSize = 2;

		// Three NON-matching rows, newest. These fill page 1 of a store that pages before it filters.
		for (var minutesAgo = 0; minutesAgo < 3; minutesAgo++)
		{
			await store.SaveRequestAsync(
					SeedRequestAt(now.AddMinutes(-minutesAgo)), DueForExecution, CancellationToken.None)
				.ConfigureAwait(false);
		}

		// Two MATCHING rows, oldest. These are invisible to a store that pages before it filters.
		var newerMatch = SeedRequestAt(now.AddMinutes(-10));
		var olderMatch = SeedRequestAt(now.AddMinutes(-11));
		foreach (var match in new[] { newerMatch, olderMatch })
		{
			await store.SaveRequestAsync(match, DueForExecution, CancellationToken.None).ConfigureAwait(false);
			var claim = await store.ClaimForExecutionAsync(
					match.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None)
				.ConfigureAwait(false);
			await store.RecordCompletionAsync(
					match.RequestId, 0, 0, Guid.NewGuid(), claim.ClaimIdentity!, CancellationToken.None)
				.ConfigureAwait(false);
		}

		var firstPage = await ListCompletedPageAsync(store, pageNumber: 1, PageSize).ConfigureAwait(false);

		// (1) Kills page-then-filter: that store's page 1 holds the three newest rows, none of them Completed.
		foreach (var expected in new[] { newerMatch.RequestId, olderMatch.RequestId })
		{
			if (!firstPage.Any(r => r.RequestId == expected))
			{
				throw new TestFixtureAssertionException(
					"ListRequestsAsync must draw its page from the FILTERED set. This store returned a page "
					+ "that omits a matching request while three non-matching requests sort ahead of it, "
					+ "which is what a store does when it applies the page window before the filter. A "
					+ "consumer loses matching rows silently once the matching set exceeds one page.");
			}
		}

		// (2) Kills a store that ignores pageSize and returns the whole filtered set — without this,
		// assertion (1) is satisfied for free and proves nothing about the window.
		if (firstPage.Count > PageSize)
		{
			throw new TestFixtureAssertionException(
				$"ListRequestsAsync returned {firstPage.Count} requests for a pageSize of {PageSize}. The "
				+ "page window must bound the result, otherwise the filtered-set assertion above holds "
				+ "trivially for a store that performs no paging at all.");
		}

		// (3) Kills an offset computed over the unfiltered ordered set: the second page of a two-row
		// filtered set is empty, and the two pages must not overlap.
		var secondPage = await ListCompletedPageAsync(store, pageNumber: 2, PageSize).ConfigureAwait(false);
		if (secondPage.Count != 0)
		{
			throw new TestFixtureAssertionException(
				$"Page 2 of a filtered set holding {PageSize} requests must be empty, but this store "
				+ "returned " + secondPage.Count.ToString(CultureInfo.InvariantCulture) + ". The offset is "
				+ "being computed over the unfiltered set.");
		}

		// (4) Keeps ORDER BY ahead of the window rather than after it.
		if (firstPage.Count == PageSize
			&& firstPage[0].RequestId != newerMatch.RequestId)
		{
			throw new TestFixtureAssertionException(
				"ListRequestsAsync must order by RequestedAt descending BEFORE taking the page window. This "
				+ "store returned the older of two matching requests first, so the page is a window over an "
				+ "unordered set and its contents depend on the store's physical row order.");
		}

		ErasureRequest SeedRequestAt(DateTimeOffset requestedAt) => new()
		{
			RequestId = GenerateRequestId(),
			DataSubjectId = $"user-{Guid.NewGuid():N}",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.DataSubjectRequest,
			RequestedBy = "test-admin",
			RequestedAt = requestedAt
		};
	}

	private static Task<IReadOnlyList<ErasureStatus>> ListCompletedPageAsync(
		IErasureStore store,
		int pageNumber,
		int pageSize) =>
		GetQueryStore(store).ListRequestsAsync(
			status: ErasureRequestStatus.Completed,
			tenantId: null,
			fromDate: null,
			toDate: null,
			pageNumber: pageNumber,
			pageSize: pageSize,
			CancellationToken.None);

	#endregion

	#region Certificate Tests

	/// <summary>
	/// Verifies that SaveCertificateAsync persists the certificate.
	/// </summary>
	public virtual async Task SaveCertificateAsync_ShouldPersistCertificate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var certificate = CreateErasureCertificate();

		await GetCertificateStore(store).SaveCertificateAsync(certificate, CancellationToken.None).ConfigureAwait(false);

		var retrieved = await GetCertificateStore(store).GetCertificateByIdAsync(certificate.Payload.CertificateId, CancellationToken.None).ConfigureAwait(false);

		if (retrieved is null)
		{
			throw new TestFixtureAssertionException(
				$"Certificate with CertificateId {certificate.Payload.CertificateId} was not found after SaveCertificateAsync");
		}

		if (retrieved.Payload.CertificateId != certificate.Payload.CertificateId)
		{
			throw new TestFixtureAssertionException(
				$"CertificateId mismatch. Expected: {certificate.Payload.CertificateId}, Actual: {retrieved.Payload.CertificateId}");
		}

		if (retrieved.Payload.RequestId != certificate.Payload.RequestId)
		{
			throw new TestFixtureAssertionException(
				$"RequestId mismatch. Expected: {certificate.Payload.RequestId}, Actual: {retrieved.Payload.RequestId}");
		}
	}

	/// <summary>
	/// Verifies that SaveCertificateAsync throws <see cref="DuplicateErasureCertificateException"/> for a
	/// duplicate certificate ID — and that a first save of a fresh ID still stores a retrievable certificate.
	/// </summary>
	/// <remarks>
	/// Paired for the same reason as the request arm: a store that refuses every certificate satisfies
	/// "a duplicate throws" and issues no attestation at all.
	/// </remarks>
	public virtual async Task SaveCertificateAsync_DuplicateId_ShouldThrowDuplicateErasureCertificateException()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var certificateId = Guid.NewGuid();
		var cert1 = CreateErasureCertificate(certificateId: certificateId);
		var cert2 = CreateErasureCertificate(certificateId: certificateId, requestId: Guid.NewGuid());

		// LIVENESS: the first certificate must persist and be readable back by its own id.
		await GetCertificateStore(store).SaveCertificateAsync(cert1, CancellationToken.None).ConfigureAwait(false);

		var stored = await GetCertificateStore(store)
			.GetCertificateByIdAsync(certificateId, CancellationToken.None).ConfigureAwait(false);
		if (stored is null)
		{
			throw new TestFixtureAssertionException(
				$"A first save of a fresh CertificateId {certificateId} must store a retrievable "
				+ "certificate. The duplicate assertion below is vacuous against a store that accepts nothing.");
		}

		// SAFETY: the re-issue must fail with the type that means "already issued" and nothing else.
		try
		{
			await GetCertificateStore(store).SaveCertificateAsync(cert2, CancellationToken.None).ConfigureAwait(false);
			throw new TestFixtureAssertionException(
				"Expected DuplicateErasureCertificateException for duplicate CertificateId but no exception was thrown");
		}
		catch (DuplicateErasureCertificateException)
		{
			// Expected
		}
	}

	/// <summary>
	/// Verifies that a request holding TWO certificates still resolves by request id, and resolves to the
	/// newest one.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This arm exists because its absence let a P0 ship.</b> The certificates table keys uniqueness on
	/// CertificateId and indexes RequestId NON-uniquely, while both SQL providers read the per-request
	/// certificate with a SINGLE-row query. The moment a request held two certificates, that read threw
	/// InvalidOperationException on every subsequent call, permanently — two signed documents stored and
	/// neither retrievable by the lookup a consumer uses.
	/// </para>
	/// <para>
	/// <b>Two certificates for one request is reachable and legitimate</b>, which is why the fix is a total
	/// ordered read rather than a unique constraint: the partial-completion branch issues one certificate and
	/// the completion branch issues another, so a request that partially completes and later completes holds
	/// both. Forbidding the second would destroy evidence; the lookup simply has to say which is current.
	/// </para>
	/// <para>
	/// <b>RED inputs, both of which this arm detects.</b> Change the per-request read back to a single-row
	/// query and it fails with InvalidOperationException rather than an assertion. Remove the ORDER BY and it
	/// fails the newest-wins assertion — which is why the OLDER certificate is saved FIRST here: an
	/// unordered scan tends to return insertion order, so saving the newer one first would let a store with
	/// no ordering pass by luck.
	/// </para>
	/// </remarks>
	public virtual async Task GetCertificateAsync_WhenRequestHasTwoCertificates_ShouldReturnTheNewest()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var requestId = Guid.NewGuid();

		var olderCertificate = CreateErasureCertificate(requestId: requestId);
		olderCertificate = olderCertificate with
		{
			Payload = olderCertificate.Payload with { GeneratedAt = DateTimeOffset.UtcNow.AddHours(-2) },
		};

		var newerCertificate = CreateErasureCertificate(requestId: requestId);
		newerCertificate = newerCertificate with
		{
			Payload = newerCertificate.Payload with { GeneratedAt = DateTimeOffset.UtcNow },
		};

		// Older FIRST, deliberately. See the RED inputs in the remarks.
		await GetCertificateStore(store).SaveCertificateAsync(olderCertificate, CancellationToken.None)
			.ConfigureAwait(false);
		await GetCertificateStore(store).SaveCertificateAsync(newerCertificate, CancellationToken.None)
			.ConfigureAwait(false);

		// TOTALITY: the lookup must ANSWER. Before the fix this threw, and a throw here is the P0 itself
		// rather than a test failure, so it is not caught and reshaped into a friendlier message.
		var resolved = await GetCertificateStore(store)
			.GetCertificateAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		if (resolved is null)
		{
			throw new TestFixtureAssertionException(
				$"A request holding two certificates resolved to NONE. Request {requestId} has certificates "
				+ $"{olderCertificate.Payload.CertificateId} and {newerCertificate.Payload.CertificateId}.");
		}

		// DETERMINISM: and it must be the current one, not whichever the engine happened to scan first.
		if (resolved.Payload.CertificateId != newerCertificate.Payload.CertificateId)
		{
			throw new TestFixtureAssertionException(
				"A request holding two certificates must resolve to the NEWEST. Expected "
				+ $"{newerCertificate.Payload.CertificateId} (generated {newerCertificate.Payload.GeneratedAt:O}) "
				+ $"but got {resolved.Payload.CertificateId} (generated {resolved.Payload.GeneratedAt:O}). "
				+ "A completion certificate is generated after the partial one it supersedes, so returning the "
				+ "older document reports an erasure as less complete than it is.");
		}

		// LIVENESS: both documents must still exist. A store that satisfied the two assertions above by
		// discarding one certificate on write would be destroying signed evidence, which is worse than the
		// defect this arm was written for.
		foreach (var persisted in new[] { olderCertificate, newerCertificate })
		{
			var byId = await GetCertificateStore(store)
				.GetCertificateByIdAsync(persisted.Payload.CertificateId, CancellationToken.None)
				.ConfigureAwait(false);

			if (byId is null)
			{
				throw new TestFixtureAssertionException(
					$"Certificate {persisted.Payload.CertificateId} is no longer retrievable by its own id. "
					+ "Both certificates are signed evidence and neither may be dropped to make the "
					+ "per-request lookup unambiguous.");
			}
		}
	}

	/// <summary>
	/// Verifies that GetCertificateAsync returns certificate by request ID.
	/// </summary>
	public virtual async Task GetCertificateAsync_ByRequestId_ShouldReturnCertificate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var requestId = Guid.NewGuid();
		var certificate = CreateErasureCertificate(requestId: requestId);

		await GetCertificateStore(store).SaveCertificateAsync(certificate, CancellationToken.None).ConfigureAwait(false);

		var retrieved = await GetCertificateStore(store).GetCertificateAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		if (retrieved is null)
		{
			throw new TestFixtureAssertionException(
				$"Certificate should be found by RequestId {requestId}");
		}

		if (retrieved.Payload.RequestId != requestId)
		{
			throw new TestFixtureAssertionException(
				$"RequestId mismatch. Expected: {requestId}, Actual: {retrieved.Payload.RequestId}");
		}
	}

	/// <summary>
	/// Verifies that GetCertificateByIdAsync returns certificate by certificate ID.
	/// </summary>
	public virtual async Task GetCertificateByIdAsync_ShouldReturnCertificate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var certificate = CreateErasureCertificate();

		await GetCertificateStore(store).SaveCertificateAsync(certificate, CancellationToken.None).ConfigureAwait(false);

		var retrieved = await GetCertificateStore(store).GetCertificateByIdAsync(certificate.Payload.CertificateId, CancellationToken.None).ConfigureAwait(false);

		if (retrieved is null)
		{
			throw new TestFixtureAssertionException(
				$"Certificate should be found by CertificateId {certificate.Payload.CertificateId}");
		}

		if (retrieved.Payload.CertificateId != certificate.Payload.CertificateId)
		{
			throw new TestFixtureAssertionException(
				$"CertificateId mismatch. Expected: {certificate.Payload.CertificateId}, Actual: {retrieved.Payload.CertificateId}");
		}
	}

	/// <summary>
	/// Verifies that a certificate signed before it is stored still verifies after it is read back.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This is the arm the other certificate arms cannot replace.</b> They compare identifiers, so a store
	/// that dropped every claim on the document — the exemptions, the counts, what was actually erased —
	/// would satisfy all of them. The signature covers the payload whole, so the only check that can tell
	/// you a store returned the certificate it was given is to ask whether the returned certificate still
	/// authenticates.
	/// </para>
	/// <para>
	/// <b>A failure here is not cosmetic.</b> The consumer-visible symptom of a store that loses, truncates
	/// or reshapes any claim is not a missing field — it is
	/// <see cref="ErasureCertificateVerificationResult.SignatureMismatch"/> on a compliance record, which
	/// reads to whoever runs it as though their evidence was interfered with. A store that cannot round-trip
	/// a payload byte-for-byte cannot hold signed certificates at all.
	/// </para>
	/// <para>
	/// <b>This arm is only as strong as your store's read path, and for one shape it proves nothing.</b> A
	/// store that keeps the certificate object itself -- an in-memory dictionary holding the instance by
	/// reference -- returns the same object it was given, so the signature recomputes over a payload that
	/// was never serialized. The arm passes by identity rather than by preservation, and it cannot fail. It
	/// is live for any store that actually writes the payload somewhere and reads it back, which is every
	/// persistent store; treat a pass from an in-process fixture as establishing nothing about this
	/// property.
	/// </para>
	/// <para>
	/// <b>And note what it does NOT cover.</b> If your store ALSO writes individual claims into their own
	/// indexed columns for querying, this arm says nothing about those: it reads back whatever your read
	/// path returns, and a read path that restores the payload whole -- which is the right design, because
	/// a hand-written projection has to agree with the serializer forever -- never consults them. Those
	/// columns are yours to verify, because only you know they exist. This kit tests the four methods on
	/// the interface, and a store with no columns at all is a legitimate implementation of it.
	/// </para>
	/// <para>
	/// The timestamps in the fixture carry sub-microsecond precision on purpose: a column type that cannot
	/// represent a .NET <see cref="DateTimeOffset"/> exactly is exactly the kind of quiet loss this arm is
	/// here to find, and rounding the fixture would hide it.
	/// </para>
	/// </remarks>
	public virtual async Task SaveCertificateAsync_ShouldRoundTripACertificateThatStillVerifies()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var certificate = CreateSignedErasureCertificate();

		await GetCertificateStore(store).SaveCertificateAsync(certificate, CancellationToken.None).ConfigureAwait(false);

		var retrieved = await GetCertificateStore(store)
			.GetCertificateByIdAsync(certificate.Payload.CertificateId, CancellationToken.None)
			.ConfigureAwait(false);

		if (retrieved is null)
		{
			throw new TestFixtureAssertionException(
				$"Certificate with CertificateId {certificate.Payload.CertificateId} was not found after SaveCertificateAsync");
		}

		var outcome = ErasureCertificateVerifier.Verify(retrieved, ConformanceSigningKey);

		if (outcome != ErasureCertificateVerificationResult.Verified)
		{
			throw new TestFixtureAssertionException(
				$"A certificate read back from this store no longer verifies: {outcome}. The store did not return "
				+ "the payload it was given, so the signature cannot be recomputed over it. Whichever claim the "
				+ "store drops, truncates or reshapes, the consumer sees a compliance record reporting as altered. "
				+ "Compare the stored columns with every property on ErasureCertificatePayload -- including the "
				+ "precision of the timestamp columns, which must hold a .NET DateTimeOffset exactly.");
		}
	}

	/// <summary>
	/// Verifies that the arm above can fail: an altered payload must NOT verify.
	/// </summary>
	/// <remarks>
	/// Without this, a verifier that returned <see cref="ErasureCertificateVerificationResult.Verified"/>
	/// unconditionally would satisfy the round-trip arm while establishing nothing. This arm runs entirely
	/// against the store's own output, so it also confirms the key and scheme the round-trip arm relies on
	/// are the ones actually in play.
	/// </remarks>
	public virtual async Task SaveCertificateAsync_ShouldNotVerifyACertificateWhoseClaimsWereAltered()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var certificate = CreateSignedErasureCertificate();

		await GetCertificateStore(store).SaveCertificateAsync(certificate, CancellationToken.None).ConfigureAwait(false);

		var retrieved = await GetCertificateStore(store)
			.GetCertificateByIdAsync(certificate.Payload.CertificateId, CancellationToken.None)
			.ConfigureAwait(false);

		if (retrieved is null)
		{
			throw new TestFixtureAssertionException(
				$"Certificate with CertificateId {certificate.Payload.CertificateId} was not found after SaveCertificateAsync");
		}

		// One claim, changed the way an alteration after issue would change it.
		var altered = retrieved with
		{
			Payload = retrieved.Payload with
			{
				Summary = retrieved.Payload.Summary with { RecordsAffected = retrieved.Payload.Summary.RecordsAffected + 1 },
			},
		};

		var outcome = ErasureCertificateVerifier.Verify(altered, ConformanceSigningKey);

		if (outcome != ErasureCertificateVerificationResult.SignatureMismatch)
		{
			throw new TestFixtureAssertionException(
				$"An altered certificate reported {outcome} rather than SignatureMismatch. The round-trip arm "
				+ "beside this one is therefore vacuous: it cannot distinguish a store that returns what it was "
				+ "given from one that returns anything at all.");
		}
	}

	#endregion

	#region Cleanup Tests

	/// <summary>
	/// Verifies that CleanupExpiredCertificatesAsync removes expired certificates.
	/// </summary>
	public virtual async Task CleanupExpiredCertificatesAsync_ShouldRemoveExpired()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		// Create expired certificate (RetainUntil in the past)
		var expiredCertificate = CreateErasureCertificate(retainUntil: DateTimeOffset.UtcNow.AddMinutes(-5));
		await GetCertificateStore(store).SaveCertificateAsync(expiredCertificate, CancellationToken.None).ConfigureAwait(false);

		// Verify certificate exists
		var beforeCleanup = await GetCertificateStore(store).GetCertificateByIdAsync(expiredCertificate.Payload.CertificateId, CancellationToken.None)
			.ConfigureAwait(false);
		if (beforeCleanup is null)
		{
			throw new TestFixtureAssertionException(
				"Certificate should exist before cleanup");
		}

		var removedCount = await GetCertificateStore(store).CleanupExpiredCertificatesAsync(CancellationToken.None).ConfigureAwait(false);

		if (removedCount < 1)
		{
			throw new TestFixtureAssertionException(
				$"Expected at least 1 expired certificate to be removed, got {removedCount}");
		}

		// Verify certificate was removed
		var afterCleanup = await GetCertificateStore(store).GetCertificateByIdAsync(expiredCertificate.Payload.CertificateId, CancellationToken.None)
			.ConfigureAwait(false);
		if (afterCleanup is not null)
		{
			throw new TestFixtureAssertionException(
				"Expired certificate should be removed after cleanup");
		}
	}

	/// <summary>
	/// Verifies that CleanupExpiredCertificatesAsync keeps valid certificates.
	/// </summary>
	public virtual async Task CleanupExpiredCertificatesAsync_ShouldKeepValid()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);

		// Create valid certificate (RetainUntil in the future)
		var validCertificate = CreateErasureCertificate(retainUntil: DateTimeOffset.UtcNow.AddYears(7));
		await GetCertificateStore(store).SaveCertificateAsync(validCertificate, CancellationToken.None).ConfigureAwait(false);

		_ = await GetCertificateStore(store).CleanupExpiredCertificatesAsync(CancellationToken.None).ConfigureAwait(false);

		// Verify certificate still exists
		var afterCleanup = await GetCertificateStore(store).GetCertificateByIdAsync(validCertificate.Payload.CertificateId, CancellationToken.None)
			.ConfigureAwait(false);
		if (afterCleanup is null)
		{
			throw new TestFixtureAssertionException(
				"Valid certificate should be kept after cleanup");
		}
	}

	#endregion

	#region Duplicate Translation Narrowness

	/// <summary>
	/// Gets a <see cref="ErasureRequest.RequestedBy"/> value long enough that a store backed by a
	/// width-constrained column rejects it, producing a failure that is <b>not</b> a duplicate.
	/// </summary>
	/// <value>
	/// A string far longer than any plausible column width. Override to supply a different non-duplicate
	/// trigger, or to shorten it if a store rejects at a lower bound for an unrelated reason.
	/// </value>
	/// <remarks>
	/// Deliberately a property rather than an abstract method. An abstract member would oblige every
	/// consumer already deriving this kit to implement it before their suite compiles again, and the arm
	/// below is written so that a store which simply <i>accepts</i> this value is treated as conforming.
	/// A store with no width constraint therefore needs no override and loses nothing.
	/// </remarks>
	protected virtual string NonDuplicateFailureRequestedBy => new('x', 100_000);

	/// <summary>
	/// Verifies that the store translates <b>only</b> the duplicate-key condition, and that a failure which
	/// is not a duplicate reaches the caller as something other than
	/// <see cref="DuplicateErasureRequestException"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every other duplicate assertion in this kit is satisfied perfectly by a store whose save is wrapped
	/// in a blanket catch that reports <i>every</i> failure as a duplicate. That store is not merely
	/// imprecise: a caller told "the request is already on file" when the real fault was a dropped
	/// connection, a timeout, or a value too long for its column treats a write that never happened as
	/// already done and never re-files it. An erasure request is a data subject's exercise of a statutory
	/// right, so a request dropped that way is not recoverable by anything the caller does later.
	/// </para>
	/// <para>
	/// The trigger is provider-neutral by construction rather than by naming an engine. A store backed by
	/// a width-constrained column rejects an over-long value with its own native failure, and this arm
	/// requires that failure to arrive as anything other than a duplicate. A store with no such
	/// constraint accepts the value instead, and that branch is asserted too — the request must be
	/// readable back — so neither outcome is a silent pass. What the arm forbids is the third outcome: a
	/// store that answers "already on file" for a condition that is nothing of the sort.
	/// </para>
	/// <para>
	/// The final step is the liveness half, and it is what stops the fix from being "never translate
	/// anything". A filter narrowed until it no longer fires would satisfy everything above; requiring a
	/// genuine duplicate to still raise <see cref="DuplicateErasureRequestException"/> after the
	/// non-duplicate trigger has run is what makes the safety half mean something.
	/// </para>
	/// </remarks>
	public virtual async Task SaveRequestAsync_NonDuplicateFailure_ShouldNotTranslateToDuplicate()
	{
		var store = await CreateStoreForArmAsync().ConfigureAwait(false);
		var scheduledTime = DateTimeOffset.UtcNow.AddDays(7);

		var triggerId = GenerateRequestId();
		var trigger = CreateErasureRequest(requestId: triggerId) with
		{
			RequestedBy = NonDuplicateFailureRequestedBy,
		};

		var accepted = false;
		try
		{
			await store.SaveRequestAsync(trigger, scheduledTime, CancellationToken.None).ConfigureAwait(false);
			accepted = true;
		}
		catch (DuplicateErasureRequestException ex)
		{
			// SAFETY. This identifier has never been saved, so "already on file" cannot be true. The store
			// is reporting a non-duplicate failure as a duplicate, which is the condition this arm exists
			// to catch — a caller branching on the type would abandon a write that never landed.
			throw new TestFixtureAssertionException(
				$"SaveRequestAsync reported DuplicateErasureRequestException for RequestId {triggerId}, "
				+ "which had never been saved. Only the duplicate-key condition may be translated; every "
				+ "other failure must reach the caller unchanged. A blanket catch around the save, or an "
				+ "exception filter that matches more than the unique-constraint violation, produces "
				+ "exactly this. The store's own failure was: "
				+ (ex.InnerException?.ToString() ?? "(not preserved as InnerException)"),
				ex);
		}
#pragma warning disable CA1031 // Any other exception is the conforming outcome: the failure surfaced unchanged.
		catch (Exception)
#pragma warning restore CA1031
		{
			// CONFORMING. The store rejected the value and said so in its own terms rather than
			// mistranslating it. Nothing further to assert about the type: this kit deliberately does not
			// name any engine's exception, because doing so would make it underivable for the next one.
		}

		if (accepted)
		{
			// The store has no width constraint, so no failure was induced and nothing could have been
			// mistranslated. Assert the accepted path rather than returning quietly — a store that
			// swallowed the save would otherwise reach the end of this arm looking conforming.
			var storedTrigger = await store.GetStatusAsync(triggerId, CancellationToken.None).ConfigureAwait(false);
			if (storedTrigger is null)
			{
				throw new TestFixtureAssertionException(
					$"SaveRequestAsync accepted RequestId {triggerId} without error, so it must be "
					+ "retrievable. A save that neither throws nor stores is a silent data loss on the "
					+ "erasure path.");
			}
		}

		// LIVENESS. A store that satisfies everything above by never translating anything is not
		// conforming either, so a genuine duplicate must still be reported as one.
		var duplicateId = GenerateRequestId();
		var first = CreateErasureRequest(requestId: duplicateId);
		var second = CreateErasureRequest(requestId: duplicateId);

		await store.SaveRequestAsync(first, scheduledTime, CancellationToken.None).ConfigureAwait(false);

		try
		{
			await store.SaveRequestAsync(second, scheduledTime, CancellationToken.None).ConfigureAwait(false);
			throw new TestFixtureAssertionException(
				$"A second save of RequestId {duplicateId} must raise DuplicateErasureRequestException. "
				+ "Nothing was thrown, so the duplicate condition is not being reported at all.");
		}
		catch (DuplicateErasureRequestException)
		{
			// Expected: the narrowing above did not cost the store its duplicate signal.
		}
	}

	#endregion

}
