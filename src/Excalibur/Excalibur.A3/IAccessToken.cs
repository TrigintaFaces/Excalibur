// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.A3.Authentication;

namespace Excalibur.A3;

/// <summary>
/// Identifies the caller a secured operation is being performed for: who they are, and which tenant they
/// belong to.
/// </summary>
/// <remarks>
/// <para>
/// <b>This contract answers WHO, never WHAT THEY MAY DO.</b> It carries no grant members, and that is
/// deliberate rather than an omission. A grant answer cannot be produced without reading a grant store,
/// and a member that must do I/O to answer a question about a value is not a member of that value — it
/// belongs to whatever owns the I/O, which is the authorization policy provider.
/// </para>
/// <para>
/// <b>To ask what a caller may do</b>, inject an authorization policy provider, acquire a policy ONCE,
/// and ask it as many questions as the decision needs. A policy is a snapshot taken at one instant, so
/// every answer from one acquisition is consistent with every other. Asking through N separate
/// acquisitions is not the same thing: a grant revoked between two of them yields a mixed verdict that
/// no single policy could ever produce — one grant honoured and its sibling denied inside one logical
/// decision.
/// </para>
/// <para>
/// Acquiring a policy requires an ambient principal and an ambient tenant, and reports their absence as
/// a faulted task rather than a synchronous throw. Treat that as a definitive "not authorized" and fail
/// closed; it is a caller-side precondition, not a server fault, and it is distinct from a transient
/// failure reaching the grant store.
/// </para>
/// </remarks>
public interface IAccessToken : IAuthenticationToken
{
	/// <summary>
	/// Gets the user identifier associated with the access token.
	/// </summary>
	/// <value>The user identifier as a string.</value>
	/// <remarks>
	/// <b>The <c>new</c> is load-bearing and must not be tidied away.</b> It narrows the inherited
	/// <see cref="IAuthenticationToken.UserId" />, which is nullable, to a non-nullable identifier: a
	/// caller this token describes always has one. Removing the keyword silently widens the contract back
	/// to nullable for every consumer.
	/// </remarks>
	new string UserId { get; }

	/// <summary>
	/// Gets the tenant the caller belongs to.
	/// </summary>
	/// <value>The tenant identifier as a string.</value>
	/// <remarks>
	/// <para>
	/// Declared here rather than inherited, because tenancy is a property of the CALLER rather than of
	/// authentication — the authentication contract carries no tenant member and acquiring one would push
	/// a tenancy concept onto every consumer who only wanted a principal. It is also not an authorization
	/// answer, which is why it stays while the grant members do not.
	/// </para>
	/// <para>
	/// <b>Captured once, when the token is created.</b> Two reads of the same token always agree, even if
	/// an enclosing tenant scope changes between them — a token describes one caller in one tenant at one
	/// instant, and a member that could answer differently twice would be the same incoherence this
	/// contract excludes by holding no grant members.
	/// </para>
	/// </remarks>
	string TenantId { get; }
}
