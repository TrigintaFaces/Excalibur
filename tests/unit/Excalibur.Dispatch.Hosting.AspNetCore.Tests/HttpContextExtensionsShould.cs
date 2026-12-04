// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.Hosting.AspNetCore;
using Excalibur.Dispatch.Messaging;

using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Excalibur.Dispatch.Hosting.AspNetCore.Tests;

/// <summary>
/// Tests for <see cref="HttpContextExtensions"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class HttpContextExtensionsShould : UnitTestBase
{
	#region CorrelationId Tests

	[Fact]
	public void CorrelationId_ThrowWhenHttpContextIsNull()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((HttpContext)null!).CorrelationId());
	}

	// LIVENESS. Nothing was supplied, so there is nothing to preserve: generating here is correct.
	[Fact]
	public void CorrelationId_GenerateOne_WhenNoHeader()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();

		// Act
		var correlationId = httpContext.CorrelationId();

		// Assert
		correlationId.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public void CorrelationId_ReturnHeaderValue_WhenPresent()
	{
		// Arrange
		var expected = Guid.NewGuid().ToString();
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CorrelationId] = expected;

		// Act
		var correlationId = httpContext.CorrelationId();

		// Assert
		correlationId.ShouldBe(expected);
	}

	/// <summary>
	/// A correlation id the caller chose is preserved exactly, whatever its shape.
	/// </summary>
	/// <remarks>
	/// This arm replaces <c>CorrelationId_ReturnNewGuid_WhenHeaderIsInvalidGuid</c>, which asserted the
	/// opposite — that a non-GUID header is discarded and a fresh id returned. That was the defect
	/// encoded as the requirement: a caller who sends <c>order-abc-123</c> and then searches their logs
	/// for it finds nothing, and no error was raised to tell them why. Correlation is a string
	/// everywhere else in this framework — the header, <c>MessageContext.CorrelationId</c>,
	/// <c>DomainEvent.CorrelationId</c> and the <c>NVARCHAR(64)</c> column that stores it — so there is
	/// nothing to parse and nothing to lose.
	/// </remarks>
	[Theory]
	[InlineData("order-abc-123")]
	[InlineData("trace/segment:7")]
	[InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")] // a W3C traceparent
	public void CorrelationId_PreserveANonGuidHeaderVerbatim(string supplied)
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CorrelationId] = supplied;

		// Act
		var correlationId = httpContext.CorrelationId();

		// Assert
		correlationId.ShouldBe(supplied);
	}

	/// <summary>
	/// An out-of-bounds header is ignored and an id generated; the request is not failed.
	/// </summary>
	/// <remarks>
	/// The value is untrusted request input that flows into a 64-character column and into OpenTelemetry
	/// baggage, which applies no bound of its own, so the bound has to be applied here. It is applied by
	/// ignoring the value rather than by throwing: correlation is not a security decision, and throwing
	/// would let any caller fail the endpoint with a header. It is not truncated either — a truncated id
	/// reads downstream as though it were whole.
	/// </remarks>
	[Theory]
	[InlineData(65)]
	[InlineData(5000)]
	public void CorrelationId_IgnoreAnOverLongHeaderAndGenerateInstead(int length)
	{
		// Arrange
		var supplied = new string('a', length);
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CorrelationId] = supplied;

		// Act
		var correlationId = httpContext.CorrelationId();

		// Assert
		correlationId.ShouldNotBe(supplied);
		correlationId.ShouldNotBeNullOrWhiteSpace();
		correlationId.Length.ShouldBeLessThanOrEqualTo(64);
	}

	[Fact]
	public void CorrelationId_IgnoreAHeaderCarryingControlCharacters()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CorrelationId] = "order\u0000abc";

		// Act
		var correlationId = httpContext.CorrelationId();

		// Assert
		correlationId.ShouldNotBe("order\u0000abc");
		correlationId.ShouldNotBeNullOrWhiteSpace();
	}

	// A boundary-exact value is ADMITTED: the cap is 64, not 63. Without this the bound arms above are
	// satisfied by an implementation that rejects everything.
	[Fact]
	public void CorrelationId_AdmitAHeaderOfExactlyTheMaximumLength()
	{
		// Arrange
		var supplied = new string('a', 64);
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CorrelationId] = supplied;

		// Act
		var correlationId = httpContext.CorrelationId();

		// Assert
		correlationId.ShouldBe(supplied);
	}

	#endregion

	#region CausationId Tests

	[Fact]
	public void CausationId_ThrowWhenHttpContextIsNull()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((HttpContext)null!).CausationId());
	}

	[Fact]
	public void CausationId_ReturnNull_WhenNoHeader()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();

		// Act
		var causationId = httpContext.CausationId();

		// Assert
		causationId.ShouldBeNull();
	}

	[Fact]
	public void CausationId_ReturnValue_WhenHeaderPresent()
	{
		// Arrange
		var expected = Guid.NewGuid().ToString();
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CausationId] = expected;

		// Act
		var causationId = httpContext.CausationId();

		// Assert
		causationId.ShouldBe(expected);
	}

	/// <summary>
	/// A causation id the caller chose is preserved exactly, whatever its shape.
	/// </summary>
	/// <remarks>
	/// This arm replaces <c>CausationId_ReturnNull_WhenHeaderIsInvalidGuid</c>, which asserted that a
	/// non-GUID causation id is reported as ABSENT. That is the more damaging half of the same defect the
	/// correlation arms above cover: a caller who states what caused an operation was told nothing caused
	/// it, so the causal chain broke silently at the first hop that did not use GUIDs.
	/// <para>
	/// Returning <see langword="null"/> remains correct when the caller supplied NO header — see
	/// <c>CausationId_ReturnNull_WhenNoHeader</c> — and that distinction is the whole point: absent means
	/// nothing caused this, and must not be inferred from a shape we failed to parse.
	/// </para>
	/// </remarks>
	[Theory]
	[InlineData("checkout-session-77")]
	[InlineData("not-a-guid")]
	[InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]
	public void CausationId_PreserveANonGuidHeaderVerbatim(string supplied)
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CausationId] = supplied;

		// Act
		var causationId = httpContext.CausationId();

		// Assert
		causationId.ShouldBe(supplied);
	}

	// An out-of-bounds causation id is reported as ABSENT rather than generated, because generating one
	// would assert a cause that does not exist. The correlation sibling generates; this one must not.
	[Fact]
	public void CausationId_ReturnNull_WhenTheHeaderIsOutOfBounds()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[WellKnownHeaderNames.CausationId] = new string('a', 65);

		// Act
		var causationId = httpContext.CausationId();

		// Assert
		causationId.ShouldBeNull();
	}

	#endregion

	#region TenantId Tests

	[Fact]
	public void TenantId_ThrowWhenHttpContextIsNull()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((HttpContext)null!).TenantId());
	}

	[Fact]
	public void TenantId_ReturnNull_WhenNoTenantInfo()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Host = new HostString("localhost");

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldBeNull();
	}

	[Fact]
	public void TenantId_ReturnFromHeader_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers["X-Tenant-Id"] = "tenant-123";

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldNotBeNull();
		tenantId.ShouldBe("tenant-123");
	}

	[Fact]
	public void TenantId_ReturnFromRouteValues_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.RouteValues["tenantId"] = "route-tenant";

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldNotBeNull();
		tenantId.ShouldBe("route-tenant");
	}

	[Fact]
	public void TenantId_ReturnFromQueryString_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.QueryString = new QueryString("?tenantId=query-tenant");

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldNotBeNull();
		tenantId.ShouldBe("query-tenant");
	}

	[Fact]
	public void TenantId_ReturnFromClaim_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Host = new HostString("localhost");
		var claims = new[] { new Claim("tenant_id", "claim-tenant") };
		httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldNotBeNull();
		tenantId.ShouldBe("claim-tenant");
	}

	[Fact]
	public void TenantId_ReturnFromSubdomain_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Host = new HostString("acme.example.com");

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldNotBeNull();
		tenantId.ShouldBe("acme");
	}

	[Fact]
	public void TenantId_SkipWwwSubdomain()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Host = new HostString("www.example.com");

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldBeNull();
	}

	[Fact]
	public void TenantId_SkipAppSubdomain()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Host = new HostString("app.example.com");

		// Act
		var tenantId = httpContext.TenantId();

		// Assert
		tenantId.ShouldBeNull();
	}

	#endregion

	#region ETag Tests

	[Fact]
	public void ETag_ThrowWhenHttpContextIsNull()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((HttpContext)null!).ETag());
	}

	[Fact]
	public void ETag_ReturnNull_WhenNoETagHeaders()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();

		// Act
		var etag = httpContext.ETag();

		// Assert
		etag.ShouldBeNull();
	}

	[Fact]
	public void ETag_ReturnIfMatch_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[HeaderNames.IfMatch] = "\"etag-123\"";

		// Act
		var etag = httpContext.ETag();

		// Assert
		etag.ShouldBe("\"etag-123\"");
	}

	[Fact]
	public void ETag_ReturnIfNoneMatch_WhenPresent()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[HeaderNames.IfNoneMatch] = "\"etag-456\"";

		// Act
		var etag = httpContext.ETag();

		// Assert
		etag.ShouldBe("\"etag-456\"");
	}

	[Fact]
	public void ETag_PreferIfMatch_OverIfNoneMatch()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Headers[HeaderNames.IfMatch] = "\"match-etag\"";
		httpContext.Request.Headers[HeaderNames.IfNoneMatch] = "\"none-match-etag\"";

		// Act
		var etag = httpContext.ETag();

		// Assert
		etag.ShouldBe("\"match-etag\"");
	}

	#endregion

	#region RemoteIpAddress Tests

	[Fact]
	public void RemoteIpAddress_ThrowWhenHttpContextIsNull()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((HttpContext)null!).RemoteIpAddress());
	}

	[Fact]
	public void RemoteIpAddress_ReturnNull_WhenNoConnection()
	{
		// Arrange
		var httpContext = new DefaultHttpContext();

		// Act
		var ip = httpContext.RemoteIpAddress();

		// Assert — DefaultHttpContext has a Connection but no RemoteIpAddress
		ip.ShouldBeNull();
	}

	#endregion

	#region CreateDispatchMessageContext Tests

	[Fact]
	public void CreateDispatchMessageContext_ThrowWhenRequestServicesIsNull()
	{
		// Arrange -- DefaultHttpContext has null RequestServices by default
		var httpContext = new DefaultHttpContext();
		httpContext.User = new ClaimsPrincipal(new ClaimsIdentity()); // Not authenticated

		// Act & Assert -- MessageContext.RequestServices setter rejects null
		Should.Throw<ArgumentNullException>(() =>
			httpContext.CreateDispatchMessageContext());
	}

	[Fact]
	public void CreateDispatchMessageContext_ThrowWhenHttpContextIsNull()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			((HttpContext)null!).CreateDispatchMessageContext());
	}

	#endregion
}
