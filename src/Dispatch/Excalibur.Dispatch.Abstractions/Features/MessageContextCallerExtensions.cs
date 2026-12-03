// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

namespace Excalibur.Dispatch.Features;

/// <summary>
/// Reads the caller a framework entry point stated for an invocation.
/// </summary>
public static class MessageContextCallerExtensions
{
	/// <summary>
	/// Gets the principal of the party that caused this invocation, when a framework entry point stated one.
	/// </summary>
	/// <param name="context">The message context.</param>
	/// <returns>
	/// The caller's principal, or <see langword="null"/> when no entry point stated a caller for this context.
	/// </returns>
	/// <remarks>
	/// The caller is bound to the context it was stated on. Feature entries copied from another context are
	/// not returned. A context created for a follow-up dispatch from inside a handler carries the same caller.
	/// The principal is not necessarily authenticated: check <see cref="System.Security.Principal.IIdentity.IsAuthenticated"/>
	/// before treating it as an identity.
	/// </remarks>
	public static ClaimsPrincipal? GetCaller(this IMessageContext context) => GetCallerFeature(context)?.Principal;

	/// <summary>
	/// Returns the caller feature only when it is bound to <paramref name="context"/> itself.
	/// </summary>
	internal static MessageCallerFeature? GetCallerFeature(this IMessageContext context)
	{
		ArgumentNullException.ThrowIfNull(context);

		return context.Features.TryGetValue(typeof(MessageCallerFeature), out var value)
			&& value is MessageCallerFeature feature
			&& ReferenceEquals(feature.Owner, context)
				? feature
				: null;
	}

	/// <summary>
	/// States the caller of the invocation <paramref name="context"/> carries. Entry points only.
	/// </summary>
	internal static void SetCaller(this IMessageContext context, ClaimsPrincipal principal, string? tenantId)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(principal);

		context.Features[typeof(MessageCallerFeature)] = new MessageCallerFeature(principal, tenantId, context);
	}

	/// <summary>
	/// Carries the caller of <paramref name="source"/> onto <paramref name="target"/> as a new instance bound to
	/// <paramref name="target"/>. Does nothing when <paramref name="source"/> has no caller of its own.
	/// </summary>
	internal static void CarryCallerTo(this IMessageContext source, IMessageContext target)
	{
		if (source.GetCallerFeature() is { } caller)
		{
			target.SetCaller(caller.Principal, caller.TenantId);
		}
	}
}
