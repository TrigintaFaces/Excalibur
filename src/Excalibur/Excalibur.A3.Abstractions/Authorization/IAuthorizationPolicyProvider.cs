// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.A3.Authorization;

/// <summary>
/// Provides functionality to retrieve an authorization policy for the current user.
/// </summary>
/// <remarks>
/// <para>
/// <b>TWO AMBIENT PRECONDITIONS, AND THEY ARE BINDING.</b> <c>GetPolicyAsync</c> requires an ambient
/// authenticated principal AND an ambient tenant to be established before it is called. Neither is a
/// parameter, so neither is visible in the signature, and the generic
/// <see cref="IPolicyProvider{TPolicy}" /> this derives from cannot state them -- a non-authorization
/// specialization of that interface would have no such obligation, so the requirement belongs here, on
/// the authorization-specific contract.
/// </para>
/// <para>
/// <b>An unmet precondition surfaces as a FAULTED TASK carrying
/// <see cref="System.InvalidOperationException" /></b>, not as a synchronous throw. Implementations are
/// deliberately <c>async</c> so this reaches a caller who calls first and awaits later, which is the
/// normal contract for a task-returning method. Handle it as a definitive "not authorized" rather than
/// as a server fault: a caller whose identity or tenant could not be resolved has not been denied by
/// policy, but neither can it be granted anything, and failing closed is the only safe reading.
/// </para>
/// <para>
/// <b>Distinguish it from a store outage.</b> A missing principal or tenant is a caller-side
/// precondition and is the exception above. A transient failure reaching the grant store throws a
/// store-specific exception instead, which is an honest server fault and should be allowed to surface.
/// Catching both as one loses that distinction, and the two want opposite handling.
/// </para>
/// <para>
/// <b>The returned policy is a SNAPSHOT taken at the moment of acquisition</b>, not a live view. It does
/// not observe a grant revoked after it was built. A caller that must not act on a stale authorization
/// re-acquires rather than caching one, and implementations are required to return a policy no older
/// than any revocation committed before the call -- including for a second call within the same scope.
/// </para>
/// </remarks>
public interface IAuthorizationPolicyProvider : IPolicyProvider<IAuthorizationPolicy>;
