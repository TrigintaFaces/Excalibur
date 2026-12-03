// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Authorization.Grants;
using Excalibur.A3.Governance.Provisioning;
using Excalibur.A3.Governance.SeparationOfDuties;
using Excalibur.Dispatch;

using Microsoft.Extensions.Hosting;

using GrantRecord = Excalibur.A3.Authorization.Grant;

namespace Excalibur.A3.Governance.Tests.SeparationOfDuties;

/// <summary>
/// Separation of duties is enforced at the grant write, through the production registration: a direct
/// <see cref="IGrantStore.SaveGrantAsync"/>, the preventive middleware and provisioning completion all reach the
/// same decision, so a change to the enforcement rule moves all of them together.
/// </summary>
/// <remarks>
/// RED inputs: an undecorated grant store saves the conflicting grant; a middleware with its own severity rule
/// disagrees with the write when the threshold changes; provisioning with its own any-conflict rule refuses a
/// warning-only conflict the write admits.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class SoDEnforcedAtTheGrantWriteShould : UnitTestBase
{
	private const string Tenant = "tenant-A";

	[Fact]
	public async Task Refuse_a_direct_grant_store_write_that_violates_a_policy_and_admit_one_that_does_not()
	{
		await using var provider = await BuildAsync(SoDSeverity.Violation, configure: null);
		var store = provider.GetRequiredService<IGrantStore>();
		_ = await store.SaveGrantAsync(Role("alice", "Requester"), CancellationToken.None);

		var refused = await Should.ThrowAsync<SoDViolationException>(
			() => store.SaveGrantAsync(Role("alice", "Approver"), CancellationToken.None));
		refused.Conflicts.ShouldNotBeEmpty();
		(await store.GrantExistsAsync("alice", Tenant, GrantType.Role, "Approver", CancellationToken.None))
			.ShouldBeFalse("safety: the conflicting grant is not written");

		_ = await store.SaveGrantAsync(Role("bob", "Approver"), CancellationToken.None);
		(await store.GrantExistsAsync("bob", Tenant, GrantType.Role, "Approver", CancellationToken.None))
			.ShouldBeTrue("liveness: a grant that completes no conflicting pair is written");
	}

	[Theory]
	[InlineData(SoDSeverity.Violation, true)]
	[InlineData(SoDSeverity.Warning, false)]
	public async Task Move_the_middleware_the_grant_write_and_provisioning_together_when_the_rule_changes(
		SoDSeverity minimumEnforcementSeverity, bool expectAdmitted)
	{
		await using var provider = await BuildAsync(
			SoDSeverity.Warning, o => o.MinimumEnforcementSeverity = minimumEnforcementSeverity);
		var store = provider.GetRequiredService<IGrantStore>();
		_ = await store.SaveGrantAsync(Role("alice", "Requester"), CancellationToken.None);

		var middleware = provider.GetServices<IDispatchMiddleware>().OfType<SoDPreventiveMiddleware>().Single();
		var nextCalled = false;
		var result = await middleware.InvokeAsync(
			new GrantRole("alice", "Approver"),
			A.Fake<IMessageContext>(),
			(_, _, _) =>
			{
				nextCalled = true;
				return ValueTask.FromResult(MessageResult.Success());
			},
			CancellationToken.None);

		var writeRefusal = await Record.ExceptionAsync(
			() => store.SaveGrantAsync(Role("alice", "Approver"), CancellationToken.None));

		var provisioning = provider.GetRequiredService<IProvisioningStore>();
		await provisioning.SaveRequestAsync(Approved("req-1", "alice", "Auditor"), CancellationToken.None);
		var provisioned = await provider.GetRequiredService<ProvisioningCompletionService>()
			.CompleteProvisioningAsync("req-1", CancellationToken.None);

		nextCalled.ShouldBe(expectAdmitted, "the middleware");
		result.Succeeded.ShouldBe(expectAdmitted, "the middleware's result");
		(writeRefusal is null).ShouldBe(expectAdmitted, "the grant write");
		if (!expectAdmitted)
		{
			_ = writeRefusal.ShouldBeOfType<SoDViolationException>();
		}

		provisioned.ShouldBe(expectAdmitted, "provisioning completion inherits the write's decision");
		(await provisioning.GetRequestAsync("req-1", CancellationToken.None)).ShouldNotBeNull().Status
			.ShouldBe(expectAdmitted ? ProvisioningRequestStatus.Provisioned : ProvisioningRequestStatus.Failed);
	}

	[Fact]
	public async Task Refuse_to_start_when_the_grant_store_was_registered_after_separation_of_duties()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcaliburA3Core().AddGovernance(g => g.AddSeparationOfDuties());
		_ = services.AddSingleton<IGrantStore, LaterGrantStore>(); // registered after: the last registration wins
		await using var provider = services.BuildServiceProvider();
		await SeedPolicyAsync(provider, SoDSeverity.Violation);

		var failures = new List<Exception>();
		foreach (var hosted in provider.GetServices<IHostedService>().OfType<SoDGrantWriteEnforcementStartupCheck>())
		{
			failures.Add(await Should.ThrowAsync<InvalidOperationException>(() => hosted.StartAsync(CancellationToken.None)));
		}

		failures.Count.ShouldBe(1, "a grant store that bypasses the write check is refused at startup, not discovered later");
		failures[0].Message.ShouldContain(nameof(IGrantStore));

		await using var ordered = await BuildAsync(SoDSeverity.Violation, configure: null);
		foreach (var hosted in ordered.GetServices<IHostedService>().OfType<SoDGrantWriteEnforcementStartupCheck>())
		{
			await hosted.StartAsync(CancellationToken.None); // liveness: the ordered registration starts
		}
	}

	[Fact]
	public async Task Refuse_a_conflicting_activity_group_grant_on_both_write_paths_and_admit_one_that_does_not()
	{
		await using var provider = await BuildAsync(SoDSeverity.Violation, configure: null);
		var policies = provider.GetRequiredService<ISoDPolicyStore>();
		await policies.SavePolicyAsync(
			new SoDPolicy("p-act", "Pay vs approve", null, SoDSeverity.Violation, SoDPolicyScope.Activity,
				["PayInvoices", "ApprovePayments"], TenantId: null, CreatedBy: "test"),
			CancellationToken.None);
		var grants = provider.GetRequiredService<IGrantStore>();
		_ = await grants.SaveGrantAsync(
			new GrantRecord("alice", null, Tenant, GrantType.Activity, "PayInvoices", null, "test", DateTimeOffset.UtcNow),
			CancellationToken.None);
		var activityGroupGrants = provider.GetRequiredService<IActivityGroupGrantStore>();

		var refused = await Should.ThrowAsync<SoDViolationException>(() => activityGroupGrants.InsertActivityGroupGrantAsync(
			"alice", "Alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", null, "sync", CancellationToken.None));
		refused.Conflicts.ShouldNotBeEmpty();
		(await grants.GrantExistsAsync("alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeFalse("safety: the conflicting activity-group grant is not written");

		_ = await activityGroupGrants.InsertActivityGroupGrantAsync(
			"bob", "Bob", Tenant, GrantType.ActivityGroup, "ApprovePayments", null, "sync", CancellationToken.None);
		(await grants.GrantExistsAsync("bob", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeTrue("liveness: an activity-group grant that completes no conflicting pair is written");

		var replacement = activityGroupGrants.ShouldBeAssignableTo<IActivityGroupGrantReplacement>(
			"the store's atomic replacement capability survives the enforcement")!;
		_ = await Should.ThrowAsync<SoDViolationException>(() => replacement.ReplaceActivityGroupGrantsForUserAsync(
			"alice", GrantType.ActivityGroup,
			new ActivityGroupGrantSnapshot([new ActivityGroupGrantEntry("alice", "Alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", null, "sync")]),
			CancellationToken.None));
		(await grants.GrantExistsAsync("alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeFalse("the replacement path refuses it too");
	}

	/// <summary>
	/// A replacement snapshot holding both sides of a policy pair is refused whole and writes nothing, on both
	/// replacement members. RED input: evaluating the entries one at a time, each of which is clean on its own.
	/// </summary>
	[Fact]
	public async Task Refuse_a_snapshot_holding_both_sides_of_a_pair_whole_and_write_nothing()
	{
		await using var provider = await BuildActivityPolicyAsync();
		var grants = provider.GetRequiredService<IGrantStore>();
		var replacement = provider.GetRequiredService<IActivityGroupGrantStore>().ShouldBeAssignableTo<IActivityGroupGrantReplacement>()!;
		var snapshot = Snapshot(("alice", "PayInvoices"), ("alice", "ApprovePayments"), ("bob", "PayInvoices"));

		_ = await Should.ThrowAsync<SoDViolationException>(() => replacement.ReplaceActivityGroupGrantsForUserAsync(
			"alice", GrantType.ActivityGroup, Snapshot(("alice", "PayInvoices"), ("alice", "ApprovePayments")), CancellationToken.None));
		_ = await Should.ThrowAsync<SoDViolationException>(() => replacement.ReplaceActivityGroupGrantsAsync(
			GrantType.ActivityGroup, snapshot, CancellationToken.None));

		foreach (var (user, scope) in new[] { ("alice", "PayInvoices"), ("alice", "ApprovePayments"), ("bob", "PayInvoices") })
		{
			(await grants.GrantExistsAsync(user, Tenant, GrantType.ActivityGroup, scope, CancellationToken.None))
				.ShouldBeFalse($"nothing of a refused snapshot is written ({user}, {scope})");
		}
	}

	/// <summary>
	/// One side in the snapshot and the other held as a grant the replacement keeps: refused. The other side held as
	/// an activity-group grant the replacement removes: applied, because the result holds no pair.
	/// </summary>
	[Fact]
	public async Task Refuse_a_snapshot_completing_a_pair_with_a_kept_grant_and_apply_one_that_replaces_it_away()
	{
		await using var provider = await BuildActivityPolicyAsync();
		var grants = provider.GetRequiredService<IGrantStore>();
		var activityGroupGrants = provider.GetRequiredService<IActivityGroupGrantStore>();
		var replacement = activityGroupGrants.ShouldBeAssignableTo<IActivityGroupGrantReplacement>()!;
		_ = await grants.SaveGrantAsync(
			new GrantRecord("alice", null, Tenant, GrantType.Activity, "PayInvoices", null, "test", DateTimeOffset.UtcNow),
			CancellationToken.None);

		_ = await Should.ThrowAsync<SoDViolationException>(() => replacement.ReplaceActivityGroupGrantsForUserAsync(
			"alice", GrantType.ActivityGroup, Snapshot(("alice", "ApprovePayments")), CancellationToken.None));
		(await grants.GrantExistsAsync("alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeFalse();

		// carol already holds one side as a synchronised activity-group grant: a single insert of the other side is refused
		_ = await activityGroupGrants.InsertActivityGroupGrantAsync(
			"carol", "Carol", Tenant, GrantType.ActivityGroup, "PayInvoices", null, "sync", CancellationToken.None);
		_ = await Should.ThrowAsync<SoDViolationException>(() => activityGroupGrants.InsertActivityGroupGrantAsync(
			"carol", "Carol", Tenant, GrantType.ActivityGroup, "ApprovePayments", null, "sync", CancellationToken.None));

		// ...but a replacement that swaps it for the other side holds no pair afterwards, and is applied
		_ = await replacement.ReplaceActivityGroupGrantsForUserAsync(
			"carol", GrantType.ActivityGroup, Snapshot(("carol", "ApprovePayments")), CancellationToken.None);
		(await grants.GrantExistsAsync("carol", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None)).ShouldBeTrue();
		(await grants.GrantExistsAsync("carol", Tenant, GrantType.ActivityGroup, "PayInvoices", CancellationToken.None)).ShouldBeFalse();
	}

	[Fact]
	public async Task Apply_a_clean_snapshot()
	{
		await using var provider = await BuildActivityPolicyAsync();
		var grants = provider.GetRequiredService<IGrantStore>();
		var replacement = provider.GetRequiredService<IActivityGroupGrantStore>().ShouldBeAssignableTo<IActivityGroupGrantReplacement>()!;

		_ = await replacement.ReplaceActivityGroupGrantsAsync(
			GrantType.ActivityGroup, Snapshot(("alice", "PayInvoices"), ("bob", "ApprovePayments")), CancellationToken.None);

		(await grants.GrantExistsAsync("alice", Tenant, GrantType.ActivityGroup, "PayInvoices", CancellationToken.None)).ShouldBeTrue();
		(await grants.GrantExistsAsync("bob", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None)).ShouldBeTrue();
	}

	private static async Task<ServiceProvider> BuildActivityPolicyAsync()
	{
		var provider = await BuildAsync(SoDSeverity.Violation, configure: null);
		await provider.GetRequiredService<ISoDPolicyStore>().SavePolicyAsync(
			new SoDPolicy("p-act", "Pay vs approve", null, SoDSeverity.Violation, SoDPolicyScope.Activity,
				["PayInvoices", "ApprovePayments"], TenantId: null, CreatedBy: "test"),
			CancellationToken.None);
		return provider;
	}

	private static ActivityGroupGrantSnapshot Snapshot(params (string UserId, string Scope)[] entries) =>
		new([.. entries.Select(static e => new ActivityGroupGrantEntry(e.UserId, e.UserId, Tenant, GrantType.ActivityGroup, e.Scope, null, "sync"))]);

	/// <summary>
	/// A keyed grant store, registered before or after separation of duties, is not the store enforcement decorates:
	/// the host starts, the unkeyed store still enforces, and the keyed one resolves as registered.
	/// </summary>
	[Fact]
	public async Task Start_and_keep_enforcing_alongside_keyed_grant_store_registrations()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton<IGrantStore, LaterGrantStore>("archive-before");
		_ = services.AddExcaliburA3Core().AddGovernance(g => g.AddSeparationOfDuties());
		_ = services.AddKeyedSingleton<IGrantStore, LaterGrantStore>("archive-after");
		await using var provider = services.BuildServiceProvider();
		await SeedPolicyAsync(provider, SoDSeverity.Violation);

		foreach (var hosted in provider.GetServices<IHostedService>().OfType<SoDGrantWriteEnforcementStartupCheck>())
		{
			await hosted.StartAsync(CancellationToken.None);
		}

		var store = provider.GetRequiredService<IGrantStore>();
		_ = await store.SaveGrantAsync(Role("alice", "Requester"), CancellationToken.None);
		_ = await Should.ThrowAsync<SoDViolationException>(() => store.SaveGrantAsync(Role("alice", "Approver"), CancellationToken.None));
		_ = provider.GetRequiredKeyedService<IGrantStore>("archive-before").ShouldBeOfType<LaterGrantStore>();
		_ = provider.GetRequiredKeyedService<IGrantStore>("archive-after").ShouldBeOfType<LaterGrantStore>();
	}

	[Fact]
	public async Task Refuse_to_start_when_the_activity_group_grant_store_was_registered_after_separation_of_duties()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcaliburA3Core().AddGovernance(g => g.AddSeparationOfDuties());
		_ = services.AddSingleton<IActivityGroupGrantStore, LaterActivityGroupGrantStore>(); // registered after
		await using var provider = services.BuildServiceProvider();

		var check = provider.GetServices<IHostedService>().OfType<SoDGrantWriteEnforcementStartupCheck>().Single();
		var refused = await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));
		refused.Message.ShouldContain(nameof(IActivityGroupGrantStore));
	}

	private static async Task<ServiceProvider> BuildAsync(SoDSeverity policySeverity, Action<SoDOptions>? configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		// The shape UseGrantStore registers for a grant store that carries activity-group grants: the contract
		// resolves through the grant store.
		_ = services.AddSingleton<IActivityGroupGrantStore>(static sp =>
			(IActivityGroupGrantStore)sp.GetRequiredService<IGrantStore>().GetService(typeof(IActivityGroupGrantStore))!);
		_ = services.AddExcaliburA3Core()
			.AddGovernance(g => g.AddSeparationOfDuties(configure).AddProvisioning());
		var provider = services.BuildServiceProvider();
		await SeedPolicyAsync(provider, policySeverity);
		return provider;
	}

	private static async Task SeedPolicyAsync(IServiceProvider provider, SoDSeverity severity)
	{
		var policies = provider.GetRequiredService<ISoDPolicyStore>();
		await policies.SavePolicyAsync(
			new SoDPolicy("p-1", "Request vs approve", null, severity, SoDPolicyScope.Role,
				["Requester", "Approver"], TenantId: null, CreatedBy: "test"),
			CancellationToken.None);
		await policies.SavePolicyAsync(
			new SoDPolicy("p-2", "Request vs audit", null, severity, SoDPolicyScope.Role,
				["Requester", "Auditor"], TenantId: null, CreatedBy: "test"),
			CancellationToken.None);
	}

	private static GrantRecord Role(string userId, string role) =>
		new(userId, null, Tenant, GrantType.Role, role, null, "test", DateTimeOffset.UtcNow);

	private static ProvisioningRequestSummary Approved(string requestId, string userId, string role) =>
		new(requestId, userId, role, GrantType.Role,
			ProvisioningRequestStatus.Approved, $"idem-{requestId}", 10, "requester", DateTimeOffset.UtcNow,
			[new ApprovalStep("step-1", "Manager", ApprovalOutcome.Approved, "OK", DateTimeOffset.UtcNow, "manager")],
			Tenant, null);

	/// <summary>A grant store implementing the interface directly, registered after separation of duties.</summary>
	private sealed class LaterGrantStore : IGrantStore
	{
		public Task<GrantRecord?> GetGrantAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
			Task.FromResult<GrantRecord?>(null);

		public Task<IReadOnlyList<GrantRecord>> GetAllGrantsAsync(string userId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<GrantRecord>>([]);

		public Task<IReadOnlyList<GrantRecord>> GetAllGrantsAsync(string userId, bool includeExpired, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<GrantRecord>>([]);

		public Task<int> SaveGrantAsync(GrantRecord grant, CancellationToken cancellationToken) => Task.FromResult(1);

		public Task<int> DeleteGrantAsync(string userId, string tenantId, string grantType, string qualifier, string? revokedBy,
			DateTimeOffset? revokedOn, CancellationToken cancellationToken) => Task.FromResult(0);

		public Task<bool> GrantExistsAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
			Task.FromResult(false);
	}

	/// <summary>An activity-group grant store implementing the interface directly, registered after separation of duties.</summary>
	private sealed class LaterActivityGroupGrantStore : IActivityGroupGrantStore
	{
		public Task<int> DeleteActivityGroupGrantsByUserIdAsync(string userId, string grantType, CancellationToken cancellationToken) =>
			Task.FromResult(0);

		public Task<int> DeleteAllActivityGroupGrantsAsync(string grantType, CancellationToken cancellationToken) => Task.FromResult(0);

		public Task<int> InsertActivityGroupGrantAsync(string userId, string fullName, string tenantId, string grantType,
			string qualifier, DateTimeOffset? expiresOn, string grantedBy, CancellationToken cancellationToken) => Task.FromResult(1);

		public Task<IReadOnlyList<string>> GetDistinctActivityGroupGrantUserIdsAsync(string grantType, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<string>>([]);
	}

	private sealed record GrantRole(string UserId, string Qualifier) : IGrantCommand, IDispatchMessage
	{
		public string GrantType => Excalibur.A3.Authorization.Grants.GrantType.Role;
	}
}
