// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// The arm that checks a provider's hand-written transition predicate against the one statement of the
/// rule, instead of this kit carrying a fourth copy of it.
/// </summary>
public abstract partial class ErasureStoreConformanceTestKit
{
	/// <summary>
	/// Drives every reachable (source, target) cell of the one-step transition relation through the real
	/// provider and requires its answer to agree with <c>ErasureTransitionAuthority</c>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// WHAT THIS IS FOR. The rule deciding which status write is legal from which prior status is written
	/// three times in this framework — T-SQL, the Npgsql dialect, and C# — and it has to be, because the
	/// test lives inside each provider's single conditional UPDATE and cannot be lifted out without
	/// turning it into check-then-act. So the achievable goal is not single authorship: it is that a
	/// DIVERGENCE between the three cannot ship undetected. This arm is that detector. The authority is
	/// the one statement; each provider renders it; this compares the rendering against the statement.
	/// </para>
	/// <para>
	/// WHAT IT COVERS, AND WHAT IT CANNOT. It enumerates the cells it can actually CONSTRUCT through the
	/// store's own public surface, and reports the rest as unreachable rather than passing over them
	/// silently. A cell is unreachable when the fixture cannot drive a request into the source status to
	/// begin with — several sources are only entered by claiming, and some by no public path at all. The
	/// count of covered cells is asserted to be non-trivial, because an implementation whose setup writes
	/// always fail would otherwise satisfy this arm by constructing nothing, which is the shape of a check
	/// that cannot fail.
	/// </para>
	/// <para>
	/// IT IS A ONE-STEP CHECK AND THAT IS ITS LIMIT. Both defects this subsystem had were sequence-shaped
	/// — a finished erasure was laundered back to <c>Scheduled</c> through an intermediate relabelling,
	/// and no single step on that path is illegal. An exhaustive enumeration of single steps cannot see
	/// such a path however many cells it covers. The sequence property is carried by the model at
	/// <c>spec/tla/ErasureStatusTransitions.tla</c>, and this arm is not a substitute for it.
	/// </para>
	/// <para>
	/// IT CHECKS THE TRANSITION CONCERN ONLY. A provider's predicate carries four further conjuncts — the
	/// tenant term, the expected-status comparison, the claim fence, and on SQL Server a length term
	/// beside the identity comparison that T-SQL's trailing-space semantics require and Postgres correctly
	/// omits. Those are deliberately NOT in the authority and are NOT compared here. Unifying a term a
	/// provider does not need is how a shipped outbox guarantee was broken in this repository once
	/// already, and the asymmetric length term is a case where forcing agreement would make one of the two
	/// providers wrong.
	/// </para>
	/// </remarks>
	public virtual async Task UpdateStatusAsync_EveryReachableTransition_ShouldAgreeWithTheAuthority()
	{
		var disagreements = new StringBuilder();
		var covered = 0;
		var unreachable = 0;

		foreach (var source in ErasureTransitionAuthority.AllStatuses)
		{
			foreach (var target in ErasureTransitionAuthority.AllStatuses)
			{
				var store = await CreateStoreForArmAsync().ConfigureAwait(false);
				var request = CreateErasureRequest();

				await store.SaveRequestAsync(request, DueForExecution, CancellationToken.None)
					.ConfigureAwait(false);

				// Enter the SOURCE status. Pending is the state a saved request already holds, so it needs
				// no write; anything else is driven by one unconditional write presenting the claim the
				// fence wants, because this arm is about the transition concern and not about the fence.
				string? identity = null;
				if (source != ErasureRequestStatus.Pending)
				{
					// Claiming is what puts a request in the custody status, and it is the only thing that
					// does. For every other source the claim is still taken first, so the fenced write that
					// enters the source status has an identity to present.
					identity = await ClaimForArmAsync(store, request.RequestId).ConfigureAwait(false);

					if (source != ErasureRequestStatus.InProgress)
					{
						var entered = await store.UpdateStatusAsync(
								request.RequestId, source, expectedStatus: null, "arm: enter source", identity,
								CancellationToken.None)
							.ConfigureAwait(false);

						if (entered != ErasureWriteOutcome.Applied)
						{
							unreachable++;
							continue;
						}

						// THAT WRITE ENDED CUSTODY. Every status write through this member does — taking
						// custody has one door and leaving it is implicit in reaching any outcome — so the
						// identity just used is now stale, and presenting it again answers ClaimLost rather
						// than exercising the transition rule. From every source but the custody one the
						// honest presentation is that NOBODY holds the request.
						identity = null;
					}
				}

				var before = await store.GetStatusAsync(request.RequestId, CancellationToken.None)
					.ConfigureAwait(false);

				if (before?.Status != source)
				{
					// The store accepted the write but does not report the status, or normalised it. Either
					// way this cell was not constructed, so counting it as covered would be a false green.
					unreachable++;
					continue;
				}

				var expected = ErasureTransitionAuthority.IsLegal(
					target,
					source,
					before.CompletedAt is not null,
					before.CancelledAt is not null);

				// A target the authority marks unwritable must be REJECTED AS A BAD ARGUMENT rather than
				// reported as a refused transition, because the caller's request is malformed and not
				// merely currently impossible. Asserting the throw is asserting a contract all three
				// providers implement identically; a provider that quietly refused instead would be a
				// divergence, and one that APPLIED it would open a second door into custody.
				if (!ErasureTransitionAuthority.IsWritableThroughUpdateStatus(target))
				{
					var threw = false;
					try
					{
						_ = await store.UpdateStatusAsync(
								request.RequestId, target, expectedStatus: null, "arm: attempt target", identity,
								CancellationToken.None)
							.ConfigureAwait(false);
					}
					catch (ArgumentException)
					{
						threw = true;
					}

					covered++;

					if (!threw)
					{
						_ = disagreements.Append(CultureInfo.InvariantCulture, $"  {source} -> {target}:")
							.Append(" the authority says this target is not writable through UpdateStatusAsync")
							.Append(" and must throw ArgumentException, but this store accepted the call.")
							.AppendLine();
					}

					continue;
				}

				var actual = await store.UpdateStatusAsync(
						request.RequestId, target, expectedStatus: null, "arm: attempt target",
						ErasureTransitionAuthority.IsFenceExempt(target) ? null : identity,
						CancellationToken.None)
					.ConfigureAwait(false);

				covered++;

				var applied = actual == ErasureWriteOutcome.Applied;
				if (applied != expected)
				{
					_ = disagreements.Append(CultureInfo.InvariantCulture, $"  {source} -> {target}")
						.Append(CultureInfo.InvariantCulture, $" (completedAt={before.CompletedAt is not null},")
						.Append(CultureInfo.InvariantCulture, $" cancelledAt={before.CancelledAt is not null}):")
						.Append(CultureInfo.InvariantCulture, $" the authority says {(expected ? "LEGAL" : "REFUSED")}")
						.Append(CultureInfo.InvariantCulture, $" and this store answered {actual}")
						.AppendLine();
				}
			}
		}

		if (covered < 20)
		{
			throw new TestFixtureAssertionException(
				$"This arm covered only {covered} transition cells and found {unreachable} unreachable, "
				+ "which is too few to establish anything. It is written to fail here rather than report a "
				+ "pass over a relation it never constructed: a provider whose setup writes are all refused "
				+ "would otherwise satisfy every assertion below by never reaching one. Check that "
				+ "UpdateStatusAsync and GetStatusAsync are both functional for this store before reading "
				+ "any other result from this kit.");
		}

		if (disagreements.Length > 0)
		{
			throw new TestFixtureAssertionException(
				$"This store's transition predicate disagrees with the authority on the following cells, "
				+ $"out of {covered} covered ({unreachable} unreachable):"
				+ Environment.NewLine + disagreements
				+ "Each line is a cell where this provider and the single statement of the rule give "
				+ "different answers. One of the two is wrong, and the rule is written three times in this "
				+ "framework — T-SQL, Npgsql and C# — so a divergence here is the defect class this arm "
				+ "exists to catch: the same mechanism had to be fixed per provider repeatedly, and 79% of "
				+ "commits touching one SQL store touched the other in the same commit.");
		}
	}
}
