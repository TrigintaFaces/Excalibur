// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Options.Middleware;

/// <summary>
/// Configuration options for authentication middleware.
/// </summary>
public sealed class AuthenticationOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether authentication is enabled.
	/// </summary>
	/// <value> Default is true. </value>
	public bool Enabled { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether authentication is required for all messages.
	/// </summary>
	/// <value> Default is true. </value>
	public bool RequireAuthentication { get; set; } = true;

	/// <summary>
	/// Gets or sets the default authentication scheme.
	/// </summary>
	/// <value> Default is "Bearer". </value>
	public string DefaultScheme { get; set; } = "Bearer";

	/// <summary>
	/// Gets or sets the header name containing the authentication token.
	/// </summary>
	/// <value> Default is "Authorization". </value>
	public string TokenHeader { get; set; } = "Authorization";

	/// <summary>
	/// Gets or sets a value indicating whether to enable authentication caching.
	/// </summary>
	/// <value> Default is true. </value>
	public bool EnableCaching { get; set; } = true;

	/// <summary>
	/// Gets or sets the longest time an authentication result is served from cache.
	/// </summary>
	/// <remarks>
	/// An entry never outlives the token it was built from: when the authenticated principal carries an
	/// <c>exp</c> claim, the entry expires at that instant if it comes first. A token revoked at its issuer is
	/// still accepted until its entry expires, so this value is also the revocation latency.
	/// </remarks>
	/// <value> Default is 5 minutes. </value>
	public TimeSpan CacheDuration { get; set; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets or sets the maximum number of cached authentications.
	/// </summary>
	/// <remarks>
	/// When the cache is full, expired entries are dropped first and otherwise the entry closest to expiry
	/// makes room. A value of zero or less stores nothing.
	/// </remarks>
	/// <value> Default is 1000. </value>
	public int MaxCacheSize { get; set; } = 1000;

	/// <summary>
	/// Gets or sets message types that allow anonymous access.
	/// </summary>
	/// <value>The current <see cref="AllowAnonymousForTypes"/> value.</value>
	public string[]? AllowAnonymousForTypes { get; set; }
}
