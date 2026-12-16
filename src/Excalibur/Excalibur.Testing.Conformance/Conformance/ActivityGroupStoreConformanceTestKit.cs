// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Testing.Conformance;

/// <summary>Reusable tenant-existence and duplicate-create checks for <see cref="IActivityGroupStore"/>.</summary>
/// <remarks>
/// These arms certify tenant/name existence and insertion of a duplicate (tenant, group, activity)
/// triple. They do not certify catalogue replacement, deletion, caching, or the entire store contract.
/// Provision an exclusively owned test schema before calling an arm, and clean it through your fixture
/// afterward. Each arm resolves one store in one scope and disposes that scope and its container even
/// when an assertion fails. Tenant identifiers are explicit arguments; no ambient tenant is installed.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Conformance arm naming convention")]
public abstract class ActivityGroupStoreConformanceTestKit : ConformanceTestKit
{
	/// <summary>Registers the provider through its public registration extension and supplies its dependencies.</summary>
	/// <param name="services">The services used to resolve the actual provider store.</param>
	/// <remarks>Register the provider, not a constructed store or a test-only scoping decorator.</remarks>
	protected abstract void ConfigureProvider(IServiceCollection services);

	/// <summary>Gets the cancellation token for the current conformance arm.</summary>
	protected virtual CancellationToken TestCancellationToken => CancellationToken.None;

	/// <summary>Requires live owner reads, foreign-tenant refusal in both directions, and missing-name refusal.</summary>
	/// <returns>A task that completes when every existence witness holds.</returns>
	public virtual Task ActivityGroupExistsAsync_ShouldRespectTenantAndName() => WithStoreAsync(async store =>
	{
		var suffix = Guid.NewGuid().ToString("N");
		var tenantA = "a-" + suffix;
		var tenantB = "b-" + suffix;
		var firstGroup = "first-" + suffix;
		var secondGroup = "second-" + suffix;
		var missingGroup = "missing-" + suffix;
		var token = TestCancellationToken;

		Require(await store.CreateActivityGroupAsync(tenantA, firstGroup, "Read", token).ConfigureAwait(false) == 1,
			"The owner group's first insert must add one row before tenant isolation can be tested.");
		Require(await store.ActivityGroupExistsAsync(tenantA, firstGroup, token).ConfigureAwait(false),
			"The owner must find its stored group; an always-false existence check is not conformant.");
		Require(!await store.ActivityGroupExistsAsync(tenantB, firstGroup, token).ConfigureAwait(false),
			"A foreign tenant must not find the owner's group by name.");

		Require(await store.CreateActivityGroupAsync(tenantB, secondGroup, "Write", token).ConfigureAwait(false) == 1,
			"The reverse-direction owner's first insert must add one row.");
		Require(await store.ActivityGroupExistsAsync(tenantB, secondGroup, token).ConfigureAwait(false),
			"The reverse-direction owner must find its stored group.");
		Require(!await store.ActivityGroupExistsAsync(tenantA, secondGroup, token).ConfigureAwait(false),
			"The reverse-direction foreign tenant must not find the owner's group.");
		Require(!await store.ActivityGroupExistsAsync(tenantA, missingGroup, token).ConfigureAwait(false)
			&& !await store.ActivityGroupExistsAsync(tenantB, missingGroup, token).ConfigureAwait(false),
			"A populated tenant must still report a missing group name as absent.");

		Require(await store.CreateActivityGroupAsync(tenantB, firstGroup, "Read", token).ConfigureAwait(false) == 1,
			"Two tenants must each be able to create the same group/activity pair.");
		Require(await store.ActivityGroupExistsAsync(tenantA, firstGroup, token).ConfigureAwait(false)
			&& await store.ActivityGroupExistsAsync(tenantB, firstGroup, token).ConfigureAwait(false),
			"Both owners must find their same-named groups after the second tenant inserts.");
	});

	/// <summary>Requires a duplicate triple to return zero without throwing or duplicating stored membership.</summary>
	/// <returns>A task that completes when duplicate and distinct insertion witnesses hold.</returns>
	public virtual Task CreateActivityGroupAsync_DuplicateTripleShouldReturnZero() => WithStoreAsync(async store =>
	{
		var suffix = Guid.NewGuid().ToString("N");
		var tenant = "owner-" + suffix;
		var group = "group-" + suffix;
		var token = TestCancellationToken;
		Require(await store.CreateActivityGroupAsync(tenant, group, "Read", token).ConfigureAwait(false) == 1,
			"The first triple must insert one row; an inert create cannot certify duplicate behavior.");
		Require(await store.ActivityGroupExistsAsync(tenant, group, token).ConfigureAwait(false),
			"The newly inserted triple must make its group visible to its owner.");
		Require(await store.CreateActivityGroupAsync(tenant, group, "Read", token).ConfigureAwait(false) == 0,
			"An existing tenant/group/activity triple must return zero without throwing.");
		Require(await store.CreateActivityGroupAsync(tenant, group, "Write", token).ConfigureAwait(false) == 1,
			"A different activity in the same group must still insert one row after a duplicate.");

		var groups = await store.FindActivityGroupsAsync(tenant, token).ConfigureAwait(false);
		Require(groups.TryGetValue(SegmentedKey.Compose(tenant, group), out var activities)
			&& activities.Count == 2 && activities.Contains("Read") && activities.Contains("Write"),
			"The group must contain exactly the two distinct activities; the duplicate must add no membership.");
	});

	private async Task WithStoreAsync(Func<IActivityGroupStore, Task> check)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		ConfigureProvider(services);
		await using var provider = services.BuildServiceProvider();
		await using var scope = provider.CreateAsyncScope();
		// One resolved store/backing set spans every tenant. A store per tenant would conceal a missing predicate.
		await check(scope.ServiceProvider.GetRequiredService<IActivityGroupStore>()).ConfigureAwait(false);
	}

	private static void Require(bool condition, string message)
	{
		if (!condition)
		{
			throw new TestFixtureAssertionException(message);
		}
	}
}
