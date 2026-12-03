// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Authorization.Grants;
using Excalibur.A3.Authorization.Roles;
using Excalibur.A3.Governance.SeparationOfDuties;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.A3.Governance;

/// <summary>
/// Default implementation of <see cref="ISoDEvaluator"/> that checks a user's grants
/// against all SoD policies from <see cref="ISoDPolicyStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// For Role-scoped policies, the evaluator checks whether the user holds grants for
/// two or more of the conflicting role names. For Activity-scoped policies, the evaluator
/// expands the user's role grants to effective activities using <see cref="RolePermissionResolver"/>
/// and checks the expanded set.
/// </para>
/// <para>
/// The evaluator is a singleton and a provider's grant store is scoped, so the grant store is resolved in a scope of
/// its own for each evaluation rather than captured: one captured store would share one connection between every
/// concurrent caller.
/// </para>
/// </remarks>
internal sealed class DefaultSoDEvaluator(
	ISoDPolicyStore policyStore,
	IServiceScopeFactory scopeFactory,
	RolePermissionResolver? rolePermissionResolver = null) : ISoDEvaluator
{
	/// <inheritdoc />
	public async Task<IReadOnlyList<SoDConflict>> EvaluateCurrentAsync(
		string userId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(userId);

		var policies = await policyStore.GetAllPoliciesAsync(cancellationToken).ConfigureAwait(false);
		if (policies.Count == 0)
		{
			return [];
		}

		var grants = await ReadGrantsAsync(userId, cancellationToken).ConfigureAwait(false);
		if (grants.Count == 0)
		{
			return [];
		}

		return await EvaluatePoliciesAsync(userId, grants, proposals: [], policies, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<SoDConflict>> EvaluateHypotheticalAsync(
		string userId,
		IReadOnlyList<SoDProposedGrant> proposedGrants,
		string? replacedGrantType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(userId);
		ArgumentNullException.ThrowIfNull(proposedGrants);
		foreach (var proposal in proposedGrants)
		{
			ArgumentNullException.ThrowIfNull(proposal);
			ArgumentException.ThrowIfNullOrEmpty(proposal.Scope);
			ArgumentException.ThrowIfNullOrEmpty(proposal.GrantType);
		}

		var policies = await policyStore.GetAllPoliciesAsync(cancellationToken).ConfigureAwait(false);
		if (policies.Count == 0)
		{
			return [];
		}

		var grants = await ReadGrantsAsync(userId, cancellationToken).ConfigureAwait(false);
		if (replacedGrantType is not null)
		{
			// The write that follows removes these, so they cannot take part in a conflict it creates.
			grants = [.. grants.Where(g => !string.Equals(g.GrantType, replacedGrantType, StringComparison.Ordinal))];
		}

		return await EvaluatePoliciesAsync(userId, grants, proposedGrants, policies, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		return null;
	}

	private async Task<IReadOnlyList<Excalibur.A3.Authorization.Grant>> ReadGrantsAsync(string userId, CancellationToken cancellationToken)
	{
		var scope = scopeFactory.CreateAsyncScope();
		await using (scope.ConfigureAwait(false))
		{
			return await scope.ServiceProvider.GetRequiredService<IGrantStore>()
				.GetAllGrantsAsync(userId, cancellationToken).ConfigureAwait(false);
		}
	}

	private async Task<IReadOnlyList<SoDConflict>> EvaluatePoliciesAsync(
		string userId,
		IReadOnlyList<Excalibur.A3.Authorization.Grant> grants,

		// The proposed grants, all added to the user's sets before any policy is evaluated, so two proposals
		// that conflict only with each other are found. Empty on the current-state path. Each carries the
		// tenant a PROPOSED role is to be expanded in, or null, whose absence selects the documented
		// union-over-the-user's-tenants fallback.
		IReadOnlyList<SoDProposedGrant> proposals,
		IReadOnlyList<SoDPolicy> policies,
		CancellationToken cancellationToken)
	{
		var conflicts = new List<SoDConflict>();
		var now = DateTimeOffset.UtcNow;

		// Build the user's effective role set and activity set
		var userRoles = new HashSet<string>(StringComparer.Ordinal);
		var userActivities = new HashSet<string>(StringComparer.Ordinal);

		foreach (var grant in grants)
		{
			if (string.Equals(grant.GrantType, GrantType.Role, StringComparison.Ordinal))
			{
				userRoles.Add(grant.Qualifier);

				// Expand role to activities for Activity-scoped policy checks
				if (rolePermissionResolver is not null)
				{
					var activities = await rolePermissionResolver.ResolveRolePermissionsAsync(
						grant.TenantId, grant.Qualifier, cancellationToken).ConfigureAwait(false);
					foreach (var activity in activities)
					{
						userActivities.Add(activity);
					}
				}
			}
			else if (string.Equals(grant.GrantType, GrantType.Activity, StringComparison.Ordinal)
				|| string.Equals(grant.GrantType, GrantType.ActivityGroup, StringComparison.Ordinal))
			{
				// An activity-group grant counts toward the activity set exactly as a proposed one does below, so a
				// grant synchronised earlier is a side of a pair the next proposal can complete.
				userActivities.Add(grant.Qualifier);
			}
		}

		// Add every hypothetical scope, using the grant type for targeted placement
		foreach (var proposal in proposals)
		{
			var additionalScope = proposal.Scope;
			var additionalGrantType = proposal.GrantType;
			var proposedTenantId = proposal.TenantId;

			if (string.Equals(additionalGrantType, GrantType.Role, StringComparison.Ordinal))
			{
				userRoles.Add(additionalScope);

				// Expand hypothetical role to activities for Activity-scoped policy checks.
				//
				// The proposed grant carries no tenant: EvaluateHypotheticalAsync takes a bare qualifier,
				// so which tenant the proposal belongs to is not expressible through this contract. A role
				// name identifies one role WITHIN a tenant, so the expansion is evaluated in every tenant
				// this user already holds a grant in, and the results are unioned.
				//
				// That OVER-approximates, deliberately. Separation of duties is a DETECTIVE control: a
				// conflict reported that a narrower reading would not raise costs a review, while a
				// conflict missed is the failure the control exists to prevent. Expanding in no tenant at
				// all -- the alternative available without a tenant -- would silently stop reporting
				// Activity-scoped conflicts for hypothetical Role grants entirely.
				if (rolePermissionResolver is not null)
				{
					// THE TENANT THE CALLER NAMED, when they named one. A role name identifies one role
					// WITHIN a tenant, so an explicit tenant makes this expansion EXACT rather than an
					// over-approximation, and it is the only thing that works on a FIRST grant: the union
					// below derives its tenants from grants the user already holds, so a user with none
					// produced zero tenants, this loop ran zero times, the activity set stayed empty, and a
					// role expanding to both sides of a separation pair was reported as no conflict at all.
					var proposalTenants = proposedTenantId is not null
						? new[] { proposedTenantId }
						: grants
							.Select(g => g.TenantId)
							.Distinct(StringComparer.Ordinal)
							.ToArray();

					// DECLINE RATHER THAN AFFIRM. No tenant was named and the user holds no grants, so there
					// is no tenant in which to resolve this role's activities and the Activity-scoped policies
					// cannot be evaluated. The only other thing available to return is an empty conflict list,
					// which this contract DEFINES as "no conflicts" -- so returning it would affirm safety on a
					// control that never ran, to a caller who is about to approve access, on the first grant to
					// a brand-new subject. "No conflicts found" and "I could not evaluate" are different claims
					// and only one of them is safe to act on.
					if (proposalTenants.Length == 0)
					{
						throw new InvalidOperationException(
							$"Separation-of-duties evaluation of the proposed role '{additionalScope}' for user "
							+ $"'{userId}' cannot be performed: no tenant was supplied and the user holds no grants "
							+ "to derive one from, so the role has no tenant in which to resolve its activities. "
							+ "Supply the proposed grant's tenant. This refuses rather than returning an empty "
							+ "conflict list, which would report the proposal as safe without having evaluated it.");
					}

					foreach (var proposalTenantId in proposalTenants)
					{
						var activities = await rolePermissionResolver.ResolveRolePermissionsAsync(
							proposalTenantId, additionalScope, cancellationToken).ConfigureAwait(false);
						foreach (var activity in activities)
						{
							userActivities.Add(activity);
						}
					}
				}
			}
			else
			{
				// Activity or ActivityGroup grants go to the activity set
				userActivities.Add(additionalScope);
			}
		}

		// Evaluate each policy
		foreach (var policy in policies)
		{
			var itemSet = policy.PolicyScope switch
			{
				SoDPolicyScope.Role => userRoles,
				SoDPolicyScope.Activity => userActivities,
				_ => userRoles,
			};

			// Find which conflicting items the user has
			var matchedItems = new List<string>();
			foreach (var item in policy.ConflictingItems)
			{
				if (itemSet.Contains(item))
				{
					matchedItems.Add(item);
				}
			}

			// SoD violation if user has 2 or more of the conflicting items
			if (matchedItems.Count < 2)
			{
				continue;
			}

			// Generate conflict records for each pair
			for (var i = 0; i < matchedItems.Count; i++)
			{
				for (var j = i + 1; j < matchedItems.Count; j++)
				{
					conflicts.Add(new SoDConflict(
						PolicyId: policy.PolicyId,
						UserId: userId,
						ConflictingItem1: matchedItems[i],
						ConflictingItem2: matchedItems[j],
						DetectedAt: now,
						Severity: policy.Severity));
				}
			}
		}

		return conflicts;
	}
}
