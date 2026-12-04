// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Security.Claims;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Excalibur.Dispatch.Hosting.AspNetCore;

/// <summary>
/// Helper extensions for creating <see cref="MessageContext" /> instances from <see cref="HttpContext" />./.
/// </summary>
public static class HttpContextExtensions
{
	/// <summary>
	/// Create a <see cref="MessageContext" /> populated with the request's correlation, identity and
	/// routing metadata. Works for both authenticated and anonymous requests.
	/// </summary>
	/// <param name="httpContext"> The HTTP context. </param>
	/// <returns> A message context carrying the request's cross-cutting fields. </returns>
	/// <remarks>
	/// <para>
	/// <strong>Request headers are not copied unless the application names them.</strong> Configure
	/// <see cref="RequestHeaderCaptureOptions.AllowedHeaders"/> to capture specific headers; each one
	/// captured appears in <see cref="IMessageContext.Items"/> under a <c>header.</c> prefix and its
	/// original name, for example <c>header.X-Request-Id</c>. With no configuration, nothing is captured.
	/// </para>
	/// <para>
	/// This method previously copied <em>every</em> inbound header into the context under its raw name.
	/// A context item is put on the wire by every remote transport, written into message metadata, and
	/// persisted by at least one outbox provider, so that behaviour forwarded the caller's
	/// <c>Authorization</c> and <c>Cookie</c> headers to every downstream system and stored them.
	/// </para>
	/// </remarks>
	public static MessageContext CreateDispatchMessageContext(this HttpContext httpContext)
	{
		ArgumentNullException.ThrowIfNull(httpContext);

		var user = httpContext.User;

		var context = new MessageContext
		{
			CorrelationId = httpContext.CorrelationId(),
			CausationId = httpContext.CausationId(),
			RequestServices = httpContext.RequestServices,
		};

		// Set identity feature properties
		var identity = context.GetOrCreateIdentityFeature();
		identity.UserId = user.Identity is { IsAuthenticated: true }
			? user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous"
			: "anonymous";
		identity.TenantId = httpContext.TenantId();

		// Set routing feature properties
		context.GetOrCreateRoutingFeature().Source = "WebRequest";

		CaptureAllowedHeaders(httpContext, context);

		return context;
	}

	/// <summary>
	/// Copies the request headers the application has opted in by name, within the configured caps.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <strong>Default-deny.</strong> No registration, or an empty allowlist, copies nothing — the two are
	/// deliberately the same answer, because an unconfigured capture surface has expressed no opt-in.
	/// </para>
	/// <para>
	/// A value that exceeds a cap is <em>dropped, never truncated</em>. A truncated value is still read
	/// downstream as though it were whole, and nothing there can tell that it is not.
	/// </para>
	/// <para>
	/// Headers are considered in ordinal name order so that the captured set is a function of the request
	/// and the configuration, rather than of header arrival order. Without that, two identical requests
	/// could yield different captured sets once a cap is reached, and nothing downstream could tell.
	/// </para>
	/// </remarks>
	private static void CaptureAllowedHeaders(HttpContext httpContext, MessageContext context)
	{
		var options = httpContext.RequestServices?
			.GetService<IOptions<RequestHeaderCaptureOptions>>()?.Value;

		// No registration means no opt-in has been expressed, which is the same answer as an empty allowlist.
		if (options is null || options.AllowedHeaders.Count == 0)
		{
			return;
		}

		var captured = 0;
		var totalLength = 0;

		foreach (var header in httpContext.Request.Headers.OrderBy(h => h.Key, StringComparer.Ordinal))
		{
			if (captured >= options.MaxEntries)
			{
				break;
			}

			if (!options.AllowedHeaders.Contains(header.Key))
			{
				continue;
			}

			var text = header.Value.ToString();
			if (text.Length > options.MaxValueLength)
			{
				continue;
			}

			var entryLength = header.Key.Length + text.Length;
			if (totalLength + entryLength > options.MaxTotalLength)
			{
				break;
			}

			context.Items[$"header.{header.Key}"] = text;
			totalLength += entryLength;
			captured++;
		}
	}

	/// <summary>
	/// Gets the request ETag from If-Match or If-None-Match headers.
	/// </summary>
	/// <param name="httpContext"> The current HTTP context. </param>
	/// <returns> The ETag value if present; otherwise, <see langword="null"/>. </returns>
	public static string? ETag(this HttpContext httpContext)
	{
		ArgumentNullException.ThrowIfNull(httpContext);

		var httpHeaders = httpContext.Request?.Headers;

		if (httpHeaders is null)
		{
			return null;
		}

		if (httpHeaders.TryGetValue(HeaderNames.IfMatch, out var ifMatchHeader))
		{
			return ifMatchHeader[0];
		}
		else if (httpHeaders.TryGetValue(HeaderNames.IfNoneMatch, out var ifNoneMatchHeader))
		{
			return ifNoneMatchHeader[0];
		}

		return null;
	}

	/// <summary>
	/// Retrieves the correlation identifier the caller supplied, or generates one when they supplied none.
	/// </summary>
	/// <param name="httpContext"> The current HTTP context. </param>
	/// <returns> The caller's correlation identifier, or a generated one. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="httpContext" /> is null. </exception>
	/// <remarks>
	/// <para>
	/// <strong>The caller's value is preserved exactly, whatever its shape.</strong> This previously
	/// parsed the header as a <see cref="Guid" /> and, when it did not parse, returned a freshly
	/// generated identifier — so a caller who sent <c>order-abc-123</c> and then searched their logs for
	/// it found nothing, and no error told them why.
	/// </para>
	/// <para>
	/// The policy lives in <see cref="Excalibur.Dispatch.CorrelationId.FromInboundHeader(string?)" />,
	/// not here, so this entry point and every other inbound producer cannot drift apart again. That is
	/// how the defect arose: two web entry points each implemented it and each fabricated. This method
	/// owns only WHICH headers are consulted; what a value is allowed to be belongs to that factory.
	/// </para>
	/// <para>
	/// <c>X-Correlation-Id</c> is preferred, then <c>X-Request-Id</c> and <c>X-Trace-Id</c>, which
	/// reverse proxies and gateways commonly set. The first header present wins, even if its value is
	/// unusable, so adding a header never changes which one is authoritative.
	/// </para>
	/// </remarks>
	public static string CorrelationId(this HttpContext httpContext)
	{
		ArgumentNullException.ThrowIfNull(httpContext);

		return Excalibur.Dispatch.CorrelationId.FromInboundHeader(SuppliedCorrelationHeader(httpContext)).Value;
	}

	/// <summary>
	/// The correlation header spellings consulted, in precedence order.
	/// </summary>
	/// <remarks>
	/// The latter two are not <see cref="WellKnownHeaderNames" /> entries because this framework does not
	/// emit them; they are accepted because infrastructure in front of the application emits them.
	/// </remarks>
	private static readonly string[] CorrelationHeaderNames =
		[WellKnownHeaderNames.CorrelationId, "X-Request-Id", "X-Trace-Id"];

	private static string? SuppliedCorrelationHeader(HttpContext httpContext)
	{
		foreach (var name in CorrelationHeaderNames)
		{
			if (httpContext.Request.Headers.TryGetValue(name, out var supplied))
			{
				return supplied;
			}
		}

		return null;
	}

	/// <summary>
	/// Gets the causation identifier the caller supplied, when they supplied a usable one.
	/// </summary>
	/// <param name="httpContext"> The current HTTP context. </param>
	/// <returns> The causation identifier if present and usable; otherwise, <see langword="null"/>. </returns>
	/// <remarks>
	/// Returns <see langword="null"/> rather than generating, which is the correct half and unchanged: an
	/// absent causation identifier means nothing caused this operation, and a generated one would assert
	/// a cause that does not exist. What changed is that a non-GUID identifier is now preserved instead
	/// of being treated as absent.
	/// </remarks>
	public static string? CausationId(this HttpContext httpContext)
	{
		ArgumentNullException.ThrowIfNull(httpContext);

		_ = httpContext.Request.Headers.TryGetValue(WellKnownHeaderNames.CausationId, out var supplied);

		return Excalibur.Dispatch.CausationId.FromInboundHeader(supplied)?.Value;
	}

	/// <summary>
	/// Resolves a tenant ID from headers, route values, query string, claims, or subdomain.
	/// </summary>
	/// <param name="httpContext"> The current HTTP context. </param>
	/// <returns> The tenant ID if resolved; otherwise, <see langword="null"/>. </returns>
	/// <exception cref="UnauthorizedAccessException">
	/// The request supplies a tenant identifier with leading or trailing whitespace. It is refused rather
	/// than trimmed — trimming would resolve the request to another tenant — and the lookup does not fall
	/// through to a later source or to a default tenant. This is the refusal the tenant identity middleware
	/// gives an identifier of an unacceptable format.
	/// </exception>
	public static string? TenantId(this HttpContext httpContext)
	{
		ArgumentNullException.ThrowIfNull(httpContext);

		var resolved = ResolveTenantId(httpContext);
		if (Excalibur.Dispatch.TenantId.HasSurroundingWhitespace(resolved))
		{
			throw new UnauthorizedAccessException(
				"The tenant identifier supplied with the request has leading or trailing whitespace. It is refused "
				+ "rather than trimmed, because trimming would resolve the request to a different tenant.");
		}

		return resolved;
	}

	private static string? ResolveTenantId(HttpContext httpContext)
	{
		if (httpContext.Request.Headers.TryGetValue(WellKnownHeaderNames.TenantId, out var tenantId))
		{
			return tenantId.ToString();
		}

		if (httpContext.Request.RouteValues.TryGetValue("tenantId", out var routeTenantId))
		{
			return routeTenantId?.ToString();
		}

		if (httpContext.Request.Query.TryGetValue("tenantId", out var queryTenantId))
		{
			return queryTenantId.ToString();
		}

		var tenantClaim = httpContext.User.FindFirst("tenant_id")?.Value;
		if (!string.IsNullOrWhiteSpace(tenantClaim))
		{
			return tenantClaim;
		}

		var host = httpContext.Request.Host.Host;
		if (host.Contains('.', StringComparison.Ordinal))
		{
			var subdomain = host.Split('.')[0];
			if (subdomain is not "www" and not "app")
			{
				return subdomain;
			}
		}

		return null;
	}

	/// <summary>
	/// Retrieves the remote IP address of the current HTTP request.
	/// </summary>
	/// <param name="httpContext"> The HTTP context. </param>
	/// <returns> The remote IP address if available, otherwise <c> null </c>. </returns>
	public static string? RemoteIpAddress(this HttpContext httpContext)
	{
		ArgumentNullException.ThrowIfNull(httpContext);
		return httpContext.Connection?.RemoteIpAddress?.ToString();
	}
}
