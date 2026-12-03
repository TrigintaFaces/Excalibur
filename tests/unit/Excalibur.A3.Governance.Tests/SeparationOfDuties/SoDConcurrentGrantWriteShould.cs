// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Authorization.Grants;
using Excalibur.A3.Authorization.Stores.InMemory;
using Excalibur.A3.Governance.SeparationOfDuties;

using GrantRecord = Excalibur.A3.Authorization.Grant;

namespace Excalibur.A3.Governance.Tests.SeparationOfDuties;

/// <summary>
/// A grant write whose decision read was overtaken by a concurrent write is verified against the committed grants
/// after it lands, and revokes itself when they hold a forbidden pair. Built through the production registration.
/// </summary>
/// <remarks>
/// The race is made deterministic by the inner store: on the decision read it returns the user's grants and then
/// commits the other side of the pair, exactly as a concurrent writer that passed its own check would. RED input:
/// a decorator that decides and then writes, with nothing after the write, leaves both sides held and reports
/// success.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class SoDConcurrentGrantWriteShould : UnitTestBase
{
	private const string Tenant = "tenant-A";

	[Fact]
	public async Task Revoke_a_grant_write_that_a_concurrent_write_completed_a_pair_with_and_admit_one_that_was_not_raced()
	{
		var (provider, racing) = await BuildAsync();
		await using var owned = provider;
		var store = provider.GetRequiredService<IGrantStore>();
		racing.CommitOnNextRead("alice", Role("alice", "Approver"));

		var refused = await Should.ThrowAsync<SoDViolationException>(
			() => store.SaveGrantAsync(Role("alice", "Requester"), CancellationToken.None));

		refused.Conflicts.ShouldNotBeEmpty();
		refused.Message.ShouldContain("revoked");
		(await store.GrantExistsAsync("alice", Tenant, GrantType.Role, "Requester", CancellationToken.None))
			.ShouldBeFalse("safety: the write that completed the pair revoked its own grant");
		(await store.GetAllGrantsAsync("alice", CancellationToken.None)).Count
			.ShouldBe(1, "the user is left holding one side of the pair, never both");

		_ = await store.SaveGrantAsync(Role("bob", "Requester"), CancellationToken.None);
		(await store.GrantExistsAsync("bob", Tenant, GrantType.Role, "Requester", CancellationToken.None))
			.ShouldBeTrue("liveness: a write nothing raced is verified clean and kept");
	}

	[Fact]
	public async Task Revoke_and_rethrow_when_the_verify_read_faults_after_the_grant_was_written()
	{
		var (provider, racing) = await BuildAsync();
		await using var owned = provider;
		var store = provider.GetRequiredService<IGrantStore>();
		racing.FaultSecondRead("carol");

		_ = await Should.ThrowAsync<IOException>(
			() => store.SaveGrantAsync(Role("carol", "Requester"), CancellationToken.None));

		(await store.GrantExistsAsync("carol", Tenant, GrantType.Role, "Requester", CancellationToken.None))
			.ShouldBeFalse("fail closed: a write whose verification could not run does not stay in place");
	}

	[Fact]
	public async Task Revoke_an_activity_group_insert_that_a_concurrent_write_completed_a_pair_with()
	{
		var (provider, racing) = await BuildAsync();
		await using var owned = provider;
		var grants = provider.GetRequiredService<IGrantStore>();
		var activityGroupGrants = provider.GetRequiredService<IActivityGroupGrantStore>();
		racing.CommitOnNextRead("alice", Activity("alice", "PayInvoices"));

		_ = await Should.ThrowAsync<SoDViolationException>(() => activityGroupGrants.InsertActivityGroupGrantAsync(
			"alice", "Alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", null, "sync", CancellationToken.None));

		(await grants.GrantExistsAsync("alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeFalse("safety: the insert that completed the pair revoked its own grant");

		_ = await activityGroupGrants.InsertActivityGroupGrantAsync(
			"bob", "Bob", Tenant, GrantType.ActivityGroup, "ApprovePayments", null, "sync", CancellationToken.None);
		(await grants.GrantExistsAsync("bob", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeTrue("liveness: an insert nothing raced is kept");
	}

	[Fact]
	public async Task Revoke_a_replacements_entries_for_a_user_a_concurrent_write_completed_a_pair_for()
	{
		var (provider, racing) = await BuildAsync();
		await using var owned = provider;
		var grants = provider.GetRequiredService<IGrantStore>();
		var replacement = provider.GetRequiredService<IActivityGroupGrantStore>().ShouldBeAssignableTo<IActivityGroupGrantReplacement>()!;
		racing.CommitOnNextRead("alice", Activity("alice", "PayInvoices"));

		var refused = await Should.ThrowAsync<SoDViolationException>(() => replacement.ReplaceActivityGroupGrantsAsync(
			GrantType.ActivityGroup,
			new ActivityGroupGrantSnapshot([Entry("alice", "ApprovePayments"), Entry("bob", "ApprovePayments")]),
			CancellationToken.None));

		refused.Message.ShouldContain("alice");
		(await grants.GrantExistsAsync("alice", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeFalse("safety: the raced user's replaced entries are revoked");
		(await grants.GrantExistsAsync("bob", Tenant, GrantType.ActivityGroup, "ApprovePayments", CancellationToken.None))
			.ShouldBeTrue("liveness: a user the race did not touch keeps the replacement");
	}

	private static async Task<(ServiceProvider Provider, RacingGrantStore Racing)> BuildAsync()
	{
		var racing = new RacingGrantStore(new InMemoryGrantStore());
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IGrantStore>(racing);
		_ = services.AddSingleton<IActivityGroupGrantStore>(static sp =>
			(IActivityGroupGrantStore)sp.GetRequiredService<IGrantStore>().GetService(typeof(IActivityGroupGrantStore))!);
		_ = services.AddExcaliburA3Core().AddGovernance(g => g.AddSeparationOfDuties());
		var provider = services.BuildServiceProvider();
		var policies = provider.GetRequiredService<ISoDPolicyStore>();
		await policies.SavePolicyAsync(
			new SoDPolicy("p-role", "Request vs approve", null, SoDSeverity.Violation, SoDPolicyScope.Role,
				["Requester", "Approver"], TenantId: null, CreatedBy: "test"),
			CancellationToken.None);
		await policies.SavePolicyAsync(
			new SoDPolicy("p-act", "Pay vs approve", null, SoDSeverity.Violation, SoDPolicyScope.Activity,
				["PayInvoices", "ApprovePayments"], TenantId: null, CreatedBy: "test"),
			CancellationToken.None);
		return (provider, racing);
	}

	private static GrantRecord Role(string userId, string role) =>
		new(userId, null, Tenant, GrantType.Role, role, null, "test", DateTimeOffset.UtcNow);

	private static GrantRecord Activity(string userId, string activity) =>
		new(userId, null, Tenant, GrantType.Activity, activity, null, "test", DateTimeOffset.UtcNow);

	private static ActivityGroupGrantEntry Entry(string userId, string scope) =>
		new(userId, userId, Tenant, GrantType.ActivityGroup, scope, null, "sync");

	/// <summary>
	/// The registered grant store, with one interleaving forced: a concurrent write committed right after a decision
	/// read, or a read that faults after the write it follows.
	/// </summary>
	private sealed class RacingGrantStore(IGrantStore inner) : IGrantStore
	{
		private readonly Dictionary<string, GrantRecord> _commitOnRead = new(StringComparer.Ordinal);
		private readonly Dictionary<string, int> _faultOnRead = new(StringComparer.Ordinal);

		public void CommitOnNextRead(string userId, GrantRecord concurrent) => _commitOnRead[userId] = concurrent;

		public void FaultSecondRead(string userId) => _faultOnRead[userId] = 2;

		public async Task<IReadOnlyList<GrantRecord>> GetAllGrantsAsync(string userId, CancellationToken cancellationToken)
		{
			if (_faultOnRead.TryGetValue(userId, out var remaining))
			{
				if (remaining == 1)
				{
					_ = _faultOnRead.Remove(userId);
					throw new IOException("the store could not be read");
				}

				_faultOnRead[userId] = remaining - 1;
			}

			var grants = await inner.GetAllGrantsAsync(userId, cancellationToken);
			if (_commitOnRead.Remove(userId, out var concurrent))
			{
				_ = await inner.SaveGrantAsync(concurrent, cancellationToken);
			}

			return grants;
		}

		public Task<IReadOnlyList<GrantRecord>> GetAllGrantsAsync(string userId, bool includeExpired, CancellationToken cancellationToken) =>
			inner.GetAllGrantsAsync(userId, includeExpired, cancellationToken);

		public Task<GrantRecord?> GetGrantAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
			inner.GetGrantAsync(userId, tenantId, grantType, qualifier, cancellationToken);

		public Task<int> SaveGrantAsync(GrantRecord grant, CancellationToken cancellationToken) =>
			inner.SaveGrantAsync(grant, cancellationToken);

		public Task<int> DeleteGrantAsync(string userId, string tenantId, string grantType, string qualifier, string? revokedBy,
			DateTimeOffset? revokedOn, CancellationToken cancellationToken) =>
			inner.DeleteGrantAsync(userId, tenantId, grantType, qualifier, revokedBy, revokedOn, cancellationToken);

		public Task<bool> GrantExistsAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
			inner.GrantExistsAsync(userId, tenantId, grantType, qualifier, cancellationToken);

		object? IServiceProvider.GetService(Type serviceType) => inner.GetService(serviceType);
	}
}
