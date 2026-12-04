// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;

using Excalibur.Domain;

using Microsoft.Extensions.Configuration;

namespace Excalibur.A3;

/// <summary>
/// Extension methods for <see cref="IActivityContext" /> to provide convenient access to common context values.
/// </summary>
/// <remarks>
/// Deliberately <see langword="internal"/>. These accessors are consumed only by this package, and an
/// identically-named public holder in Excalibur.Data declares four of the same extension signatures
/// (ApplicationName, ClientAddress, CorrelationId, TenantId). Two public holders of the same extension
/// methods on the same type is a binding hazard for any consumer importing both namespaces: the call is
/// resolved by using-directive order, and these two do NOT agree -- this package's ApplicationName reads
/// IConfiguration while the other reads the context value directly, so a wrong bind returns a different
/// answer rather than failing. Internal makes that unreachable for a consumer instead of merely unlikely.
/// </remarks>
internal static class ActivityContextExtensions
{
	/// <summary>
	/// The context key under which the caller's <see cref="IAccessToken" /> is stored. Shared by the
	/// reader below and by the audit middleware that writes it, so the two cannot drift apart into a
	/// key nobody produces.
	/// </summary>
	internal const string AccessTokenKey = "AccessToken";

	/// <summary>
	/// Retrieves the <see cref="IAccessToken" /> from the activity context.
	/// </summary>
	/// <param name="context">The activity context.</param>
	/// <returns>The access token if present; otherwise, <see langword="null"/>.</returns>
	/// <remarks>
	/// The token is placed on the context from the scope the message is being processed in, before the
	/// action is audited. A context belonging to a dispatch with no request scope has no caller and
	/// returns <see langword="null" />.
	/// </remarks>
	public static IAccessToken? AccessToken(this IActivityContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		return context.GetValue<IAccessToken?>(AccessTokenKey, defaultValue: null);
	}

	/// <summary>
	/// Retrieves the user identifier from the activity context if available.
	/// </summary>
	/// <param name="context">The activity context.</param>
	/// <returns>The user ID if present; otherwise, <see langword="null"/>.</returns>
	public static string? UserId(this IActivityContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		return context.AccessToken()?.UserId;
	}

	/// <summary>
	/// Retrieves the application name from the activity context.
	/// </summary>
	/// <param name="context">The activity context.</param>
	/// <returns>The application name if present; otherwise, <see langword="null"/>.</returns>
	public static string? ApplicationName(this IActivityContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		var config = context.GetValue<IConfiguration?>("IConfiguration", defaultValue: null);
		return config?["ApplicationName"];
	}

	/// <summary>
	/// Retrieves the client address from the activity context.
	/// </summary>
	/// <param name="context">The activity context.</param>
	/// <returns>The client address if present; otherwise, <see langword="null"/>.</returns>
	public static string? ClientAddress(this IActivityContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		var clientAddress = context.GetValue<IClientAddress?>("ClientAddress", defaultValue: null);
		return clientAddress?.Value;
	}

	/// <summary>
	/// Retrieves the correlation ID from the activity context.
	/// </summary>
	/// <param name="context">The activity context.</param>
	/// <returns>The correlation ID if present; otherwise, <see langword="null"/>.</returns>
	/// <remarks>
	/// A <see cref="string"/>, matching <see cref="ICorrelationId"/>. It was <c>Guid?</c>, which could
	/// not represent an identifier a caller chose, so an inbound value like <c>order-abc-123</c> never
	/// arrived here intact.
	/// </remarks>
	public static string? CorrelationId(this IActivityContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		var correlationId = context.GetValue<ICorrelationId?>("CorrelationId", defaultValue: null);
		return correlationId?.Value;
	}

	/// <summary>
	/// Retrieves the tenant ID from the activity context.
	/// </summary>
	/// <param name="context">The activity context.</param>
	/// <returns>The tenant ID if present; otherwise, <see langword="null"/>.</returns>
	public static string? TenantId(this IActivityContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		return context.GetValue<string?>("TenantId", defaultValue: null);
	}

	/// <summary>
	/// Generic method to retrieve a value from the activity context.
	/// </summary>
	/// <typeparam name="T">The type of the value to retrieve.</typeparam>
	/// <param name="context">The activity context.</param>
	/// <param name="key">The key of the value to retrieve.</param>
	/// <returns>The value if present; otherwise, <see langword="null"/>.</returns>
	public static T? Get<T>(this IActivityContext context, string key)
		where T : class
	{
		ArgumentNullException.ThrowIfNull(context);
		return context.GetValue<T?>(key, defaultValue: null);
	}
}
