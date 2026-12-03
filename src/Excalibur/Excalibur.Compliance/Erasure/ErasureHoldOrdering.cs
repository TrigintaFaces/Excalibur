// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance.Erasure;

/// <summary>
/// Presented by one of the framework's own stores, through its <c>GetService</c> member, to name the
/// database in which it orders a legal hold coming into force against a key's destruction decision.
/// </summary>
/// <remarks>
/// <para>
/// <b>Internal, and for the framework's own stores only.</b> The ordering rests on a lock both stores take,
/// and the lock is private to each provider: a store written outside this framework has no way to take it,
/// so it has no way to keep the promise this capability makes. Keeping the type internal makes that
/// inexpressible rather than merely documented.
/// </para>
/// <para>
/// <b>The object that presents this IS the lock.</b> A legal-hold store answers with the same object it
/// takes the lock through, and that object can only be made by the provider's lock-taking code, from a
/// connection that names its database. So a store cannot name a domain it holds no lock for.
/// </para>
/// <para>
/// <b>What two equal domains mean.</b> A legal-hold store that presents one takes the lock exclusively for
/// every hold it writes, placement and update alike. An erasure store that presents
/// <see cref="IHoldOrderedKeyDestructionStore"/> takes it shared around each key's destruction decision. A
/// hold write that commits before a key's decision commits is therefore always seen by that decision.
/// </para>
/// <para>
/// <b>What it never means.</b> It cannot recall a destruction already sent to the key provider.
/// </para>
/// </remarks>
internal interface IErasureHoldOrdering
{
	/// <summary>
	/// Gets an identifier of the database this store orders hold writes and destruction decisions in.
	/// </summary>
	/// <value>
	/// Built from the server and the EXPLICITLY NAMED database of the store's connection. Compared ordinally,
	/// never persisted. Two spellings of one server (a host name and its address, say) give two values, so
	/// the comparison can miss an ordering that would have been sound; it never claims one that is not.
	/// </value>
	string OrderingDomain { get; }
}

/// <summary>What a hold-ordered staging of one key's destruction decision established.</summary>
internal enum HoldOrderedStageOutcome
{
	/// <summary>Nothing decided this. Never returned; reachable only from a default value.</summary>
	NotDetermined = 0,

	/// <summary>No hold was in force when the decision committed, and the generation is staged.</summary>
	Staged = 1,

	/// <summary>
	/// A hold was in force when the decision was taken. Nothing was staged and the key must not be sent for
	/// destruction. Reported in preference to <see cref="ClaimLost"/>: the hold is read before the claim is
	/// tested, so a superseded caller under a hold is told about the hold.
	/// </summary>
	Held = 2,

	/// <summary>The caller no longer holds the request's claim. Nothing was staged and the caller must stop.</summary>
	ClaimLost = 3,

	/// <summary>The caller presented a seal it no longer holds. Nothing was staged and the caller must stop.</summary>
	SealLost = 4,
}

/// <summary>
/// The capability of one of the framework's own erasure stores to commit a key's destruction decision in a
/// transaction which holds the ordering lock while the legal-hold store is read.
/// </summary>
internal interface IHoldOrderedKeyDestructionStore : IErasureHoldOrdering
{
	/// <summary>
	/// Stages the generation about to be destroyed at <paramref name="keyHandle"/> unless a legal hold is in
	/// force. The hold is read, and the staged row committed, while one transaction holds the lock that hold
	/// writes in the same database wait for.
	/// </summary>
	/// <param name="requestId">The request whose pass is about to destroy the key.</param>
	/// <param name="keyHandle">The key handle whose material is about to be destroyed.</param>
	/// <param name="keyGeneration">The generation of the material about to be destroyed.</param>
	/// <param name="claimIdentity">The identity of the claim the caller holds on the request.</param>
	/// <param name="seal">
	/// The seal the caller holds on the data subject, or <see langword="null"/> when it holds none. When
	/// given, the staged row is written only while the subject is still sealed by it.
	/// </param>
	/// <param name="isHeldAsync">
	/// Reads the legal-hold store and answers whether a hold covers this request's data subject. Invoked
	/// EXACTLY ONCE, after the ordering lock is held and before the staged row is written. <b>It must only
	/// read.</b> It runs while this store's transaction holds the ordering lock, so a callback that places or
	/// updates a hold waits on that lock for ever, and one that writes to this database on another connection
	/// can deadlock against the staged row.
	/// </param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>
	/// <see cref="HoldOrderedStageOutcome.Held"/> when a hold was in force, whatever the state of the claim;
	/// otherwise <see cref="HoldOrderedStageOutcome.ClaimLost"/> when another claim has superseded the
	/// caller's; otherwise <see cref="HoldOrderedStageOutcome.Staged"/>. Nothing is staged in the first two.
	/// </returns>
	/// <exception cref="KeyNotFoundException">No such request exists in this tenant.</exception>
	Task<HoldOrderedStageOutcome> StageKeyDestructionUnlessHeldAsync(
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		string claimIdentity,
		ErasureSealGrant? seal,
		Func<CancellationToken, Task<bool>> isHeldAsync,
		CancellationToken cancellationToken);
}

/// <summary>
/// Whether a legal hold coming into force is ordered against each key's destruction decision in this
/// composition, and if not, why not.
/// </summary>
/// <param name="InForce">Whether the ordering exists.</param>
/// <param name="Reason">One sentence an operator can act on.</param>
/// <param name="NothingToOrder">
/// Whether the deployment declares it operates no legal holds, in which case the absence is not worth a line
/// in a log.
/// </param>
internal sealed record ErasureHoldOrderingState(bool InForce, string Reason, bool NothingToOrder = false)
{
	/// <summary>
	/// Decides the state from what each store says about itself, and hands back the erasure store's ordered
	/// staging when the ordering is in force.
	/// </summary>
	/// <remarks>
	/// BOTH HALVES OR NEITHER. The erasure store taking its lock means nothing unless hold writes take the
	/// same lock in the same database, so the ordering is switched on by comparing two domains and by nothing
	/// a host can set.
	/// </remarks>
	public static ErasureHoldOrderingState Describe(
		IErasureStore store,
		ILegalHoldService legalHoldService,
		out IHoldOrderedKeyDestructionStore? orderedStore)
	{
		ArgumentNullException.ThrowIfNull(store);
		ArgumentNullException.ThrowIfNull(legalHoldService);

		orderedStore = null;

		if (legalHoldService is NoLegalHoldsService)
		{
			return new(false, "This deployment declares that it operates no legal holds, so there is nothing to order.", true);
		}

		if (store.GetService(typeof(IHoldOrderedKeyDestructionStore)) is not IHoldOrderedKeyDestructionStore ordered)
		{
			return new(
				false,
				$"The erasure store ({store.GetType().Name}) presents no hold ordering: it is not one of the "
				+ "framework's SQL Server or PostgreSQL stores, or its connection string does not name its database.");
		}

		if (legalHoldService is not LegalHoldService holds)
		{
			return new(
				false,
				$"The registered legal-hold service ({legalHoldService.GetType().Name}) is not the framework's "
				+ "own, so it is decorated or replaced and the hold store behind it cannot be asked where it orders.");
		}

		if (holds.HoldOrderingDomain is not { } holdDomain)
		{
			return new(
				false,
				"The legal-hold store presents no hold ordering: it is not one of the framework's SQL Server or "
				+ "PostgreSQL stores, or its connection string does not name its database.");
		}

		if (!string.Equals(ordered.OrderingDomain, holdDomain, StringComparison.Ordinal))
		{
			return new(
				false,
				$"The erasure store orders in '{ordered.OrderingDomain}' and the legal-hold store in '{holdDomain}'. "
				+ "They are different databases, or one database whose server is spelled two ways in the two "
				+ "connection strings; spell it the same way in both to have the ordering.");
		}

		orderedStore = ordered;
		return new(true, $"Legal holds and key destruction decisions are ordered in '{holdDomain}'.");
	}
}
