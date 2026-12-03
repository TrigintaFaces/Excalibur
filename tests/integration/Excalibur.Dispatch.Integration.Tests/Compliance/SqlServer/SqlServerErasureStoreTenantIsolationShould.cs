// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Compliance.SqlServer.Erasure;

using System.Runtime.CompilerServices;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// Binds tenant isolation on the SQL Server erasure-request store — the record of who asked to be erased,
/// when, on what legal basis, and whether it happened.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this file runs against a real server.</b> The defect is in a SQL predicate: the reads branched on
/// a caller-supplied nullable tenant, so a caller who passed nothing got no predicate at all. An in-memory
/// store filters in C# and never executes that statement, so a unit suite over it can pass with a perfect
/// score and remain structurally incapable of observing the fault.
/// </para>
/// <para>
/// <b>The property under test, not the mechanism.</b> These arms assert only what a consumer can observe —
/// a scoped read must not hand back another tenant's request, and must still hand back its own. They do not
/// assert that a particular parameter is bound or a particular column compared; a lock written against an
/// assumed mechanism goes vacuous the moment a different correct one is chosen.
/// </para>
/// <para>
/// <b>The tenant is AMBIENT.</b> It reaches the store through construction, which is why every arm builds
/// two stores rather than passing two arguments. Passing a foreign tenant as the <c>tenantId</c> argument is
/// tested too, and must NOT redirect the read — a caller able to name another tenant would reintroduce the
/// authorisation hole this scoping closes.
/// </para>
/// <para>
/// <b>Every safety arm here has a liveness twin, deliberately.</b> A store that returns nothing to anybody
/// satisfies every cross-tenant assertion in this file perfectly, and would be a silent, total failure of
/// the erasure record — the surface a regulator asks to see.
/// </para>
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Category", TestCategories.Integration)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
public sealed class SqlServerErasureStoreTenantIsolationShould : IntegrationTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RecoverDestructionEvidenceUsingFreshStoresAndServices(bool deferred) =>
        // A CONFORMING hasher, because this control builds a real erasure service and a real field
        // encryptor, and both derive a per-subject key handle from whatever this returns. A handle must be
        // a fixed-width uppercase hexadecimal digest -- the retained variant is that value with a
        // separator and a discriminator appended, so an identifier-shaped token lets one subject's handle
        // equal another's retained handle. The pass-through below stays where it is used: the store
        // construction, which pseudonymises records and derives no handle.
        global::Excalibur.Dispatch.Integration.Tests.Compliance.ErasureRecoveryControls.RecoverAsync(
            () => CreateStore(OwningTenant),
            global::Excalibur.Dispatch.Integration.Tests.Compliance.ConformanceDataSubjectHasher.Instance,
            OwningTenant,
            deferred,
            TestCancellationToken);
	private const string OwningTenant = "erasure-tenant-owning";
	private const string ForeignTenant = "erasure-tenant-foreign-owns-nothing";

	private readonly SqlServerFixture _fixture;
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public SqlServerErasureStoreTenantIsolationShould(SqlServerFixture fixture) => _fixture = fixture;

	/// <summary>
	/// SAFETY. A tenant that filed nothing must not be able to read another tenant's erasure request by id.
	/// </summary>
	/// <remarks>
	/// The foreign tenant is named for what makes this decisive: it owns NOTHING, so there is no schema and
	/// no fix under which returning it a row is correct. The disclosed row carries the pseudonymised data
	/// subject, the legal basis, and the erasure timeline for another tenant's customer.
	/// </remarks>
	[Fact]
	public async Task NotDiscloseAnotherTenantsRequest_ToAScopedReadById()
	{
		var request = CreateRequest();
		await CreateStore(OwningTenant).SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var disclosed = await CreateStore(ForeignTenant).GetStatusAsync(request.RequestId, TestCancellationToken);

		disclosed.ShouldBeNull(
			"a tenant that has filed no erasure request must never read another tenant's by id. The row "
			+ "discloses who asked to be erased, on what legal basis, and whether it has happened yet.");
	}

	/// <summary>
	/// LIVENESS twin of the arm above. The owning tenant must still read its OWN request by id.
	/// </summary>
	/// <remarks>
	/// This is the arm that makes the safety result mean something: a store scoped so tightly it matches
	/// nothing satisfies every isolation assertion here while making the erasure record unreadable to the
	/// tenant that filed it — and to the regulator who asks that tenant for it.
	/// </remarks>
	[Fact]
	public async Task StillReturnATenantsOwnRequest_ToItsOwnScopedRead()
	{
		var owner = CreateStore(OwningTenant);
		var request = CreateRequest();
		await owner.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var found = await owner.GetStatusAsync(request.RequestId, TestCancellationToken);

		found.ShouldNotBeNull(
			"a tenant must read its own erasure request. If this is null the store scopes by returning "
			+ "nothing to anybody, which passes every cross-tenant arm in this file and destroys the record.");
	}

	/// <summary>
	/// SAFETY — THE ORIGINAL DEFECT. Listing with NO tenant argument must not return another tenant's rows.
	/// </summary>
	/// <remarks>
	/// This is the exact shape of the bug: the list read branched on the caller-supplied nullable, so
	/// omitting it removed the tenant predicate entirely and returned every tenant's erasure history. The
	/// argument is passed as <see langword="null"/> here on purpose — the ambient tenant, not the argument,
	/// must be what scopes the read.
	/// </remarks>
	[Fact]
	public async Task NotDiscloseAnotherTenantsRequest_WhenTheCallerSuppliesNoTenantArgument()
	{
		var request = CreateRequest();
		await CreateStore(OwningTenant).SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var disclosed = await CreateStore(ForeignTenant).ListRequestsAsync(
			status: null, tenantId: null, fromDate: null, toDate: null, pageNumber: 1, pageSize: 100, TestCancellationToken);

		disclosed.ShouldNotContain(
			r => r.RequestId == request.RequestId,
			"omitting the tenant argument must not remove the tenant predicate. This is the defect verbatim: "
			+ "the read branched on a caller-supplied nullable, so a caller who passed nothing was handed "
			+ "every tenant's erasure history.");
	}

	/// <summary>
	/// SAFETY. Naming another tenant in the argument must not redirect the read to that tenant's rows.
	/// </summary>
	/// <remarks>
	/// The other half of the defect. A caller able to widen a read by naming a tenant it does not own is an
	/// authorisation hole regardless of what the ambient scope says; the argument may only narrow.
	/// </remarks>
	[Fact]
	public async Task NotDiscloseAnotherTenantsRequest_WhenTheCallerNamesThatTenant()
	{
		var request = CreateRequest();
		await CreateStore(OwningTenant).SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var disclosed = await CreateStore(ForeignTenant).ListRequestsAsync(
			status: null, tenantId: OwningTenant, fromDate: null, toDate: null, pageNumber: 1, pageSize: 100, TestCancellationToken);

		disclosed.ShouldNotContain(
			r => r.RequestId == request.RequestId,
			"a caller must not reach another tenant's rows by naming that tenant in the argument. The "
			+ "argument can only narrow the ambient scope; it can never replace or widen it.");
	}

	/// <summary>
	/// LIVENESS twin for the list path. A tenant listing with no argument must still see its OWN requests.
	/// </summary>
	[Fact]
	public async Task StillListATenantsOwnRequests_WhenTheCallerSuppliesNoTenantArgument()
	{
		var owner = CreateStore(OwningTenant);
		var request = CreateRequest();
		await owner.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var found = await owner.ListRequestsAsync(
			status: null, tenantId: null, fromDate: null, toDate: null, pageNumber: 1, pageSize: 100, TestCancellationToken);

		found.ShouldContain(
			r => r.RequestId == request.RequestId,
			"a tenant listing its own erasure requests without naming itself must still see them — the "
			+ "ambient scope supplies the tenant, so omitting the argument narrows nothing.");
	}

	/// <summary>
	/// SAFETY — WRITE. A foreign tenant must not be able to mutate another tenant's request.
	/// </summary>
	/// <remarks>
	/// Reads were only part of the surface. The status update named the request id alone, so any tenant
	/// could drive another tenant's erasure request to Cancelled or Failed — a compliance control defeated
	/// by a caller who cannot even express which tenant it meant.
	/// </remarks>
	[Fact]
	public async Task NotLetAForeignTenantUpdateAnothersRequestStatus()
	{
		var request = CreateRequest();
		await CreateStore(OwningTenant).SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var mutated = await CreateStore(ForeignTenant).UpdateStatusAsync(request.RequestId, ErasureRequestStatus.Failed, expectedStatus: null, "set by a tenant that does not own this request", claimIdentity: null, TestCancellationToken);

		// NotFound, not a generic refusal: this store treats another tenant's row as ABSENT, which is
		// what makes a cross-tenant write indistinguishable from a write to a request that does not
		// exist. Naming the outcome is stronger than the old boolean -- it asserts WHICH refusal.
		mutated.ShouldBe(
			ErasureWriteOutcome.NotFound,
			"a foreign tenant must not mutate another tenant's erasure request. If this is true, one tenant "
			+ "can fail or cancel another tenant's right-to-erasure and neither party is told.");
	}

	/// <summary>
	/// LIVENESS twin for the write path. The owner must still be able to update its OWN request.
	/// </summary>
	[Fact]
	public async Task StillLetATenantUpdateItsOwnRequestStatus()
	{
		var owner = CreateStore(OwningTenant);
		var request = CreateRequest();
		await owner.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken);

		var mutated = await owner.ClaimForExecutionAsync(
			request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), TestCancellationToken);

		// LIVENESS, and named rather than truthy: a store whose predicate matches nothing would pass
		// every cross-tenant arm while freezing the estate, so this asserts the grant by name.
		mutated.Outcome.ShouldBe(
			ErasureClaimOutcome.Granted,
			"a tenant must be able to advance its own erasure request. An UPDATE scoped so tightly that it "
			+ "matches nothing passes the cross-tenant arm and freezes every erasure in the estate.");
	}

	/// <summary>
	/// SAFETY. A request naming a tenant other than the one this deployment resolved is REFUSED, and
	/// nothing is filed in either partition.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The write side of the same hole. The row used to be stamped with the request's own TenantId, so a
	/// caller could file into another tenant's partition — and because every scoped read matches the ambient
	/// term, the planted row would then be visible only to the tenant it was planted on, and invisible to
	/// the one that created it.
	/// </para>
	/// <para>
	/// <b>This arm used to assert that the ambient tenant was STAMPED over the request's.</b> That silently
	/// discarded a term the caller set deliberately, and an erasure derives its key handle from the owner —
	/// so a request executed under a tenant the write path never used destroys nothing while reporting a
	/// completed erasure. The seam now refuses the disagreement instead, which is strictly stronger: the
	/// row reaches NO partition rather than the right one. The superseded assertions were
	/// <c>plantedOnTheForeignTenant.ShouldBeNull()</c> paired with
	/// <c>visibleToItsAuthor.ShouldNotBeNull()</c>; the second is now also null, because there is no row.
	/// </para>
	/// <para>
	/// RED input: accept the mismatch and stamp either term. The throw assertion fails, and whichever term
	/// was stamped then makes one of the two reads non-null.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task StampTheAmbientTenant_NotTheTenantNamedOnTheRequest()
	{
		var owner = CreateStore(OwningTenant);
		var request = CreateRequest() with { TenantId = ForeignTenant };

		_ = await Should.ThrowAsync<ErasureOperationException>(
			() => owner.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), TestCancellationToken));

		var plantedOnTheForeignTenant = await CreateStore(ForeignTenant).GetStatusAsync(request.RequestId, TestCancellationToken);
		var visibleToItsAuthor = await owner.GetStatusAsync(request.RequestId, TestCancellationToken);

		plantedOnTheForeignTenant.ShouldBeNull(
			"naming another tenant on the request must not file the row into that tenant's partition.");
		visibleToItsAuthor.ShouldBeNull(
			"the save was REFUSED, so there is no row for the author either. This is the half that changed: "
			+ "the seam no longer silently stamps the resolved tenant over the one the caller named, because "
			+ "an erasure derives its key handle from the owner and a handle the write path never used "
			+ "destroys nothing while reporting a completed erasure.");
	}


	/// <summary>
	/// Background discovery crosses tenant partitions without widening ordinary consumer listing.
	/// Equal request times exercise the provider's own stable tie-break, not .NET Guid ordering.
	/// </summary>
	[Fact]
	public async Task DiscoverAwaitingOwnersAcrossStablePagesWithoutWideningConsumerListing()
	{
		var owner = CreateStore(OwningTenant);
		var foreign = CreateStore(ForeignTenant);
		var requestedAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
		var ownRequest = CreateRequest("background-owning") with { RequestedAt = requestedAt };
		var foreignRequest = CreateRequest("background-foreign") with { RequestedAt = requestedAt };
		var scheduled = CreateRequest("background-scheduled") with { RequestedAt = requestedAt };
		await owner.SaveRequestAsync(ownRequest, requestedAt, TestCancellationToken);
		await foreign.SaveRequestAsync(foreignRequest, requestedAt, TestCancellationToken);
		await owner.SaveRequestAsync(scheduled, requestedAt, TestCancellationToken);
		// ENROL VIA THE CLAIM, because that is the only way the product reaches this status. Writing
		// AwaitingKeyDestruction is conditional on the request having been claimed: the status is the
		// completion pass's DISCOVERY predicate, and a request that was never executed has had no keys
		// destroyed for the provider to confirm. A fixture that wrote it directly was asserting over a row
		// the store now refuses to create.
		var ownerClaim = await owner.ClaimForExecutionAsync(ownRequest.RequestId, ErasureRequestStatus.Scheduled,
			TimeSpan.FromMinutes(5), TestCancellationToken);
		ownerClaim.Outcome.ShouldBe(ErasureClaimOutcome.Granted);

		// PRESENT THE CLAIM THIS SETUP JUST TOOK. Passing null here is not the lenient argument, it is the
		// STRICTER one: the contract defines a null identity as asserting that no unlapsed claim exists at
		// all, and the claim granted on the line above is one. So null reported ClaimLost, correctly, and
		// this setup never reached the state the arm is actually about.
		(await owner.UpdateStatusAsync(ownRequest.RequestId, ErasureRequestStatus.AwaitingKeyDestruction,
			expectedStatus: null, null, ownerClaim.ClaimIdentity, TestCancellationToken))
			.ShouldBe(ErasureWriteOutcome.Applied);
		var foreignClaim = await foreign.ClaimForExecutionAsync(foreignRequest.RequestId, ErasureRequestStatus.Scheduled,
			TimeSpan.FromMinutes(5), TestCancellationToken);
		foreignClaim.Outcome.ShouldBe(ErasureClaimOutcome.Granted);

		// PRESENT THE CLAIM THIS SETUP JUST TOOK. Passing null here is not the lenient argument, it is the
		// STRICTER one: the contract defines a null identity as asserting that no unlapsed claim exists at
		// all, and the claim granted on the line above is one. So null reported ClaimLost, correctly, and
		// this setup never reached the state the arm is actually about.
		(await foreign.UpdateStatusAsync(foreignRequest.RequestId, ErasureRequestStatus.AwaitingKeyDestruction,
			expectedStatus: null, null, foreignClaim.ClaimIdentity, TestCancellationToken))
			.ShouldBe(ErasureWriteOutcome.Applied);

		var background = owner.GetService(typeof(IErasureBackgroundQueryStore))
			.ShouldBeAssignableTo<IErasureBackgroundQueryStore>();
		var first = (await background.GetAwaitingKeyDestructionRequestsAsync(1, 1, TestCancellationToken)).ShouldHaveSingleItem();
		var second = (await background.GetAwaitingKeyDestructionRequestsAsync(2, 1, TestCancellationToken)).ShouldHaveSingleItem();
		first.RequestId.ShouldNotBe(second.RequestId);
		var expectedOwners = new Dictionary<Guid, string>
		{
			[ownRequest.RequestId] = OwningTenant,
			[foreignRequest.RequestId] = ForeignTenant,
		};
		expectedOwners.Keys.ShouldContain(first.RequestId);
		expectedOwners.Keys.ShouldContain(second.RequestId);
		first.TenantId.ShouldBe(expectedOwners[first.RequestId]);
		second.TenantId.ShouldBe(expectedOwners[second.RequestId]);
		first.RequestedAt.ShouldBe(requestedAt);
		second.RequestedAt.ShouldBe(requestedAt);
		first.Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
		second.Status.ShouldBe(ErasureRequestStatus.AwaitingKeyDestruction);
		(await background.GetAwaitingKeyDestructionRequestsAsync(3, 1, TestCancellationToken)).ShouldBeEmpty();
		(await background.GetAwaitingKeyDestructionRequestsAsync(1, 1, TestCancellationToken))
			.ShouldHaveSingleItem().RequestId.ShouldBe(first.RequestId);
		(await background.GetAwaitingKeyDestructionRequestsAsync(2, 1, TestCancellationToken))
			.ShouldHaveSingleItem().RequestId.ShouldBe(second.RequestId);

		var consumer = await owner.ListRequestsAsync(
			ErasureRequestStatus.AwaitingKeyDestruction, null, null, null, 1, 100, TestCancellationToken);
		consumer.ShouldHaveSingleItem().RequestId.ShouldBe(ownRequest.RequestId);
		consumer.ShouldAllBe(row => row.TenantId == OwningTenant);
		(await owner.ListRequestsAsync(null, ForeignTenant, null, null, 1, 100, TestCancellationToken)).ShouldBeEmpty();
		(await background.GetAwaitingKeyDestructionRequestsAsync(int.MaxValue, 1000, TestCancellationToken)).ShouldBeEmpty();
		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => background.GetAwaitingKeyDestructionRequestsAsync(0, 1, TestCancellationToken));
		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => background.GetAwaitingKeyDestructionRequestsAsync(1, 0, TestCancellationToken));
		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => background.GetAwaitingKeyDestructionRequestsAsync(1, 1001, TestCancellationToken));
	}

	// The data subject is the CALLING ARM's name so every arm seeds a row no other arm can match. Sharing
	// one identifier across arms makes a row seeded by one arm indistinguishable from the row another arm
	// exists to detect, which reads exactly like a leak that has not happened.
	private static ErasureRequest CreateRequest([CallerMemberName] string dataSubjectId = "") => new()
	{
		RequestId = Guid.NewGuid(),
		DataSubjectId = dataSubjectId,
		IdType = DataSubjectIdType.UserId,
		Scope = ErasureScope.User,
		LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
		RequestedBy = "tenant-isolation-arm",
		RequestedAt = DateTimeOffset.UtcNow,
	};

	// Fully qualified: an unqualified `Options.Create` binds to the Excalibur.Dispatch.Options NAMESPACE in
	// this file's scope, not to Microsoft's static class.
	private SqlServerErasureStore CreateStore(string ambientTenant) => new(
		Microsoft.Extensions.Options.Options.Create(new SqlServerErasureStoreOptions
		{
			ConnectionString = _fixture.ConnectionString,
			SchemaName = "compliance",
			RequestsTableName = $"ErasureRequestsTenantIsolation_{_suffix}",
			CertificatesTableName = $"ErasureCertificatesTenantIsolation_{_suffix}",
			AutoCreateSchema = true,
		}),
		ConformanceDataSubjectHasher.Instance,
		EnabledTestLogger.Create<SqlServerErasureStore>(),
		new FixedTenantContext(ambientTenant),
		// RequireTenant is what AddMultiTenancy sets, and it is the multi-tenant deployment mode. Without it
		// the store resolves the non-multi-tenant shape and emits no predicate at all — every arm in this
		// file would then be asserting against a store that was never asked to scope, and the safety arms
		// would fail for a reason that has nothing to do with isolation.
		Microsoft.Extensions.Options.Options.Create(new TenantContextOptions { RequireTenant = true }));

	/// <summary>
	/// Implements <see cref="ITenantContext"/> DIRECTLY and inherits no first-party base, so these arms bind
	/// the store's own resolution of an ambient tenant rather than re-testing a shared helper that already
	/// supplies the behaviour under test.
	/// </summary>
	private sealed class FixedTenantContext(string tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => !string.IsNullOrWhiteSpace(TenantId);
	}
}
