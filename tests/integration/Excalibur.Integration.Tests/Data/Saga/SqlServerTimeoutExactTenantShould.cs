// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Integration.Tests.Data.Saga;

[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
public sealed class SqlServerTimeoutExactTenantShould(SqlServerSagaTimeoutStoreContainerFixture fixture)
	: IClassFixture<SqlServerSagaTimeoutStoreContainerFixture>
{
	private const string Owner = "tenantA";
	private const string TimeoutTable = "[dbo].[SagaTimeouts]";

	// "tenantA " cannot be AUTHORED through the store any more (every tenant door refuses surrounding whitespace),
	// so the padded neighbor's timeouts are planted with the raw client and the unpadded tenant is the caller.
	// The SQL property is unchanged: SQL Server pads the shorter operand of '=', so a statement scoped to
	// "tenantA" matches a stored "tenantA " row unless its length term holds. "TENANTA" still runs as before.
	[Theory]
	[InlineData("tenantA ")]
	[InlineData("TENANTA")]
	public async Task Cancel_and_cancel_all_require_exact_scope(string alias)
	{
		await InitializeAsync().ConfigureAwait(false);
		var owner = Create(Owner);
		var first = NewTimeout("shared-saga");
		var second = NewTimeout("shared-saga");
		var aliasRow = NewTimeout("shared-saga");
		await owner.ScheduleTimeoutAsync(first, CancellationToken.None).ConfigureAwait(false);
		await owner.ScheduleTimeoutAsync(second, CancellationToken.None).ConfigureAwait(false);
		await ScheduleAsAsync(alias, aliasRow).ConfigureAwait(false);
		if (IsPadded(alias))
		{
			// The unpadded tenant addresses the neighbor's timeout by id, then cancels the whole saga.
			await owner.CancelTimeoutAsync(aliasRow.SagaId, aliasRow.TimeoutId, CancellationToken.None).ConfigureAwait(false);
			var all = await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
			all.Select(row => row.TimeoutId).Order().ShouldBe(new[] { first.TimeoutId, second.TimeoutId, aliasRow.TimeoutId }.Order());
			await owner.CancelTimeoutAsync(first.SagaId, first.TimeoutId, CancellationToken.None).ConfigureAwait(false);
			(await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false))
				.Select(row => row.TimeoutId).Order().ShouldBe(new[] { second.TimeoutId, aliasRow.TimeoutId }.Order());
			await owner.CancelAllTimeoutsAsync(first.SagaId, CancellationToken.None).ConfigureAwait(false);
			var left = await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
			left.ShouldHaveSingleItem().TimeoutId.ShouldBe(aliasRow.TimeoutId);
			left[0].TenantId.ShouldBe(alias);
			(await CountAsync(alias, aliasRow.TimeoutId).ConfigureAwait(false)).ShouldBe(1, "the neighbor's timeout survives both cancels");
			await Should.ThrowAsync<ArgumentException>(() =>
				Create(alias).CancelAllTimeoutsAsync(first.SagaId, CancellationToken.None)).ConfigureAwait(false);
			return;
		}

		var foreign = Create(alias);
		await foreign.CancelTimeoutAsync(first.SagaId, first.TimeoutId, CancellationToken.None).ConfigureAwait(false);
		var due = await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
		due.Select(row => row.TimeoutId).Order().ShouldBe(new[] { first.TimeoutId, second.TimeoutId, aliasRow.TimeoutId }.Order());
		await foreign.CancelAllTimeoutsAsync(first.SagaId, CancellationToken.None).ConfigureAwait(false);
		due = await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
		due.Select(row => row.TimeoutId).Order().ShouldBe(new[] { first.TimeoutId, second.TimeoutId }.Order());
		await owner.CancelTimeoutAsync(first.SagaId, first.TimeoutId, CancellationToken.None).ConfigureAwait(false);
		(await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false))
			.Select(row => row.TimeoutId).ShouldBe(new[] { second.TimeoutId });
		await owner.CancelAllTimeoutsAsync(first.SagaId, CancellationToken.None).ConfigureAwait(false);
		(await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
	}

	[Theory]
	[InlineData("tenantA ")]
	[InlineData("TENANTA")]
	public async Task Reject_counterfeit_tenant_without_consuming_the_real_claim(string alias)
	{
		await InitializeAsync().ConfigureAwait(false);
		// The row's real tenant and the tenant presenting the counterfeit: the padded alias can only be the row's.
		var (rowTenant, presenterTenant) = IsPadded(alias) ? (alias, Owner) : (Owner, alias);
		var presenter = Create(presenterTenant);
		var timeout = NewTimeout(Guid.NewGuid().ToString());
		await ScheduleAsAsync(rowTenant, timeout).ConfigureAwait(false);
		var claim = (await presenter.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None).ConfigureAwait(false)).Single();
		claim.Timeout.TenantId.ShouldBe(rowTenant);
		var counterfeit = claim with { Timeout = claim.Timeout with { TenantId = presenterTenant } };
		counterfeit.ClaimToken.ShouldBe(claim.ClaimToken);
		(await presenter.MarkDeliveredAsync(counterfeit, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
		(await SqlServerExactTenantEvidence.ReadClaimAsync(fixture.ConnectionString, timeout.TimeoutId).ConfigureAwait(false))
			.ShouldBe(claim.ClaimToken, "refusal must preserve the row AND the original claim token");
		if (IsPadded(alias))
		{
			// The padded tenant cannot retire through the store; its row must still be there, exactly as claimed.
			(await presenter.MarkDeliveredAsync(claim, CancellationToken.None).ConfigureAwait(false))
				.ShouldBe(SagaTimeoutRetirementOutcome.Superseded, "the real claim presented from the unpadded scope is still a foreign scope");
			(await CountAsync(alias, timeout.TimeoutId).ConfigureAwait(false)).ShouldBe(1);
			await Should.ThrowAsync<ArgumentException>(() => Create(alias).MarkDeliveredAsync(claim, CancellationToken.None)).ConfigureAwait(false);

			// Liveness: the unpadded tenant still retires its own claimed timeout exactly once.
			var own = NewTimeout(Guid.NewGuid().ToString());
			await presenter.ScheduleTimeoutAsync(own, CancellationToken.None).ConfigureAwait(false);
			var ownClaim = (await presenter.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None).ConfigureAwait(false)).Single();
			ownClaim.Timeout.TimeoutId.ShouldBe(own.TimeoutId);
			(await presenter.MarkDeliveredAsync(ownClaim, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
			(await presenter.MarkDeliveredAsync(ownClaim, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
			return;
		}

		var owner = Create(rowTenant);
		(await owner.MarkDeliveredAsync(claim, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
		(await owner.MarkDeliveredAsync(claim, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
		(await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
	}

	[Fact]
	public async Task Keep_global_due_claim_and_reject_a_superseded_claim_token()
	{
		const string alias = "tenantA ";
		await InitializeAsync().ConfigureAwait(false);
		var owner = Create(Owner);
		var otherProcessor = Create(Owner);
		var a = NewTimeout("a");
		var b = NewTimeout("b");
		await owner.ScheduleTimeoutAsync(a, CancellationToken.None).ConfigureAwait(false);
		await ScheduleAsAsync(alias, b).ConfigureAwait(false);
		var due = await owner.GetDueTimeoutsAsync(DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
		due.Select(row => row.TenantId).Order(StringComparer.Ordinal).ShouldBe(new[] { Owner, alias }.Order(StringComparer.Ordinal));
		var claims = await owner.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 2, CancellationToken.None).ConfigureAwait(false);
		claims.Select(row => row.Timeout.TimeoutId).Order().ShouldBe(new[] { a.TimeoutId, b.TimeoutId }.Order());
		(await otherProcessor.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 2, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
		var old = claims.Single(row => row.Timeout.TimeoutId == a.TimeoutId);
		// Expire the actual persisted lease, not its token; avoid wall-clock sleeps and fake claim writers.
		await SqlServerExactTenantEvidence.ExpireClaimAsync(fixture.ConnectionString, old).ConfigureAwait(false);
		var current = (await otherProcessor.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 2, CancellationToken.None).ConfigureAwait(false)).Single();
		current.Timeout.TimeoutId.ShouldBe(a.TimeoutId);
		current.ClaimToken.ShouldNotBe(old.ClaimToken);
		(await owner.MarkDeliveredAsync(old, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
		(await SqlServerExactTenantEvidence.ReadClaimAsync(fixture.ConnectionString, a.TimeoutId).ConfigureAwait(false)).ShouldBe(current.ClaimToken);
		(await owner.MarkDeliveredAsync(current, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);

		// The padded tenant's claimed timeout cannot be retired from the unpadded scope, and stays as claimed.
		var neighborClaim = claims.Single(row => row.Timeout.TimeoutId == b.TimeoutId);
		neighborClaim.Timeout.TenantId.ShouldBe(alias);
		(await owner.MarkDeliveredAsync(neighborClaim, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
		(await SqlServerExactTenantEvidence.ReadClaimAsync(fixture.ConnectionString, b.TimeoutId).ConfigureAwait(false))
			.ShouldBe(neighborClaim.ClaimToken);
		(await CountAsync(alias, b.TimeoutId).ConfigureAwait(false)).ShouldBe(1);
		(await CountAsync(Owner, a.TimeoutId).ConfigureAwait(false)).ShouldBe(0);
		await Should.ThrowAsync<ArgumentException>(() => Create(alias).MarkDeliveredAsync(neighborClaim, CancellationToken.None)).ConfigureAwait(false);
	}

	private static bool IsPadded(string tenant) => !string.Equals(tenant, tenant.Trim(), StringComparison.Ordinal);

	/// <summary>
	/// Schedules <paramref name="timeout"/> for <paramref name="tenant"/>. A padded tenant is written under a
	/// one-off staging tenant and then re-tagged with the raw client.
	/// </summary>
	private async Task ScheduleAsAsync(string tenant, SagaTimeout timeout)
	{
		if (!IsPadded(tenant))
		{
			await Create(tenant).ScheduleTimeoutAsync(timeout, CancellationToken.None).ConfigureAwait(false);
			return;
		}

		var staging = "staging-" + Guid.NewGuid().ToString("N");
		await Create(staging).ScheduleTimeoutAsync(timeout, CancellationToken.None).ConfigureAwait(false);
		(await RawPaddedTenant.RetagAsync(fixture.ConnectionString, TimeoutTable, staging, tenant, "[TimeoutId] = @v", timeout.TimeoutId)
			.ConfigureAwait(false)).ShouldBe(1);
	}

	private Task<int> CountAsync(string tenant, string timeoutId) =>
		RawPaddedTenant.CountAsync(fixture.ConnectionString, TimeoutTable, tenant, "[TimeoutId] = @v", timeoutId);

	private async Task InitializeAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Real SQL isolation tests must not skip unavailable infrastructure.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await SqlServerExactTenantEvidence.RequireTimeoutCollationAsync(fixture.ConnectionString).ConfigureAwait(false);
		await fixture.CleanupTableAsync().ConfigureAwait(false);
	}

	private SqlServerSagaTimeoutStore Create(string tenant) => new(fixture.ConnectionString,
		NullLogger<SqlServerSagaTimeoutStore>.Instance, new ExactSqlTenantContext(tenant));

	private static SagaTimeout NewTimeout(string sagaId) => new(Guid.NewGuid().ToString(), sagaId,
		"exact-tenant-saga", "exact-tenant-timeout", new byte[] { 1, 7 },
		DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(-2));
}
