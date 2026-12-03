// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.Hosting.AspNetCore;

using Microsoft.AspNetCore.Http;

namespace Excalibur.Dispatch.Hosting.AspNetCore.Tests;

/// <summary>
/// A request-supplied tenant identifier with leading or trailing whitespace is refused, from every
/// source the resolver reads; it is neither trimmed nor skipped in favour of a later source.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Hosting")]
public sealed class HttpContextTenantRefusesAPaddedIdentifierShould
{
	public static TheoryData<string> Padded => new() { "tenant-a ", " tenant-a", "tenant-a\t" };

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedRouteValue(string padded)
	{
		var httpContext = new DefaultHttpContext();
		httpContext.Request.RouteValues["tenantId"] = padded;

		_ = Should.Throw<UnauthorizedAccessException>(() => httpContext.TenantId());
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedQueryValueHeaderAndClaim(string padded)
	{
		var query = new DefaultHttpContext();
		query.Request.QueryString = QueryString.Create("tenantId", padded);
		_ = Should.Throw<UnauthorizedAccessException>(() => query.TenantId());

		var header = new DefaultHttpContext();
		header.Request.Headers["X-Tenant-Id"] = padded;
		_ = Should.Throw<UnauthorizedAccessException>(() => header.TenantId());

		var claim = new DefaultHttpContext
		{
			User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", padded)], "Bearer")),
		};
		_ = Should.Throw<UnauthorizedAccessException>(() => claim.TenantId());
	}

	[Fact]
	public void NotFallThroughToALaterSourceWhenAnEarlierOneIsPadded()
	{
		// The claim is well formed; the route value that outranks it is not. Resolving the claim instead
		// would silently answer a request for one tenant as another.
		var httpContext = new DefaultHttpContext
		{
			User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", "tenant-b")], "Bearer")),
		};
		httpContext.Request.RouteValues["tenantId"] = "tenant-a ";

		_ = Should.Throw<UnauthorizedAccessException>(() => httpContext.TenantId());
	}

	[Fact]
	public void StillResolveAnOrdinaryIdentifierAndAnAbsentOne()
	{
		// LIVENESS.
		var routed = new DefaultHttpContext();
		routed.Request.RouteValues["tenantId"] = "tenant-a";
		routed.TenantId().ShouldBe("tenant-a");

		var none = new DefaultHttpContext();
		none.Request.Host = new HostString("localhost");
		none.TenantId().ShouldBeNull();
	}
}
