// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.EventSourcing.Projections;

namespace Excalibur.EventSourcing.Erasure;

/// <summary>
/// The ONE computation of which registered projections an erasure will not clear, shared by the
/// contributor that reports it after the fact and the pre-flight a consumer can ask beforehand.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is shared because a pre-flight that can DISAGREE with the execution is worse than no
/// pre-flight.</b> A consumer uses the answer to decide whether to proceed with an irreversible
/// operation; if the pre-flight named a different set from the one the erasure result goes on to name,
/// they would have based that decision on a number nothing stands behind. Two copies of this chain would
/// drift the first time either was edited, and the drift would be invisible — both would look correct in
/// isolation.
/// </para>
/// <para>
/// All four steps matter and they are in this order:
/// </para>
/// <list type="number">
/// <item><description>No projection registry resolves — nothing persists a read model, so nothing is
/// unreached.</description></item>
/// <item><description>No projection is unreached — every persisted one is cleared per aggregate when its
/// events are tombstoned.</description></item>
/// <item><description>Another contributor covers projections — the consumer has taken responsibility, so
/// naming the residue is theirs and this stands down.</description></item>
/// <item><description>Otherwise, the names.</description></item>
/// </list>
/// <para>
/// <b>The stand-down excludes by TYPE rather than by instance.</b> The contributor asking this question
/// must not answer for itself, and a pre-flight asking the same question holds no contributor instance to
/// compare against — so the rule is "any contributor that is not this framework's gap reporter". That is
/// also correct for the contributor's own case: a second registration of the same type covers nothing the
/// first does not.
/// </para>
/// </remarks>
internal static class ProjectionErasureCoverage
{
	/// <summary>
	/// Names the registered projections an erasure at <paramref name="scope"/> will not clear.
	/// </summary>
	/// <param name="serviceProvider">Resolves the projection registry and the sibling contributors.</param>
	/// <param name="scope">The scope the erasure will run at.</param>
	/// <returns>
	/// The projection type names, or an empty list when there is nothing to report — which covers both
	/// "every read model is cleared" and "a consumer's own contributor owns this".
	/// </returns>
	internal static IReadOnlyList<string> Unreached(IServiceProvider serviceProvider, ErasureScope scope)
	{
		ArgumentNullException.ThrowIfNull(serviceProvider);

		if (serviceProvider.GetService(typeof(IProjectionRegistry)) is not IProjectionRegistry registry)
		{
			return [];
		}

		var unreached = UnreachedFrom(registry, scope);

		return unreached.Count == 0 || AnotherContributorCoversProjections(serviceProvider)
			? []
			: unreached;
	}

	/// <summary>
	/// The scope-specific explanation that accompanies the names.
	/// </summary>
	/// <param name="scope">The scope the erasure ran, or will run, at.</param>
	/// <returns>A sentence a controller discharging the request can act on.</returns>
	internal static string Reason(ErasureScope scope) =>
		scope == ErasureScope.Selective
			? "This erasure names specific data categories, and event-store erasure is whole-aggregate, so "
				+ "it tombstoned nothing and no projection was cleared. Every persisted read model still "
				+ "holds whatever it folded."
			: "A projection keyed per aggregate is cleared as part of the erasure: its row is replayed from "
				+ "the tombstoned stream, so it keeps none of the subject's data. The projections named "
				+ "above cannot be, because each registers a KeyedBy selector — many aggregates fold into "
				+ "one row, and replaying a single aggregate could not produce a correct row for such a key. "
				+ "Rebuild those projections to clear the subject from them.";

	private static List<string> UnreachedFrom(IProjectionRegistry registry, ErasureScope scope)
	{
		var unreached = new List<string>();

		foreach (var registration in registry.GetAll())
		{
			// Ephemeral alone is excluded, and only because it persists NOTHING -- it is replayed from the
			// event store on demand, so there is no stored row to leave behind. Every other mode writes a
			// durable read model and therefore owes a reachability answer.
			//
			// TransactionalInline is NOT an edge of this, it is the whole mode: ProjectionBuilder grants a
			// clear delegate only to Async and Inline, so a TransactionalInline registration ALWAYS carries
			// a null one -- and a null delegate is this subsystem's declared refusal. Excluded from this
			// report it would instead be skipped in silence by the clear fan-out and never counted as
			// unreached, so an erasure would complete while an aggregate-local read model committed in the
			// event transaction still held the subject.
			if (registration.Mode is ProjectionMode.Ephemeral)
			{
				continue;
			}

			if (scope == ErasureScope.Selective || registration.ClearForAggregate is null)
			{
				unreached.Add(registration.ProjectionType.Name);
			}
		}

		return unreached;
	}

	private static bool AnotherContributorCoversProjections(IServiceProvider serviceProvider)
	{
		if (serviceProvider.GetService(typeof(IEnumerable<IErasureContributor>))
			is not IEnumerable<IErasureContributor> contributors)
		{
			return false;
		}

		foreach (var contributor in contributors)
		{
			if (contributor is not ProjectionErasureGapContributor
				&& contributor.CoveredStoreKinds.Contains(DataStoreKind.Projection))
			{
				return true;
			}
		}

		return false;
	}
}
