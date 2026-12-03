// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Security.Claims;

using Excalibur.A3.Authentication;
using Excalibur.Dispatch;

namespace Excalibur.A3;

/// <summary>
/// Identity of the caller a message is being handled for: who they are, and which tenant they belong to.
/// </summary>
/// <remarks>
/// <para>
/// <b>This type holds no authorization policy, and constructing it performs no I/O.</b> It previously
/// required a fully-resolved <c>IAuthorizationPolicy</c>, which could only be produced by reading a grant
/// store — so building an identity object on the dispatch path blocked a thread-pool thread. Asking what
/// a caller MAY DO belongs to the authorization policy provider; this answers only who they ARE.
/// </para>
/// </remarks>
public sealed class AccessToken : IAccessToken
{
	private readonly IAuthenticationToken _authenticationToken;

	/// <summary>
	/// Initializes a new instance of the <see cref="AccessToken" /> class for the caller identified by
	/// <paramref name="authenticationToken" />, in the ambient tenant.
	/// </summary>
	/// <param name="authenticationToken"> The authentication token for the user. </param>
	/// <param name="tenantContext"> Supplies the ambient tenant the caller belongs to. </param>
	/// <remarks>
	/// <b>The tenant is read ONCE, here, from the same ambient source the authorization policy provider
	/// reads.</b> One source means the token's tenant and the policy's tenant cannot disagree; two sources
	/// would need something to fold between them, and the fold is where the defect lives. Capturing it
	/// also means two reads of one token always agree, even if an enclosing tenant scope changes.
	/// </remarks>
	public AccessToken(IAuthenticationToken authenticationToken, ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(authenticationToken);
		ArgumentNullException.ThrowIfNull(tenantContext);

		_authenticationToken = authenticationToken;
		TenantId = tenantContext.TenantId ?? string.Empty;
	}

	private AccessToken(IAuthenticationToken authenticationToken, string tenantId)
	{
		_authenticationToken = authenticationToken;
		TenantId = tenantId;
	}

	/// <inheritdoc />
	public AuthenticationState AuthenticationState => _authenticationToken.AuthenticationState;

	/// <inheritdoc />
	public string? Jwt { get => _authenticationToken.Jwt; set => _authenticationToken.Jwt = value; }

	/// <inheritdoc />
	public IEnumerable<Claim>? Claims => _authenticationToken.Claims;

	/// <inheritdoc />
	public string? FirstName => _authenticationToken.FirstName;

	/// <inheritdoc />
	public string? LastName => _authenticationToken.LastName;

	/// <inheritdoc />
	public string FullName => _authenticationToken.FullName;

	/// <inheritdoc />
	public string? Login => _authenticationToken.Login;

	/// <inheritdoc />
	public string TenantId { get; }

	/// <inheritdoc />
	string IAccessToken.UserId => _authenticationToken.UserId ?? string.Empty;

	/// <inheritdoc />
	string? IAuthenticationToken.UserId => _authenticationToken.UserId;

	/// <summary>
	/// Creates an <see cref="AccessToken" /> from the provided user and tenant identifiers.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The tenant is ASSERTED by the caller here, not read from ambient context</b>, which is the one
	/// honest difference from the constructor: a caller supplying identifiers is stating who the caller
	/// is, rather than observing who they are. Use this where you hold the identity already and no
	/// request scope carries it.
	/// </para>
	/// <para>
	/// <b>A null or whitespace <paramref name="userId" /> yields an ANONYMOUS token</b> rather than an
	/// error — an absent identity is a state this type models, not a failure. The null is preserved
	/// rather than normalised, so an empty user id stays distinguishable from an absent one.
	/// </para>
	/// <para>
	/// This token answers no grant questions, because no access token does: ask an authorization policy
	/// provider. It previously carried grant members that denied unconditionally on this path, which was
	/// indistinguishable from a real denial — removing them removes the false answer rather than hiding
	/// it.
	/// </para>
	/// </remarks>
	/// <param name="userId"> The user identifier, or <see langword="null" /> for an anonymous caller. </param>
	/// <param name="tenantId"> The tenant identifier. </param>
	/// <returns> An <see cref="AccessToken" /> carrying the supplied identity. </returns>
	public static AccessToken FromValues(string? userId, string tenantId) =>
		new(new BasicAuthenticationToken(userId), tenantId);

	/// <inheritdoc />
	public bool IsAnonymous() => !IsAuthenticated();

	/// <inheritdoc />
	public bool IsAuthenticated() => AuthenticationState == AuthenticationState.Authenticated;

	private sealed class BasicAuthenticationToken(string? id) : IAuthenticationToken
	{
		public AuthenticationState AuthenticationState { get; } = string.IsNullOrWhiteSpace(id)
			? AuthenticationState.Anonymous
			: AuthenticationState.Authenticated;

		public string? Jwt { get; set; }

		public IEnumerable<Claim>? Claims => null;

		public string? FirstName => null;

		public string? LastName => null;

		public string FullName => string.Empty;

		public string? Login => null;

		public string? UserId { get; } = id;

		public bool IsAnonymous() => AuthenticationState == AuthenticationState.Anonymous;

		public bool IsAuthenticated() => AuthenticationState == AuthenticationState.Authenticated;
	}

}
