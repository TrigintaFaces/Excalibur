// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.A3.Authorization;

/// <summary>
/// One principal's effective grants, in one tenant, as of ONE INSTANT.
/// </summary>
/// <remarks>
/// <para>
/// <b>A policy is a SNAPSHOT, and that is a guarantee rather than an implementation detail.</b> Every
/// answer this instance gives is taken as of the moment it was acquired, so a set of answers from one
/// instance is internally consistent: they cannot contradict each other, whatever changes to the
/// underlying grants happen afterwards. The members are total and synchronous because the work was
/// already done when the instance was produced.
/// </para>
/// <para>
/// <b>Falsifiable form of that guarantee.</b> One instance reflects one instant. A second acquisition
/// may observe a different grant set — a grant revoked or added in between — so two instances are not
/// interchangeable. A decision that depends on more than one grant acquires ONCE and asks the same
/// instance repeatedly; acquiring per question yields answers from different instants, and a revocation
/// landing between two of them produces a mixed verdict no single policy could ever give: one grant
/// honoured and its sibling denied inside one logical decision.
/// </para>
/// <para>
/// <b>UNVERIFIED:</b> no test is known to RED-detect a violation of this guarantee. It is stated here
/// because it is load-bearing and was previously recorded nowhere a reader would look — an acquisition
/// path doing apparently redundant work is exactly what an optimiser removes when nothing says why it is
/// there. Treat the property as a contract that an implementation must keep, not as one the suite
/// currently enforces.
/// </para>
/// <para>
/// A policy does not refresh itself and holds no connection. To observe a change, acquire a new one from
/// the policy provider; that requires an ambient principal and an ambient tenant.
/// </para>
/// </remarks>
public interface IAuthorizationPolicy : IPolicy
{
	/// <summary>
	/// Gets the tenant identifier associated with the authorization policy.
	/// </summary>
	/// <value>The tenant identifier.</value>
	string TenantId { get; }

	/// <summary>
	/// Gets the user identifier associated with the authorization policy.
	/// </summary>
	/// <value>The user identifier, or <see langword="null"/> if not available.</value>
	string? UserId { get; }

	/// <summary>
	/// Determines if the user is authorized to perform an activity on an optional resource.
	/// </summary>
	/// <param name="activityName"> The name of the activity to authorize. </param>
	/// <param name="resourceId"> The identifier of the resource, or <see langword="null"/> if not applicable. </param>
	/// <returns> <c> true </c> if the user is authorized; otherwise, <c> false </c>. </returns>
	bool IsAuthorized(string activityName, string? resourceId);

	/// <summary>
	/// Determines if the user has a grant for the specified activity.
	/// </summary>
	/// <param name="activityName"> The name of the activity to check for a grant. </param>
	/// <returns> <c> true </c> if the user has a grant; otherwise, <c> false </c>. </returns>
	bool HasGrant(string activityName);

	/// <summary>
	/// Determines if the user has a grant for a specific activity type.
	/// </summary>
	/// <typeparam name="TActivity"> The activity type to check for a grant. </typeparam>
	/// <returns> <c> true </c> if the user has a grant; otherwise, <c> false </c>. </returns>
	bool HasGrant<TActivity>();

	/// <summary>
	/// Determines if the user has a grant for a specific resource type and resource ID.
	/// </summary>
	/// <param name="resourceType"> The type of the resource. </param>
	/// <param name="resourceId"> The identifier of the resource. </param>
	/// <returns> <c> true </c> if the user has a grant; otherwise, <c> false </c>. </returns>
	bool HasGrant(string resourceType, string resourceId);

	/// <summary>
	/// Determines if the user has a grant for a specific resource type and resource ID.
	/// </summary>
	/// <typeparam name="TResourceType"> The resource type to check. </typeparam>
	/// <param name="resourceId"> The identifier of the resource. </param>
	/// <returns> <c> true </c> if the user has a grant; otherwise, <c> false </c>. </returns>
	bool HasGrant<TResourceType>(string resourceId);
}

/// <summary>
/// Extension methods for <see cref="IAuthorizationPolicy"/> providing convenience overloads.
/// </summary>
public static class AuthorizationPolicyExtensions
{
	/// <summary>
	/// Determines if the user is authorized to perform an activity without a specific resource.
	/// </summary>
	/// <param name="policy">The authorization policy.</param>
	/// <param name="activityName"> The name of the activity to authorize. </param>
	/// <returns> <c> true </c> if the user is authorized; otherwise, <c> false </c>. </returns>
	public static bool IsAuthorized(this IAuthorizationPolicy policy, string activityName)
		=> policy.IsAuthorized(activityName, null);
}
