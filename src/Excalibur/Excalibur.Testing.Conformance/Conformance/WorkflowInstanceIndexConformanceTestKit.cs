// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;

using Excalibur.Workflows;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Conformance test kit for an <see cref="IWorkflowInstanceIndex"/> provider. Inherit from this class,
/// implement <see cref="CreateIndexAsync"/> to return your provider over a real store, and expose each
/// scenario as a test.
/// </summary>
/// <remarks>
/// Every scenario runs against the provider's own clock with real, short leases, because the contract
/// is that the store compares against its own now inside each conditional write: a test clock cannot
/// stand in for that. Each safety scenario has a liveness partner, so a provider that refuses every
/// write fails as surely as one that admits every write.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
	Justification = "Conformance scenario method naming convention (matches sibling conformance kits).")]
public abstract class WorkflowInstanceIndexConformanceTestKit : ConformanceTestKit
{
	private static readonly TimeSpan ShortLease = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);

	/// <summary>Creates the provider under test over an empty (or uniquely namespaced) store.</summary>
	/// <returns>The index under test.</returns>
	protected abstract Task<IWorkflowInstanceIndex> CreateIndexAsync();

	/// <summary>A create inserts once, owned, with fencing token 1; a second create for the key is refused.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task CreateAndClaim_InsertsOnce_WithTokenOne()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var key = NewKey();

		var claim = await index.CreateAndClaimAsync(key, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false);
		Require(claim is not null, "the first create must insert and claim");
		Require(claim!.FencingToken == 1, $"the first claim's token must be 1, was {claim.FencingToken}");
		Require(claim.Owner == "a" && claim.Key == key && claim.WorkflowName == "wf", "the claim must describe the entry");

		var second = await index.CreateAndClaimAsync(key, "wf", "b", LongLease, CancellationToken.None).ConfigureAwait(false);
		Require(second is null, "a second create for an existing key must be refused, never an upsert");

		// The refused create changed nothing: the first holder still holds it.
		Require(await index.RenewAsync(claim, LongLease, CancellationToken.None).ConfigureAwait(false),
			"a refused create must not take the lease from its holder");
	}

	/// <summary>A leased entry is not claimed; once released due, it is, with a higher token.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task ClaimDue_SkipsLeased_AndIncrementsTheToken()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var key = NewKey();
		var first = (await index.CreateAndClaimAsync(key, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;

		Require(!(await ClaimAsync(index, "b", key).ConfigureAwait(false)).Any(), "a live lease must not be claimed");

		Require(await index.ReleaseAsync(first, Due(DateTimeOffset.MinValue), CancellationToken.None).ConfigureAwait(false),
			"the holder must be able to release");
		var second = (await ClaimAsync(index, "b", key).ConfigureAwait(false)).SingleOrDefault();
		Require(second is not null, "a released, due entry must be claimable");
		Require(second!.FencingToken > first.FencingToken, "every claim must carry a strictly higher token");
		Require(second.Owner == "b", "the claim names its new owner");
	}

	/// <summary>An expired lease is claimable; the old holder's renew and release are then refused.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task ExpiredLease_IsClaimable_AndTheStaleHolderIsRefused()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var key = NewKey();
		var stale = (await index.CreateAndClaimAsync(key, "wf", "a", ShortLease, CancellationToken.None).ConfigureAwait(false))!;

		var fresh = await PollAsync(async () => (await ClaimAsync(index, "b", key).ConfigureAwait(false)).SingleOrDefault())
			.ConfigureAwait(false);
		Require(fresh is not null, "an expired lease must become claimable by the store's clock");

		Require(!await index.RenewAsync(stale, LongLease, CancellationToken.None).ConfigureAwait(false),
			"a superseded holder's renewal must be refused");
		Require(!await index.ReleaseAsync(stale, Terminal, CancellationToken.None).ConfigureAwait(false),
			"a superseded holder's release must be refused");
		Require(await index.RenewAsync(fresh!, LongLease, CancellationToken.None).ConfigureAwait(false),
			"the current holder's renewal must be admitted");
		Require(await index.ReleaseAsync(fresh!, Terminal, CancellationToken.None).ConfigureAwait(false),
			"the current holder's release must be admitted");
	}

	/// <summary>A wake during an episode survives that episode's release; with no wake, the release stands.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task WakeDuringEpisode_IsNotLostToItsRelease()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);

		// Control: no wake, released to wait for a signal, so it is not due.
		var quiet = NewKey();
		var quietClaim = (await index.CreateAndClaimAsync(quiet, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		Require(await index.ReleaseAsync(quietClaim, Due(null), CancellationToken.None).ConfigureAwait(false), "release admitted");
		Require(!(await ClaimAsync(index, "b", quiet).ConfigureAwait(false)).Any(), "an entry waiting for a wake is not due");

		// A signal arrives mid-episode: the release writes "due now", not the episode's stale wait.
		var woken = NewKey();
		var claim = (await index.CreateAndClaimAsync(woken, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		await index.WakeAsync(woken, CancellationToken.None).ConfigureAwait(false);
		Require(await index.ReleaseAsync(claim, Due(null), CancellationToken.None).ConfigureAwait(false), "release admitted");
		Require((await ClaimAsync(index, "b", woken).ConfigureAwait(false)).Any(),
			"a wake during the episode must leave the entry due");

		// And a wake after a release makes a waiting entry due.
		await index.WakeAsync(quiet, CancellationToken.None).ConfigureAwait(false);
		Require((await ClaimAsync(index, "b", quiet).ConfigureAwait(false)).Any(), "a wake makes a waiting entry due");
	}

	/// <summary>An entry due in the future is not claimed before its time and is after it.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task FutureWake_IsClaimedOnlyWhenDue()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var key = NewKey();
		var claim = (await index.CreateAndClaimAsync(key, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		Require(await index.ReleaseAsync(claim, Due(claim.StoreNow + ShortLease + ShortLease), CancellationToken.None).ConfigureAwait(false),
			"release admitted");

		Require(!(await ClaimAsync(index, "b", key).ConfigureAwait(false)).Any(), "a future wake must not be claimed early");
		var later = await PollAsync(async () => (await ClaimAsync(index, "b", key).ConfigureAwait(false)).SingleOrDefault())
			.ConfigureAwait(false);
		Require(later is not null, "the entry must become claimable once its wake time passes by the store's clock");
	}

	/// <summary>A terminal entry is never claimed, even when woken.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task TerminalEntry_IsNeverClaimed()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var key = NewKey();
		var claim = (await index.CreateAndClaimAsync(key, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		Require(await index.ReleaseAsync(claim, Terminal, CancellationToken.None).ConfigureAwait(false), "release admitted");
		await index.WakeAsync(key, CancellationToken.None).ConfigureAwait(false);
		Require(!(await ClaimAsync(index, "b", key).ConfigureAwait(false)).Any(), "a terminal entry must never be claimed");
	}

	/// <summary>
	/// An entry released <see cref="WorkflowIndexStatus.Suspended"/> is never claimed, even after a wake (a
	/// signal admitted while suspended); <see cref="IWorkflowInstanceIndex.ResumeAsync"/> makes it due again.
	/// </summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task SuspendedEntry_IsNeverClaimed_UntilResumed()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var key = NewKey();
		var claim = (await index.CreateAndClaimAsync(key, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		Require(await index.ReleaseAsync(claim, Suspended, CancellationToken.None).ConfigureAwait(false), "release admitted");

		await index.WakeAsync(key, CancellationToken.None).ConfigureAwait(false);
		Require(!(await ClaimAsync(index, "b", key).ConfigureAwait(false)).Any(), "a suspended entry must not be claimed, even when woken");

		await index.ResumeAsync(key, CancellationToken.None).ConfigureAwait(false);
		var resumed = (await ClaimAsync(index, "b", key).ConfigureAwait(false)).SingleOrDefault();
		Require(resumed is not null && resumed.FencingToken == claim.FencingToken + 1, "a resumed entry is due now");

		// On an entry that is not suspended, a resume is a wake: it is not lost to a release in flight.
		await index.ResumeAsync(key, CancellationToken.None).ConfigureAwait(false);
		Require(await index.ReleaseAsync(resumed!, Due(null), CancellationToken.None).ConfigureAwait(false), "release admitted");
		Require((await ClaimAsync(index, "c", key).ConfigureAwait(false)).Any(), "a resume during an episode leaves the entry due");
	}

	/// <summary>
	/// A suspended release that a wake overtook (a resumption or a signal during the episode that parked it)
	/// leaves the entry active and due, so the next episode reads the journal again; with no wake it stands.
	/// </summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task SuspendedRelease_OvertakenByAWake_IsDue()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);

		var quiet = NewKey();
		var quietClaim = (await index.CreateAndClaimAsync(quiet, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		Require(await index.ReleaseAsync(quietClaim, Suspended, CancellationToken.None).ConfigureAwait(false), "release admitted");
		Require(!(await ClaimAsync(index, "b", quiet).ConfigureAwait(false)).Any(), "control: a suspended release with no wake stands");

		var woken = NewKey();
		var claim = (await index.CreateAndClaimAsync(woken, "wf", "a", LongLease, CancellationToken.None).ConfigureAwait(false))!;
		await index.WakeAsync(woken, CancellationToken.None).ConfigureAwait(false);
		Require(await index.ReleaseAsync(claim, Suspended, CancellationToken.None).ConfigureAwait(false), "release admitted");
		Require((await ClaimAsync(index, "b", woken).ConfigureAwait(false)).Any(),
			"a wake during the episode must leave the entry active and due");
	}

	/// <summary>One instance id under two tenants is two entries.</summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task SameInstanceIdUnderTwoTenants_IsTwoEntries()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		var id = Guid.NewGuid().ToString("N");
		var a = new WorkflowIndexKey("tenant-a", id);
		var b = new WorkflowIndexKey("tenant-b", id);

		var claimA = await index.CreateAndClaimAsync(a, "wf", "w", LongLease, CancellationToken.None).ConfigureAwait(false);
		var claimB = await index.CreateAndClaimAsync(b, "wf", "w", LongLease, CancellationToken.None).ConfigureAwait(false);
		Require(claimA is not null && claimB is not null, "each tenant's instance must get its own entry");
		Require(claimB!.FencingToken == 1, "tenant B's entry must not share tenant A's token sequence");

		// Waking A must not wake B.
		Require(await index.ReleaseAsync(claimA!, Due(null), CancellationToken.None).ConfigureAwait(false), "release A");
		Require(await index.ReleaseAsync(claimB, Due(null), CancellationToken.None).ConfigureAwait(false), "release B");
		await index.WakeAsync(a, CancellationToken.None).ConfigureAwait(false);
		var due = await index.ClaimDueAsync("w2", 10, LongLease, CancellationToken.None).ConfigureAwait(false);
		Require(due.Any(c => c.Key == a), "the woken tenant's entry must be due");
		Require(!due.Any(c => c.Key == b), "a wake must not cross tenants");
	}

	/// <summary>
	/// The provider's <see cref="IWorkflowStoreAdmin"/> lists, summarizes and counts entries of the ambient
	/// tenant only, by status and workflow name, with the outcome a terminal release recorded.
	/// </summary>
	/// <returns>A task representing the scenario.</returns>
	public virtual async Task Admin_ListsAndSummarizesTheAmbientTenantsEntries()
	{
		var index = await CreateIndexAsync().ConfigureAwait(false);
		Require(index is IWorkflowStoreAdmin, "the provider must expose IWorkflowStoreAdmin over its index");
		var admin = (IWorkflowStoreAdmin)index;
		var tenant = AdminTenantId;
		var name = "admin-" + Guid.NewGuid().ToString("N");

		var running = new WorkflowIndexKey(tenant, Guid.NewGuid().ToString("N"));
		var suspended = new WorkflowIndexKey(tenant, Guid.NewGuid().ToString("N"));
		var completed = new WorkflowIndexKey(tenant, Guid.NewGuid().ToString("N"));
		var faulted = new WorkflowIndexKey(tenant, Guid.NewGuid().ToString("N"));
		var foreign = new WorkflowIndexKey("admin-other-tenant", completed.InstanceId);
		foreach (var key in new[] { running, suspended, completed, faulted, foreign })
		{
			Require(await index.CreateAndClaimAsync(key, name, "a", LongLease, CancellationToken.None).ConfigureAwait(false) is not null,
				"create admitted");
		}

		await ReleaseAsAsync(index, running, new WorkflowIndexRelease(WorkflowIndexStatus.Active, null)).ConfigureAwait(false);
		await ReleaseAsAsync(index, suspended, Suspended).ConfigureAwait(false);
		await ReleaseAsAsync(index, completed, Terminal with { Outcome = WorkflowStatus.Completed }).ConfigureAwait(false);
		await ReleaseAsAsync(index, faulted, Terminal with { Outcome = WorkflowStatus.Faulted }).ConfigureAwait(false);
		await ReleaseAsAsync(index, foreign, Terminal with { Outcome = WorkflowStatus.Completed }).ConfigureAwait(false);

		var all = await admin.QueryWorkflowsAsync(new WorkflowQueryFilter { WorkflowName = name, Take = 10 }, CancellationToken.None)
			.ConfigureAwait(false);
		Require(all.Count == 4, $"the listing must hold the ambient tenant's four entries, held {all.Count}");
		Require(all.All(s => s.TenantId == tenant && s.WorkflowName == name), "every listed entry is the ambient tenant's");

		async Task<IReadOnlyList<WorkflowInstanceSummary>> ByStatus(WorkflowStatus status) =>
			await admin.QueryWorkflowsAsync(new WorkflowQueryFilter { WorkflowName = name, Status = status, Take = 10 }, CancellationToken.None)
				.ConfigureAwait(false);
		Require((await ByStatus(WorkflowStatus.Running).ConfigureAwait(false)).Single().InstanceId == running.InstanceId, "running filter");
		Require((await ByStatus(WorkflowStatus.Suspended).ConfigureAwait(false)).Single().InstanceId == suspended.InstanceId, "suspended filter");
		Require((await admin.GetSummaryAsync(suspended.InstanceId, CancellationToken.None).ConfigureAwait(false))?.Status == WorkflowStatus.Suspended,
			"a suspended entry's summary reports Suspended");
		var done = (await ByStatus(WorkflowStatus.Completed).ConfigureAwait(false)).Single();
		Require(done.InstanceId == completed.InstanceId && done.CompletedAt is not null, "completed filter, with its end time");
		Require((await ByStatus(WorkflowStatus.Faulted).ConfigureAwait(false)).Single().InstanceId == faulted.InstanceId, "faulted filter");

		var page = await admin.QueryWorkflowsAsync(new WorkflowQueryFilter { WorkflowName = name, Skip = 1, Take = 1 }, CancellationToken.None)
			.ConfigureAwait(false);
		Require(page.Count == 1, "paging takes one");

		var summary = await admin.GetSummaryAsync(completed.InstanceId, CancellationToken.None).ConfigureAwait(false);
		Require(summary is { Status: WorkflowStatus.Completed } && summary.TenantId == tenant,
			"the summary is the ambient tenant's entry, not the other tenant's entry with the same instance id");
		Require(await admin.GetSummaryAsync(Guid.NewGuid().ToString("N"), CancellationToken.None).ConfigureAwait(false) is null,
			"an unknown instance has no summary");

		var statistics = await admin.GetStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
		Require(statistics.Running >= 1 && statistics.Completed >= 1 && statistics.Faulted >= 1
			&& statistics.Total >= statistics.Running + statistics.Completed + statistics.Faulted, "the counts cover the entries");
	}

	/// <summary>The tenant the admin resolves for the calling host. Defaults to the framework's single tenant.</summary>
	/// <value>The ambient tenant identifier.</value>
	protected virtual string AdminTenantId => Excalibur.Dispatch.TenantDefaults.DefaultTenantId;

	// Releases an entry this scenario just created, whatever claim it holds (the create's own).
	private static async Task ReleaseAsAsync(IWorkflowInstanceIndex index, WorkflowIndexKey key, WorkflowIndexRelease release)
	{
		// The create claimed with token 1 for owner "a"; that claim is still the holder.
		var claim = new WorkflowIndexClaim(key, "x", "a", 1, 0, DateTimeOffset.UtcNow);
		Require(await index.ReleaseAsync(claim, release, CancellationToken.None).ConfigureAwait(false), "release admitted");
	}

	private static readonly WorkflowIndexRelease Terminal = new(WorkflowIndexStatus.Terminal, null);

	private static readonly WorkflowIndexRelease Suspended = new(WorkflowIndexStatus.Suspended, null);

	private static WorkflowIndexRelease Due(DateTimeOffset? at) => new(WorkflowIndexStatus.Active, at);

	private static WorkflowIndexKey NewKey() => new("conformance", Guid.NewGuid().ToString("N"));

	// Claims due entries and keeps only this scenario's key, so scenarios sharing a store do not interfere;
	// any other claimed entries are released untouched for their own scenario.
	private static async Task<IReadOnlyList<WorkflowIndexClaim>> ClaimAsync(IWorkflowInstanceIndex index, string owner, WorkflowIndexKey key)
	{
		var claims = await index.ClaimDueAsync(owner, 100, LongLease, CancellationToken.None).ConfigureAwait(false);
		foreach (var other in claims.Where(c => c.Key != key))
		{
			_ = await index.ReleaseAsync(other, Due(other.StoreNow), CancellationToken.None).ConfigureAwait(false);
		}

		return claims.Where(c => c.Key == key).ToArray();
	}

	private static async Task<T?> PollAsync<T>(Func<Task<T?>> probe)
		where T : class
	{
		var startedAt = TimeProvider.System.GetTimestamp();
		while (TimeProvider.System.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(15))
		{
			if (await probe().ConfigureAwait(false) is { } found)
			{
				return found;
			}

			await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
		}

		return null;
	}

	private static void Require(bool condition, string because)
	{
		if (!condition)
		{
			throw new TestFixtureAssertionException(because);
		}
	}
}
