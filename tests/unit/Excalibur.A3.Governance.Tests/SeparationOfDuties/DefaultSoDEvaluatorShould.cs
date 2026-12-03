// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Authorization.Grants;
using Excalibur.A3.Authorization.Roles;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Excalibur.A3.Governance;
using Excalibur.A3.Governance.SeparationOfDuties;

using GrantRecord = Excalibur.A3.Authorization.Grant;

namespace Excalibur.A3.Governance.Tests.SeparationOfDuties;

/// <summary>
/// Unit tests for <see cref="DefaultSoDEvaluator"/>: current and hypothetical
/// conflict evaluation across role-scoped and activity-scoped policies.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class DefaultSoDEvaluatorShould : UnitTestBase
{
	private readonly ISoDPolicyStore _policyStore = A.Fake<ISoDPolicyStore>();
	private readonly IGrantStore _grantStore = A.Fake<IGrantStore>();
	private readonly DefaultSoDEvaluator _sut;

	private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

	public DefaultSoDEvaluatorShould()
	{
		_sut = new DefaultSoDEvaluator(_policyStore, Scopes.Over(_grantStore));
	}

	private static GrantRecord MakeGrant(string userId, string grantType, string qualifier) =>
		new(userId, "User", "tenant-1", grantType, qualifier, null, "admin", Now);

	private static SoDPolicy MakePolicy(
		string id = "policy-1",
		SoDPolicyScope scope = SoDPolicyScope.Role,
		SoDSeverity severity = SoDSeverity.Violation,
		params string[] conflictingItems) =>
		new(id, $"Policy {id}", null, severity, scope, conflictingItems, null, "admin");

	#region EvaluateCurrentAsync -- No Conflicts

	[Fact]
	public async Task ReturnEmpty_WhenNoPolicies()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(Array.Empty<SoDPolicy>());

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);
		result.ShouldBeEmpty();
	}

	[Fact]
	public async Task ReturnEmpty_WhenNoGrants()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(Array.Empty<GrantRecord>());

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);
		result.ShouldBeEmpty();
	}

	[Fact]
	public async Task ReturnEmpty_WhenUserHasOnlyOneSideOfConflict()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[] { MakeGrant("user-1", GrantType.Role, "Admin") });

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);
		result.ShouldBeEmpty();
	}

	#endregion

	#region EvaluateCurrentAsync -- Conflicts Detected

	[Fact]
	public async Task DetectConflict_WhenUserHasBothRoles()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Critical, "Admin", "Finance") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[]
			{
				MakeGrant("user-1", GrantType.Role, "Admin"),
				MakeGrant("user-1", GrantType.Role, "Finance"),
			});

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);

		result.Count.ShouldBe(1);
		result[0].PolicyId.ShouldBe("p1");
		result[0].UserId.ShouldBe("user-1");
		result[0].ConflictingItem1.ShouldBe("Admin");
		result[0].ConflictingItem2.ShouldBe("Finance");
		result[0].Severity.ShouldBe(SoDSeverity.Critical);
	}

	[Fact]
	public async Task DetectConflict_ForActivityScopedPolicy()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Activity, SoDSeverity.Violation, "CreatePayment", "ApprovePayment") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[]
			{
				MakeGrant("user-1", GrantType.Activity, "CreatePayment"),
				MakeGrant("user-1", GrantType.Activity, "ApprovePayment"),
			});

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);

		result.Count.ShouldBe(1);
		result[0].ConflictingItem1.ShouldBe("CreatePayment");
		result[0].ConflictingItem2.ShouldBe("ApprovePayment");
	}

	[Fact]
	public async Task DetectMultiplePairs_ForNWayConflict()
	{
		// 3-way conflict: user has all 3 -> 3 pairs (A-B, A-C, B-C)
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance", "HR") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[]
			{
				MakeGrant("user-1", GrantType.Role, "Admin"),
				MakeGrant("user-1", GrantType.Role, "Finance"),
				MakeGrant("user-1", GrantType.Role, "HR"),
			});

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);
		result.Count.ShouldBe(3); // 3 pairs from 3 items
	}

	[Fact]
	public async Task DetectConflicts_AcrossMultiplePolicies()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[]
			{
				MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance"),
				MakePolicy("p2", SoDPolicyScope.Role, SoDSeverity.Warning, "Admin", "Audit"),
			});
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[]
			{
				MakeGrant("user-1", GrantType.Role, "Admin"),
				MakeGrant("user-1", GrantType.Role, "Finance"),
				MakeGrant("user-1", GrantType.Role, "Audit"),
			});

		var result = await _sut.EvaluateCurrentAsync("user-1", CancellationToken.None);
		result.Count.ShouldBe(2); // One conflict per policy
		result.ShouldContain(c => c.PolicyId == "p1");
		result.ShouldContain(c => c.PolicyId == "p2");
	}

	#endregion

	#region EvaluateHypotheticalAsync

	[Fact]
	public async Task DetectHypotheticalConflict_WhenProposedScopeCreatesConflict()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[] { MakeGrant("user-1", GrantType.Role, "Admin") });

		// Propose adding "Finance" role
		var result = await _sut.EvaluateHypotheticalAsync("user-1", "Finance", GrantType.Role, proposedTenantId: null, CancellationToken.None);

		result.Count.ShouldBe(1);
		result[0].PolicyId.ShouldBe("p1");
	}

	[Fact]
	public async Task ReturnEmpty_WhenProposedScopeDoesNotCreateConflict()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(new[] { MakeGrant("user-1", GrantType.Role, "Admin") });

		// Propose adding "HR" (not in conflict set)
		var result = await _sut.EvaluateHypotheticalAsync("user-1", "HR", GrantType.Role, proposedTenantId: null, CancellationToken.None);
		result.ShouldBeEmpty();
	}

	[Fact]
	public async Task DetectHypotheticalConflict_EvenWithNoExistingGrants()
	{
		// Hypothetical scope is added to both role and activity sets
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[] { MakePolicy("p1", SoDPolicyScope.Role, SoDSeverity.Violation, "Admin", "Finance") });
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(Array.Empty<GrantRecord>());

		// No existing grants, proposing "Admin" -> only 1 item in set, no conflict
		var result = await _sut.EvaluateHypotheticalAsync("user-1", "Admin", GrantType.Role, proposedTenantId: null, CancellationToken.None);
		result.ShouldBeEmpty();
	}

	/// <summary>
	/// A single Role grant that expands to both sides of an Activity-scoped separation pair is a conflict,
	/// and it must be detected for a user who holds no grants yet.
	/// </summary>
	/// <remarks>
	/// <para>
	/// THE FIRST GRANT IS THE CASE THE CONTROL EXISTS FOR, and it was the one case it could not evaluate.
	/// The expansion derived the tenants to resolve the proposed role in from the user's EXISTING grants,
	/// so a user with none produced zero tenants, the expansion loop ran zero times, the activity set
	/// stayed empty, and a role granting both CreatePayment and ApprovePayment was reported as no conflict
	/// at all. Provisioning a brand-new user is the most likely first-grant event, and the caller is about
	/// to approve access on the strength of that answer.
	/// </para>
	/// <para>
	/// WHY THE EXISTING ARM OVER THIS SHAPE COULD NOT SEE IT. The sibling arm proposes a Role against a
	/// ROLE-scoped policy, where one item cannot conflict with itself, so an empty result is the correct
	/// answer and the arm is green either way. The defect only shows against an ACTIVITY-scoped policy,
	/// where one role expands into two conflicting items.
	/// </para>
	/// <para>
	/// RED-detecting mutant: make the expansion derive its tenants from the user's grants again --
	/// <c>grants.Select(g =&gt; g.TenantId)</c> instead of honouring the named tenant. This arm fails.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task DetectAnActivityScopedConflictFromOneRoleGrantedToAGrantlessUser()
	{
		// An ACTIVITY-scoped policy: the conflicting pair are activities, not role names.
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[]
			{
				MakePolicy("p1", SoDPolicyScope.Activity, SoDSeverity.Violation, "CreatePayment", "ApprovePayment"),
			});

		// THE USER HOLDS NOTHING. This is the first-grant case.
		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(Array.Empty<GrantRecord>());

		// One role that expands to BOTH sides of the pair, so the conflict arises from a SINGLE grant.
		var roleStore = A.Fake<IRoleStore>();
		A.CallTo(() => roleStore.GetRoleAsync("PaymentSuperuser", A<CancellationToken>._))
			.Returns(new RoleSummary(
				"PaymentSuperuser", "PaymentSuperuser", null, "tenant-1",
				[], ["CreatePayment", "ApprovePayment"], RoleState.Active, Now));

		var sut = new DefaultSoDEvaluator(_policyStore, Scopes.Over(_grantStore), MakeResolver(roleStore));

		var result = await sut.EvaluateHypotheticalAsync(
			"user-1", "PaymentSuperuser", GrantType.Role, "tenant-1", CancellationToken.None);

		result.Count.ShouldBe(
			1,
			"one role granting both sides of an Activity-scoped separation pair is a conflict arising from a "
			+ "single grant, and it must be reported even though the user holds no other grant. A caller who "
			+ "is told there is no conflict here proceeds to approve the very access the policy forbids.");
	}

	/// <summary>
	/// With no tenant to expand a proposed role in, the evaluator must decline rather than report safety.
	/// </summary>
	/// <remarks>
	/// <para>
	/// AN EMPTY CONFLICT LIST IS A CLAIM, not an absence. This contract defines it as "no conflicts", so
	/// returning one when the role could not be expanded at all reports the proposal as safe without having
	/// evaluated it — to a caller about to approve access, on the first grant to a new subject. "No
	/// conflicts found" and "I could not evaluate" are different claims and only one is safe to act on.
	/// </para>
	/// <para>
	/// THIS IS THE RESIDUAL CASE and it is narrow by design: no tenant was named AND the user holds no
	/// grants to derive one from. A caller who names a tenant never reaches it, and a tenantless caller
	/// whose user has grants gets the documented union fallback instead.
	/// </para>
	/// <para>
	/// RED-detecting mutant: delete the zero-tenant guard. The expansion then runs zero times, the activity
	/// set stays empty, and the method returns an empty list — this arm fails because nothing was thrown.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task DeclineRatherThanAffirmSafetyWhenItCannotExpandTheProposedRole()
	{
		A.CallTo(() => _policyStore.GetAllPoliciesAsync(A<CancellationToken>._))
			.Returns(new[]
			{
				MakePolicy("p1", SoDPolicyScope.Activity, SoDSeverity.Violation, "CreatePayment", "ApprovePayment"),
			});

		A.CallTo(() => _grantStore.GetAllGrantsAsync("user-1", A<CancellationToken>._))
			.Returns(Array.Empty<GrantRecord>());

		var sut = new DefaultSoDEvaluator(_policyStore, Scopes.Over(_grantStore), MakeResolver(A.Fake<IRoleStore>()));

		var declined = await Should.ThrowAsync<InvalidOperationException>(() =>
			sut.EvaluateHypotheticalAsync(
				"user-1", "PaymentSuperuser", GrantType.Role, proposedTenantId: null, CancellationToken.None));

		declined.Message.ShouldContain(
			"no tenant was supplied",
			Case.Insensitive,
			"the refusal must name what is missing and what to supply, or a caller cannot act on it.");
	}

	// A REAL resolver over a faked role store. RolePermissionResolver is internal and sealed with no
	// virtual members, so it cannot be substituted -- and faking it would defeat the point anyway, since
	// the defect lives in which TENANT the expansion asks it about.
	private static RolePermissionResolver MakeResolver(IRoleStore roleStore) =>
		new(RoleScopes(roleStore, A.Fake<IActivityGroupStore>()),
			Options.Create(new RoleOptions()),
			NullLogger<RolePermissionResolver>.Instance);

	private static IServiceScopeFactory RoleScopes(IRoleStore roleStore, IActivityGroupStore activityGroupStore) =>
		new ServiceCollection().AddSingleton(roleStore).AddSingleton(activityGroupStore).BuildServiceProvider()
			.GetRequiredService<IServiceScopeFactory>();

	#endregion

	#region Argument Validation

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	public async Task ThrowOnNullOrEmptyUserId_Current(string? userId)
	{
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.EvaluateCurrentAsync(userId!, CancellationToken.None));
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	public async Task ThrowOnNullOrEmptyUserId_Hypothetical(string? userId)
	{
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.EvaluateHypotheticalAsync(userId!, "scope", GrantType.Role, proposedTenantId: null, CancellationToken.None));
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	public async Task ThrowOnNullOrEmptyProposedScope(string? scope)
	{
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.EvaluateHypotheticalAsync("user-1", scope!, GrantType.Role, proposedTenantId: null, CancellationToken.None));
	}

	#endregion

	#region GetService

	[Fact]
	public void ReturnNull_FromGetService()
	{
		_sut.GetService(typeof(string)).ShouldBeNull();
	}

	[Fact]
	public void ThrowOnNullServiceType()
	{
		Should.Throw<ArgumentNullException>(() => _sut.GetService(null!));
	}

	#endregion
}
