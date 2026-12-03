// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Compliance;

/// <summary>
/// A pluggable contributor that participates in GDPR erasure execution.
/// </summary>
/// <remarks>
/// <para>
/// Erasure contributors are invoked by <see cref="IErasureService"/> during
/// <c>ExecuteAsync</c> to erase data from additional stores (event stores,
/// snapshot stores, caches, etc.) beyond the core cryptographic key deletion.
/// </para>
/// <para>
/// This follows the Microsoft <c>IHealthCheckPublisher</c> pattern: a minimal
/// interface that allows frameworks to plug additional erasure logic into the
/// compliance pipeline without coupling the core service to specific stores.
/// </para>
/// <para>
/// Register implementations via DI as <c>IErasureContributor</c>. Multiple
/// contributors can be registered and will be invoked sequentially.
/// </para>
/// </remarks>
public interface IErasureContributor
{
	/// <summary>
	/// Gets the display name of this contributor for logging and diagnostics.
	/// </summary>
	/// <value>A human-readable name such as "EventStore" or "SnapshotStore".</value>
	string Name { get; }

	/// <summary>
	/// Gets the set of store kinds this contributor erases.
	/// </summary>
	/// <remarks>
	/// This is a ROUTING fact: it says which registered obligations should be put to this contributor,
	/// and the erasure runtime uses it for exactly that — each contributor is invoked with only the
	/// table-and-field pairs registered against a kind it declares. It does NOT establish coverage. A
	/// location is covered only when a contributor names it in
	/// <see cref="ErasureContributorResult.DischargedLocations"/>, because the claim a certificate rests
	/// on is per table-and-field pair — this subject's data at this pair was resolved — which a
	/// declaration of a whole store kind cannot assert and only the contributor that ran can.
	/// <para>
	/// Must never contain <see cref="DataStoreKind.Unknown"/>. The unclassified kind is deliberately
	/// unroutable: an obligation registered without a store kind reaches no contributor, is discharged
	/// by nobody, and so keeps the erasure from reporting completion. That is the fail-closed direction.
	/// </para>
	/// </remarks>
	/// <value>The store kinds covered by this contributor; never <see langword="null"/>.</value>
	IReadOnlySet<DataStoreKind> CoveredStoreKinds { get; }

	/// <summary>
	/// Erases data for the specified erasure request.
	/// </summary>
	/// <param name="context">The erasure context with request details.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The result of this contributor's erasure operation.</returns>
	/// <remarks>
	/// <b>A contributor that is holding retentions MUST NOT throw.</b> Retentions reach the certificate
	/// only off the RETURNED result, so an exception thrown after a retention has been identified is
	/// recorded as a failure MINUS what the store lawfully kept — which is exactly the silence the
	/// failure overload carrying retained data exists to prevent. The case is ordinary rather than
	/// exotic: one store unreachable part-way through a loop that has already found a retained record.
	/// So accumulate per-item faults and return them on a failed result alongside whatever was retained;
	/// do not let one unreachable store discard a fact about every other.
	/// </remarks>
	Task<ErasureContributorResult> EraseAsync(
		ErasureContributorContext context,
		CancellationToken cancellationToken);
}

/// <summary>
/// Context information passed to <see cref="IErasureContributor"/> during erasure execution.
/// </summary>
public sealed record ErasureContributorContext
{
	/// <summary>
	/// Gets the erasure request tracking ID.
	/// </summary>
	public required Guid RequestId { get; init; }

	/// <summary>
	/// Gets the SHA-256 hash of the data subject identifier.
	/// </summary>
	public required string DataSubjectIdHash { get; init; }

	/// <summary>
	/// Gets the type of identifier used to identify the data subject.
	/// </summary>
	public required DataSubjectIdType IdType { get; init; }

	/// <summary>
	/// Gets the tenant identity whose data is being erased — the OWNER, and what key handles derive from.
	/// </summary>
	/// <remarks>
	/// Not a partition, and never to be compared against one. See <see cref="TenantPartition"/>.
	/// </remarks>
	public string? TenantId { get; init; }

	/// <summary>
	/// Gets the tenant partition whose legal obligations apply to this erasure.
	/// </summary>
	/// <remarks>
	/// The fact a retention declaration is joined against. It is carried beside <see cref="TenantId"/>
	/// rather than derived from it because the two are different: the owner is the exact term the data was
	/// encrypted under, the partition is what a declaration names, and a single-tenant deployment's owner
	/// is not its partition. A contributor deciding whether an obligation applies MUST read this one.
	/// </remarks>
	public required KeyedTenantPartition TenantPartition { get; init; }

	/// <summary>
	/// Gets the scope of the erasure operation.
	/// </summary>
	public required ErasureScope Scope { get; init; }

	/// <summary>
	/// Gets the declared table-and-field pairs registered against a store kind this contributor covers.
	/// </summary>
	/// <remarks>
	/// The erasure service filters these to the contributor's <see cref="IErasureContributor.CoveredStoreKinds"/>
	/// before the call, so a contributor names what it resolved without having to guess which consumer-chosen
	/// table belongs to it. A pair registered with no store kind never appears here and therefore stays
	/// outstanding — silence fails closed.
	/// </remarks>
	public IReadOnlyList<DataLocationKey> DeclaredLocations { get; init; } = [];
}

/// <summary>
/// Result of an <see cref="IErasureContributor"/> erasure operation.
/// </summary>
public sealed record ErasureContributorResult
{
	/// <summary>
	/// Gets whether the contributor's erasure succeeded.
	/// </summary>
	public required bool Success { get; init; }

	/// <summary>
	/// Gets the number of records affected by this contributor.
	/// </summary>
	public int RecordsAffected { get; init; }

	/// <summary>
	/// Gets the table-and-field pairs this contributor took responsibility for and RESOLVED for the
	/// subject — including resolving one as "there was nothing of this subject's here".
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is what discharges a registered obligation, and it is asserted per pair rather than per store
	/// kind. Declaring a store kind says what a contributor is ABLE to reach; this says which pairs it
	/// actually went to and settled, which is the only claim a certificate can rest on.
	/// </para>
	/// <para>
	/// RESOLVED, not ERASED, and the distinction is load-bearing in both directions. Naming a pair where
	/// the subject had no row is correct and necessary: a registered location legitimately holds nothing
	/// for most subjects, and if only deletions could discharge it then no erasure would ever complete.
	/// What a contributor must NOT do is name a pair it never reached — because it refused the request,
	/// because a retention barred it, or because it was never asked. The framework records this claim and
	/// does not re-read the store to check it. A certificate therefore reports
	/// <c>Verification.Verified</c> as false — but read that as a STANDING disclaimer, not as a signal
	/// about this particular erasure: it is also false for an erasure discharged entirely by record
	/// deletion, so it does not discriminate one case from another. The honesty of a discharge claim
	/// rests on the contributor not making one it cannot support, which is why the forbidden direction
	/// above is stated as a requirement on the implementation rather than as something a certificate
	/// field will reveal.
	/// </para>
	/// <para>
	/// The default is empty, and that is deliberate: a contributor that reports success without naming
	/// what it resolved discharges NOTHING, so any registered obligation remains outstanding and the
	/// erasure cannot be reported complete. Failing closed on silence is the point — the alternative is
	/// a contributor that runs, deletes no rows, and satisfies the gate for every table in its store.
	/// </para>
	/// </remarks>
	public IReadOnlyList<DataLocationKey> DischargedLocations { get; init; } = [];

	/// <summary>
	/// Gets the data this contributor deliberately did NOT erase, each entry carrying the basis it was
	/// retained under.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>A contributor that withholds destruction must say so here.</b> The entries are carried onto the
	/// erasure certificate alongside the framework's own exemptions, so a reader can tell an erasure that
	/// destroyed everything from one that lawfully kept a record. A certificate reporting a clean
	/// completion over data deliberately kept is the defect this exists to make impossible: silence is what
	/// makes a retention undetectable from outside.
	/// </para>
	/// <para>
	/// This is a sibling of <see cref="DischargedLocations"/> and never a substitute for it. That names
	/// what was RESOLVED — reached and settled, whether by deleting the subject's rows or by
	/// establishing there were none; this names what was KEPT, and why.
	/// </para>
	/// <para>
	/// <b>It is carried on a FAILED result too, and that is the point rather than an oversight.</b> What
	/// a contributor kept is a fact about the store; whether the same pass also failed somewhere else is
	/// a fact about the run. Dropping the retentions because an unrelated aggregate's read model was
	/// briefly unreachable would make the partial-erasure certificate — the one a controller reconciles
	/// by hand, and therefore the one that most needs the list — the only certificate that never names
	/// what survived.
	/// </para>
	/// </remarks>
	public IReadOnlyList<ErasureException> RetainedData { get; init; } = [];

	/// <summary>
	/// Gets an error message if the operation failed.
	/// </summary>
	public string? ErrorMessage { get; init; }

	/// <summary>
	/// Creates a successful result that discharges NO registered obligation.
	/// </summary>
	/// <param name="recordsAffected">The number of records erased.</param>
	/// <returns>A successful contributor result naming nothing it resolved.</returns>
	/// <remarks>
	/// Prefer the overload that names the RESOLVED table-and-field pairs. This one reports success without
	/// evidence, so every registered obligation stays outstanding and the erasure cannot be reported
	/// complete — which is the safe direction, but it means a contributor using this overload can never
	/// satisfy the coverage gate on its own.
	/// </remarks>
	public static ErasureContributorResult Succeeded(int recordsAffected) => new()
	{
		Success = true,
		RecordsAffected = recordsAffected
	};

	/// <summary>
	/// Creates a successful result that names the table-and-field pairs the contributor resolved.
	/// </summary>
	/// <param name="recordsAffected">The number of records erased.</param>
	/// <param name="dischargedLocations">The pairs this contributor reached and SETTLED for this subject,
	/// whether by deleting rows or by establishing there were none.</param>
	/// <returns>A successful result carrying its discharged obligations.</returns>
	public static ErasureContributorResult Succeeded(
		int recordsAffected,
		IReadOnlyList<DataLocationKey> dischargedLocations)
	{
		ArgumentNullException.ThrowIfNull(dischargedLocations);

		return new ErasureContributorResult
		{
			Success = true,
			RecordsAffected = recordsAffected,
			DischargedLocations = [.. dischargedLocations],
		};
	}

	/// <summary>
	/// Creates a successful result that names both what the contributor resolved and what it lawfully kept.
	/// </summary>
	/// <param name="recordsAffected">The number of records erased.</param>
	/// <param name="dischargedLocations">The pairs this contributor reached and SETTLED for this subject,
	/// whether by deleting rows or by establishing there were none.</param>
	/// <param name="retainedData">The data deliberately kept, each entry carrying its legal basis.</param>
	/// <returns>A successful result carrying its discharged obligations and its retentions.</returns>
	public static ErasureContributorResult Succeeded(
		int recordsAffected,
		IReadOnlyList<DataLocationKey> dischargedLocations,
		IReadOnlyList<ErasureException> retainedData)
	{
		ArgumentNullException.ThrowIfNull(dischargedLocations);
		ArgumentNullException.ThrowIfNull(retainedData);

		// Snapshotted, not aliased. These become clauses on a signed certificate, and evidence a caller
		// can still mutate after handing it over is not evidence.
		return new ErasureContributorResult
		{
			Success = true,
			RecordsAffected = recordsAffected,
			DischargedLocations = [.. dischargedLocations],
			RetainedData = [.. retainedData],
		};
	}

	/// <summary>
	/// Creates a failed result.
	/// </summary>
	/// <param name="errorMessage">The error message.</param>
	/// <returns>A failed contributor result.</returns>
	public static ErasureContributorResult Failed(string errorMessage) => new()
	{
		Success = false,
		ErrorMessage = errorMessage
	};

	/// <summary>
	/// Creates a failed result that still names the data the contributor lawfully kept.
	/// </summary>
	/// <param name="errorMessage">The error message.</param>
	/// <param name="retainedData">The data deliberately kept, each entry carrying its legal basis.</param>
	/// <returns>A failed result carrying its retentions.</returns>
	/// <remarks>
	/// Prefer this overload wherever a contributor can both retain and fail in one pass. A retention
	/// withheld from the record because something else went wrong is the silence this type exists to
	/// prevent, arriving by the ordinary route of one unreachable store.
	/// </remarks>
	public static ErasureContributorResult Failed(
		string errorMessage,
		IReadOnlyList<ErasureException> retainedData)
	{
		ArgumentNullException.ThrowIfNull(retainedData);

		return new ErasureContributorResult
		{
			Success = false,
			ErrorMessage = errorMessage,
			RetainedData = [.. retainedData],
		};
	}
}
