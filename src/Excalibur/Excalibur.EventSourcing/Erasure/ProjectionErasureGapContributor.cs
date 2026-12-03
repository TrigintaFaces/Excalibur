// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.EventSourcing.Projections;

namespace Excalibur.EventSourcing.Erasure;

/// <summary>
/// Names the registered projections an erasure could not reach, so the certificate cannot say
/// Completed while a read model still carries the data subject's material.
/// </summary>
/// <remarks>
/// <para>
/// <b>This contributor erases nothing, on purpose.</b> It reports the RESIDUE of an erasure that does
/// now reach read models: a projection whose id is the aggregate id is cleared per aggregate as part of
/// the erasure, and this names the ones that could not be — a projection registering a <c>KeyedBy</c>
/// selector folds many aggregates into one row, so replaying a single aggregate could not produce a
/// correct row for such a key. That residue is a real gap, and the failure this type prevents is not
/// the gap — it is the gap being reported as success.
/// </para>
/// <para>
/// Superseded wording, quoted so a reader who inherited it recognises it: "It exists because the
/// framework cannot yet propagate an erasure to a materialized read model: erasure tombstones the event
/// rows in place and appends nothing, so a projection that already folded the subject's events is never
/// told and keeps the data indefinitely." That was true of every projection when written. It is now
/// true only of the keyed ones, which is why this report names them instead of reporting all of them.
/// </para>
/// <para>
/// <b>Why a failing contributor rather than a declared location.</b> The coverage gate is conservative
/// over the inventory it is GIVEN: an uncovered location forces a non-Completed outcome. But coverage
/// is judged over locations the consumer's own inventory DISCOVERED, and nothing declares a projection
/// store as one. So on a default composition there was no projection to be uncovered about, and the
/// certificate reported Completed with every read model untouched. A contributor that reports failure
/// reaches the same fail-closed path through machinery that already exists, needs no new abstraction,
/// and is replaced — not merely satisfied — by the real one when erasure learns to notify.
/// </para>
/// <para>
/// <b>It declares NO covered store kinds, and that is load-bearing.</b> Declaring
/// <c>DataStoreKind.Projection</c> would mark projection locations COVERED, which is the exact lie this
/// removes: a marker must never be separable from the wiring it attests.
/// </para>
/// <para>
/// <b>It stands down when a consumer has solved this themselves.</b> If any other registered
/// contributor declares coverage of <see cref="DataStoreKind.Projection"/>, this one reports success
/// having done nothing and discharges nothing — the consumer's contributor is then the one the gate
/// judges. Without that, a consumer who built projection erasure could never obtain a Completed
/// certificate, which converts a visible gap into a permanent stall.
/// </para>
/// </remarks>
internal sealed class ProjectionErasureGapContributor : IErasureContributor
{
	private readonly IServiceProvider _serviceProvider;

	/// <summary>
	/// Initializes a new instance of the <see cref="ProjectionErasureGapContributor"/> class.
	/// </summary>
	/// <param name="serviceProvider">
	/// Resolves the projection registry and the sibling contributors, both read at erasure time rather
	/// than at construction: registration order is not knowable here, and resolving the contributor
	/// enumerable during construction would re-enter the enumerable this instance belongs to.
	/// </param>
	public ProjectionErasureGapContributor(IServiceProvider serviceProvider) =>
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));

	/// <inheritdoc/>
	public string Name => "ProjectionErasureGap";

	/// <inheritdoc/>
	/// <remarks>
	/// Deliberately EMPTY. This contributor covers nothing, and saying otherwise would mark projection
	/// locations covered by the very thing that declares it cannot cover them.
	/// </remarks>
	public IReadOnlySet<DataStoreKind> CoveredStoreKinds { get; } = new HashSet<DataStoreKind>();

	/// <inheritdoc/>
	public Task<ErasureContributorResult> EraseAsync(
		ErasureContributorContext context,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(context);

		// No PERSISTED projections registered: there is no read model holding anything, so nothing is
		// reported. This is the liveness half — without it, every host on this framework would be
		// unable to obtain a Completed certificate whether or not it had a single read model.
		//
		// EPHEMERAL projections are excluded deliberately and it is not a convenience. An ephemeral
		// projection is COMPUTED ON DEMAND from the stream and persists no row, so once the events are
		// tombstoned the next computation carries none of the subject's data — there is nothing left
		// for an erasure to miss. Reporting a gap for one would be a false partial, and a control that
		// fires when it should not is as wrong as one that stays silent when it should: an operator who
		// sees it on every erasure stops reading it.
		// ONE computation, shared with the pre-flight a consumer can ask BEFORE executing. Two copies of
		// this chain would drift the first time either was edited, and a pre-flight that disagreed with the
		// execution would be worse than none: a consumer decides whether to proceed with an irreversible
		// operation on its answer.
		var unreached = ProjectionErasureCoverage.Unreached(_serviceProvider, context.Scope);

		// Nothing to report: no projection persists a row, every persisted one is cleared per aggregate when
		// its events are tombstoned, or a consumer has taken the responsibility on with their own
		// contributor. The shared computation collapses all three into an empty list.
		if (unreached.Count == 0)
		{
			return Task.FromResult(ErasureContributorResult.Succeeded(0));
		}

		// NAMED, never counted. A controller discharging an Article 17 request has to deal with these read
		// models by hand, so the one thing the report must carry is WHICH ones. A count tells them nothing
		// they can act on.
		var reason = ProjectionErasureCoverage.Reason(context.Scope);

		return Task.FromResult(new ErasureContributorResult
		{
			Success = false,
			RecordsAffected = 0,
			ErrorMessage =
				"Registered projection(s) still hold this data subject's material: "
				+ string.Join(", ", unreached)
				+ ". " + reason
				+ " This erasure is therefore PARTIAL, not complete. Register your own IErasureContributor "
				+ "declaring DataStoreKind.Projection to take over this responsibility and silence this "
				+ "report.",
		});
	}

}
