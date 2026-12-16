// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Delivery.Pipeline;

/// <summary>
/// Refuses a pipeline in which tenant context would be read before it is established.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is one type rather than a line in each consumer.</b> It is a single correctness rule
/// over a list that two consumers read: the pipeline, and the invoker the dispatcher actually executes.
/// Written once in each, the two copies drift, and the copy that stops matching is the one nobody
/// notices — because a pipeline that fails to refuse looks exactly like a pipeline with nothing to
/// refuse.
/// </para>
/// <para>
/// <b>CAPABILITY IS READ AT TYPE LEVEL, THROUGH THE IDENTITY HELPER. This is the whole correctness of
/// the rule and it is easy to undo by accident.</b> A pipeline entry is frequently not the middleware:
/// a middleware registered <c>Scoped</c> is replaced by a per-dispatch stand-in that holds no instance
/// at all, <c>UseAt&lt;T&gt;(stage)</c> wraps it, and <c>ForMessageKinds(...).Use&lt;T&gt;()</c> wraps it
/// again. None of those wrappers implements the capability markers. So an instance test —
/// <c>entry is IEstablishesTenantContext</c> — is <b>false for a middleware that does establish tenant
/// context</b>, and the rule silently concludes there is no ordering relation to enforce.
/// </para>
/// <para>
/// That is not hypothetical: the framework's own tenant establisher is registered <c>TryAddScoped</c>,
/// so in any host with a service-scope factory it always arrives wrapped. An instance-level test makes
/// this rule unreachable in essentially every real application while leaving it green under tests that
/// construct the pipeline from bare, undecorated doubles.
/// </para>
/// <para>
/// <see cref="MiddlewareIdentity.TypeOf"/> resolves an entry to the type it stands for, which is what
/// the capability question is actually about. <c>IsAssignableFrom</c> over a <see cref="Type"/> already
/// in hand performs no member reflection and is safe under trimming and ahead-of-time compilation.
/// </para>
/// <para>
/// <b>SCOPE, held deliberately narrow.</b> This is the one constraint the stage enum cannot express.
/// Constraints that ARE structural — deduplication before side effects, Processing before
/// PostProcessing — are left to the enum, so there is one source of truth per property.
/// </para>
/// <para>
/// <b>IT IS CHECKED PER MESSAGE KIND, because execution filters by kind and the full set is the wrong
/// population.</b> Filtering preserves relative order, so it cannot reorder a pair this rule has already
/// accepted — for any subsequence the last establisher moves no later and the first reader moves no
/// earlier, so the accepted inequality survives. What filtering CAN do is remove the establisher and
/// keep the reader, and then the reader runs with nothing to establish tenancy for it. A full-set check
/// reports that as having no ordering relation to violate, which is backwards for a subsequence the
/// reader really does execute in.
/// </para>
/// <para>
/// <b>Every reachable kind value is checked, not one per flag.</b> A message type implementing more than
/// one of the message interfaces yields more than one flag, so the kinds a dispatch presents range over
/// every non-empty combination. Checking one value per flag is complete only if the applicability
/// predicate is monotone in the kind set, and the predicate is a consumer-replaceable service. The loop
/// is therefore derived from the enum rather than written out, so a new kind widens it without anyone
/// remembering to.
/// </para>
/// <para>
/// <b>It asks the REGISTERED applicability strategy, never a copy of the default one.</b> Replicating the
/// predicate would make the verified population drift from the executed population the moment a consumer
/// supplies their own strategy — the same defect this rule is about, one level up.
/// </para>
/// <para>
/// <b>GRANDFATHERED, and stated so nobody reads it as an absence of risk.</b> A reader with no
/// establisher ANYWHERE is still accepted. It is the same reachable state as a reader whose establisher
/// was filtered away — the reader runs, nothing establishes, it observes no tenant — and it is accepted
/// only because it was a deliberate prior choice and refusing it now would reject compositions that run
/// today. The refusal below therefore turns on whether an establisher the consumer registered has been
/// filtered out from under their reader, which is a divergence from what they wrote.
/// </para>
/// <para>
/// <b>KNOWN GAP, recorded rather than silently accepted.</b> Capability is read from the type an entry
/// stands for, and for an entry built by an opaque factory that type is a probe result rather than a
/// fact — <c>MiddlewareIdentity.IsRouting</c> declines to trust it for exactly this reason
/// (<c>ScopeResolvedMiddleware { HasKnownType: false }</c>) and the capability test here does not. So a
/// tenant establisher or reader registered through an opaque factory may be classified from a type that
/// is not the one that executes. Failing closed on it would refuse compositions that run today, which is
/// a contract question and is deliberately not decided here.
/// </para>
/// </remarks>
internal static class TenantOrderingRule
{
	/// <summary>
	/// Returns <paramref name="middlewares"/> unchanged once the tenant-ordering rule has been checked
	/// against the order those middleware will execute in.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>It returns the list so the check cannot be separated from the value.</b> The caller assigns
	/// the result, so a pipeline list cannot be published to a consumer without having been verified —
	/// removing the rule means removing the call that produces the value being assigned, which does not
	/// survive review the way a deleted statement does. This is the same shape as composing a floor with
	/// <c>min</c>: the unsafe outcome is not merely discouraged, it has no expression.
	/// </para>
	/// <para>
	/// The input is in registration order; execution order is by effective stage. The check is therefore
	/// run over an ordered copy, and the caller's list is returned untouched for the consumers that sort
	/// it themselves.
	/// </para>
	/// </remarks>
	/// <param name="middlewares"> The resolved middleware, in registration order. </param>
	/// <param name="applicabilityStrategy">
	/// The strategy execution will filter with, so the verified population is the executed one.
	/// </param>
	/// <returns> The same list, unmodified. </returns>
	/// <exception cref="InvalidOperationException">
	/// A middleware that reads tenant context would execute before the last middleware that establishes
	/// it, or would execute for a message kind the establisher is filtered out of.
	/// </exception>
	public static IReadOnlyList<IDispatchMiddleware> Verified(
		IReadOnlyList<IDispatchMiddleware> middlewares,
		IMiddlewareApplicabilityStrategy applicabilityStrategy)
	{
		ArgumentNullException.ThrowIfNull(middlewares);
		ArgumentNullException.ThrowIfNull(applicabilityStrategy);

		Verify(InExecutionOrder(middlewares), applicabilityStrategy);
		return middlewares;
	}

	/// <summary>
	/// Sorts into execution order, checks the rule, and returns the sorted array.
	/// </summary>
	/// <param name="middlewares"> The middleware, in registration order. </param>
	/// <param name="applicabilityStrategy">
	/// The strategy execution will filter with, so the verified population is the executed one.
	/// </param>
	/// <returns> The middleware in execution order. </returns>
	/// <exception cref="InvalidOperationException">
	/// A middleware that reads tenant context would execute before the last middleware that establishes
	/// it, or would execute for a message kind the establisher is filtered out of.
	/// </exception>
	public static IDispatchMiddleware[] OrderAndVerify(
		IEnumerable<IDispatchMiddleware> middlewares,
		IMiddlewareApplicabilityStrategy applicabilityStrategy)
	{
		ArgumentNullException.ThrowIfNull(middlewares);
		ArgumentNullException.ThrowIfNull(applicabilityStrategy);

		var ordered = InExecutionOrder([.. middlewares]);
		Verify(ordered, applicabilityStrategy);
		return ordered;
	}

	/// <summary>
	/// Orders by effective stage, stably, so equal stages keep registration order.
	/// </summary>
	/// <remarks>
	/// Keyed identically to the sort the invoker runs, so the order verified here is the order that
	/// executes. Both are stable and both key on <c>Stage ?? End</c>, so they produce the same
	/// permutation for the same input.
	/// </remarks>
	private static IDispatchMiddleware[] InExecutionOrder(IReadOnlyList<IDispatchMiddleware> middlewares) =>
		[.. middlewares.OrderBy(static m => (int?)m.Stage ?? (int)DispatchMiddlewareStage.End)];

	private static void Verify(IDispatchMiddleware[] ordered, IMiddlewareApplicabilityStrategy strategy)
	{
		var lastEstablisher = Array.FindLastIndex(ordered, static m => Declares<IEstablishesTenantContext>(m));
		if (lastEstablisher < 0)
		{
			// Nothing establishes tenant context anywhere, so no establisher can be filtered out from under
			// a reader and there is no ordering relation to violate. A reader registered with no establisher
			// at all is accepted -- see the grandfathered paragraph on this type.
			return;
		}

		var firstReader = Array.FindIndex(ordered, static m => Declares<IRequiresTenantContext>(m));
		if (firstReader < 0)
		{
			return;
		}

		if (firstReader >= lastEstablisher)
		{
			VerifyEveryMessageKind(ordered, strategy);
			return;
		}

		throw new InvalidOperationException(
			$"Middleware '{MiddlewareIdentity.TypeOf(ordered[firstReader]).Name}' declares "
			+ "IRequiresTenantContext but is ordered before "
			+ $"'{MiddlewareIdentity.TypeOf(ordered[lastEstablisher]).Name}', which declares "
			+ "IEstablishesTenantContext. It would run outside the ambient tenant scope and observe no "
			+ "tenant. Give the READER a LATER DispatchMiddlewareStage than the establisher, or give the "
			+ "ESTABLISHER an earlier one. Middleware execute in ascending stage order, so a reader that "
			+ "runs too early needs a HIGHER stage, not a lower one. Within one stage, the order is the "
			+ "order you added them, so an establisher and a reader sharing a stage are fixed by adding "
			+ "the establisher first.");
	}

	/// <summary>
	/// Checks, for every kind of message a dispatch can present, that filtering has not removed the
	/// establisher from under a reader that still runs.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Reached only once the full set has been accepted, which is what makes the per-kind pass this small:
	/// filtering cannot break an accepted ordering, so the only thing left to check is REMOVAL.
	/// </para>
	/// <para>
	/// <b>The all-kinds early-out is an optimisation, and it is safe rather than load-bearing.</b> It
	/// mirrors the one both execution paths take — they return the unfiltered set without consulting the
	/// strategy when no entry is kind-scoped — so it costs seven strategy calls nothing in the common case.
	/// It cannot change a verdict: the strategy is shown only an entry's applicable kinds and the
	/// dispatch's kinds, so when every entry reports <see cref="MessageKinds.All"/> no strategy can admit
	/// one entry and refuse another, and an asymmetric subsequence is unreachable. Measured, because the
	/// first version of this comment claimed the opposite: removing the early-out reddens no arm in
	/// <c>TenantContextOrderingShould</c>, and an arm written to catch its removal could not fail.
	/// </para>
	/// </remarks>
	/// <param name="ordered"> The middleware in execution order. </param>
	/// <param name="strategy"> The strategy execution filters with. </param>
	/// <exception cref="InvalidOperationException">
	/// For some message kind, a reader is applicable and no establisher is.
	/// </exception>
	private static void VerifyEveryMessageKind(
		IDispatchMiddleware[] ordered,
		IMiddlewareApplicabilityStrategy strategy)
	{
		if (Array.TrueForAll(ordered, static m => m.ApplicableMessageKinds == MessageKinds.All))
		{
			return;
		}

		// Every non-empty combination of the flags, derived from the enum: a message type implementing
		// several of the message interfaces presents several flags at once, and a replaceable predicate
		// need not agree with itself across combinations.
		for (var bits = 1; bits <= (int)MessageKinds.All; bits++)
		{
			var kinds = (MessageKinds)bits;

			IDispatchMiddleware? reader = null;
			var establisherApplies = false;

			foreach (var middleware in ordered)
			{
				if (!strategy.ShouldApplyMiddleware(middleware.ApplicableMessageKinds, kinds))
				{
					continue;
				}

				// The establisher test comes first, and the break is sound because the full-set check has
				// already placed every reader at or after every establisher: if an establisher applies here,
				// no applicable reader precedes it, so there is nothing left to find.
				if (Declares<IEstablishesTenantContext>(middleware))
				{
					establisherApplies = true;
					break;
				}

				if (reader is null && Declares<IRequiresTenantContext>(middleware))
				{
					reader = middleware;
				}
			}

			if (establisherApplies || reader is null)
			{
				continue;
			}

			throw new InvalidOperationException(
				$"Middleware '{MiddlewareIdentity.TypeOf(reader).Name}' declares IRequiresTenantContext and "
				+ $"applies to messages of kind {kinds}, but every middleware declaring "
				+ "IEstablishesTenantContext is filtered out for that kind. It would run with nothing to "
				+ "establish tenant context and observe no tenant, silently. The composition is refused "
				+ "because the establisher you registered does not reach this reader -- a message kind "
				+ "filter removed it. Scope the READER to the message kinds it is actually for with "
				+ "ForMessageKinds(...), or widen the ESTABLISHER to cover the kinds the reader runs for. "
				+ "Widening the establisher is the right fix only if tenant context genuinely applies to "
				+ "those messages; otherwise narrow the reader.");
		}
	}

	/// <summary>
	/// Whether the middleware an entry stands for declares <typeparamref name="TCapability"/>.
	/// </summary>
	/// <remarks>
	/// Asks the question of the TYPE the entry represents, never of the entry, which may be a decorator
	/// or a per-dispatch stand-in carrying no instance.
	/// </remarks>
	/// <typeparam name="TCapability"> The capability marker interface. </typeparam>
	/// <param name="middleware"> The pipeline entry. </param>
	/// <returns> <see langword="true"/> if the represented type declares the capability. </returns>
	private static bool Declares<TCapability>(IDispatchMiddleware middleware) =>
		typeof(TCapability).IsAssignableFrom(MiddlewareIdentity.TypeOf(middleware));
}
