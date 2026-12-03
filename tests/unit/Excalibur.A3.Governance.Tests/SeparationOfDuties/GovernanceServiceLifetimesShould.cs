// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authentication;
using Excalibur.A3.Authorization;
using Excalibur.A3.Governance.OrphanedAccess;
using Excalibur.A3.Governance.Reporting;
using Excalibur.A3.Governance.SeparationOfDuties;

using GrantRecord = Excalibur.A3.Authorization.Grant;

namespace Excalibur.A3.Governance.Tests.SeparationOfDuties;

/// <summary>
/// Governance services that read grants are singletons, while a provider's grant store is registered scoped
/// (<see cref="IA3Builder.UseGrantStore{TStore}"/>). A singleton must not capture the scoped store, or one store and
/// its connection serve every concurrent request. The container's own scope validation is the instrument.
/// </summary>
/// <remarks>
/// RED input: a singleton taking <see cref="IGrantStore"/> in its constructor. Validation on build rejects it
/// ("Cannot consume scoped service"), and resolving it from the root with scope validation on throws.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class GovernanceServiceLifetimesShould : UnitTestBase
{
	private static readonly ServiceProviderOptions Strict = new() { ValidateScopes = true, ValidateOnBuild = true };

	[Fact]
	public async Task Validate_separation_of_duties_over_a_scoped_grant_store_and_evaluate_from_the_root()
	{
		var services = Base();
		_ = services.AddExcaliburA3Core().UseGrantStore<ScopedGrantStore>()
			.AddGovernance(static g => g.AddSeparationOfDuties());

		await using var provider = services.BuildServiceProvider(Strict);
		var evaluator = provider.GetRequiredService<ISoDEvaluator>();

		// The evaluator returns before reading any grant when no policy exists, so a policy must be present
		// for this to reach the grant store at all. The counter is shared by the class, so the assertion is
		// on what THIS evaluation added, not on its absolute value: without both, the arm passed only when
		// a sibling test had already read the store, and failed when it ran first.
		await using (var scope = provider.CreateAsyncScope())
		{
			await scope.ServiceProvider.GetRequiredService<ISoDPolicyStore>().SavePolicyAsync(
				new SoDPolicy("p1", "No Admin+Finance", null, SoDSeverity.Violation, SoDPolicyScope.Role, ["Admin", "Finance"], null, "admin"),
				CancellationToken.None);
		}

		var readsBefore = ScopedGrantStore.Reads;

		(await evaluator.EvaluateCurrentAsync("alice", CancellationToken.None)).ShouldBeEmpty();
		(ScopedGrantStore.Reads - readsBefore).ShouldBeGreaterThan(0, "liveness: the evaluator still reads the grant store");
	}

	[Fact]
	public async Task Validate_every_governance_service_that_reads_grants_over_a_scoped_grant_store()
	{
		var services = Base();
		_ = services.AddExcaliburA3Core().UseGrantStore<ScopedGrantStore>()
			.AddGovernance(static g => g
				.AddSeparationOfDuties()
				.AddProvisioning()
				.AddOrphanedAccessDetection()
				.AddAccessReviews()
				.AddEntitlementReporting());

		await using var provider = services.BuildServiceProvider(Strict);

		_ = provider.GetRequiredService<ISoDEvaluator>();
		_ = provider.GetRequiredService<IEntitlementReportProvider>();
		_ = provider.GetRequiredService<IOrphanedAccessDetector>();
		_ = provider.GetRequiredService<ProvisioningCompletionService>();
	}

	[Fact]
	public async Task Validate_separation_of_duties_with_roles_over_scoped_grant_and_activity_group_stores()
	{
		var services = Base();
		_ = services.AddExcaliburA3Core()
			.UseGrantStore<ScopedGrantStore>()
			.UseActivityGroupStore<ScopedActivityGroupStore>()
			.AddRoles()
			.AddGovernance(static g => g.AddSeparationOfDuties());

		await using var provider = services.BuildServiceProvider(Strict);

		(await provider.GetRequiredService<ISoDEvaluator>().EvaluateCurrentAsync("alice", CancellationToken.None)).ShouldBeEmpty();
	}

	/// <summary>
	/// Entitlement reporting resolves with none of its optional subsystems registered, as the reporting
	/// documentation promises. RED input: optional dependencies declared only as nullable, which the container
	/// does not treat as optional.
	/// </summary>
	[Fact]
	public async Task Resolve_entitlement_reporting_without_its_optional_subsystems()
	{
		var services = Base();
		_ = services.AddExcaliburA3Core().UseGrantStore<ScopedGrantStore>()
			.AddGovernance(static g => g.AddEntitlementReporting());

		await using var provider = services.BuildServiceProvider(Strict);

		var snapshot = await provider.GetRequiredService<IEntitlementReportProvider>()
			.GenerateUserSnapshotAsync("alice", CancellationToken.None);
		snapshot.ShouldNotBeNull();
	}

	private static ServiceCollection Base()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(A.Fake<IUserStatusProvider>());

		// AddExcaliburA3Core's policy provider expects the host to supply the caller's token and tenant.
		_ = services.AddScoped(static _ => A.Fake<IAuthenticationToken>());
		_ = services.AddScoped(static _ => A.Fake<Excalibur.Dispatch.ITenantContext>());
		return services;
	}

	/// <summary>An activity-group store registered the way a provider registers one: scoped.</summary>
	internal sealed class ScopedActivityGroupStore : IActivityGroupStore
	{
		public Task<bool> ActivityGroupExistsAsync(string tenantId, string activityGroupName, CancellationToken cancellationToken) =>
			Task.FromResult(false);

		public Task<IReadOnlyDictionary<string, IReadOnlyCollection<string>>> FindActivityGroupsAsync(string tenantId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyDictionary<string, IReadOnlyCollection<string>>>(new Dictionary<string, IReadOnlyCollection<string>>());

		public Task<int> DeleteActivityGroupsForTenantAsync(string tenantId, CancellationToken cancellationToken) => Task.FromResult(0);

		public Task<IReadOnlyCollection<string>> ReplaceAllActivityGroupsAsync(ActivityGroupCatalogue catalogue, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyCollection<string>>([]);

		public Task<int> CreateActivityGroupAsync(string tenantId, string name, string activityName, CancellationToken cancellationToken) =>
			Task.FromResult(1);
	}

	/// <summary>A grant store registered the way a provider registers one: scoped, constructed by the container.</summary>
	internal sealed class ScopedGrantStore : IGrantStore
	{
		private static int _reads;

		public static int Reads => Volatile.Read(ref _reads);

		public Task<GrantRecord?> GetGrantAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
			Task.FromResult<GrantRecord?>(null);

		public Task<IReadOnlyList<GrantRecord>> GetAllGrantsAsync(string userId, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref _reads);
			return Task.FromResult<IReadOnlyList<GrantRecord>>([]);
		}

		public Task<IReadOnlyList<GrantRecord>> GetAllGrantsAsync(string userId, bool includeExpired, CancellationToken cancellationToken) =>
			GetAllGrantsAsync(userId, cancellationToken);

		public Task<int> SaveGrantAsync(GrantRecord grant, CancellationToken cancellationToken) => Task.FromResult(1);

		public Task<int> DeleteGrantAsync(string userId, string tenantId, string grantType, string qualifier, string? revokedBy,
			DateTimeOffset? revokedOn, CancellationToken cancellationToken) => Task.FromResult(0);

		public Task<bool> GrantExistsAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
			Task.FromResult(false);
	}
}
