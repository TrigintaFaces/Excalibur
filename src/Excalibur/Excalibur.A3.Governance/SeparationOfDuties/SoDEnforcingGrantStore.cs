// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.A3.Governance.SeparationOfDuties;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.A3.Governance;

/// <summary>
/// The one separation-of-duties decision for a proposed grant: the conflicts the evaluator reports, and which of
/// them refuse the grant under <see cref="SoDOptions.MinimumEnforcementSeverity"/>.
/// </summary>
/// <remarks>
/// The grant write (<see cref="SoDEnforcingGrantStore"/>) and the preventive middleware both decide through here,
/// so a change to the policies, the evaluator or the severity threshold changes both together.
/// </remarks>
internal static class SoDGrantEnforcement
{
	/// <summary>
	/// Evaluates a proposed grant and splits the conflicts into those that refuse it and those that only warn.
	/// </summary>
	/// <exception cref="InvalidOperationException">The evaluator could not evaluate the proposal.</exception>
	public static async Task<(IReadOnlyList<SoDConflict> Blocking, IReadOnlyList<SoDConflict> Warnings)> DecideAsync(
		ISoDEvaluator evaluator,
		SoDOptions options,
		string userId,
		IReadOnlyList<SoDProposedGrant> proposedGrants,
		string? replacedGrantType,
		CancellationToken cancellationToken)
	{
		var conflicts = await evaluator.EvaluateHypotheticalAsync(userId, proposedGrants, replacedGrantType, cancellationToken)
			.ConfigureAwait(false);
		return Split(conflicts, options);
	}

	private static (IReadOnlyList<SoDConflict> Blocking, IReadOnlyList<SoDConflict> Warnings) Split(
		IReadOnlyList<SoDConflict> conflicts, SoDOptions options)
	{
		if (conflicts.Count == 0)
		{
			return ([], []);
		}

		var blocking = new List<SoDConflict>();
		var warnings = new List<SoDConflict>();
		foreach (var conflict in conflicts)
		{
			(conflict.Severity >= options.MinimumEnforcementSeverity ? blocking : warnings).Add(conflict);
		}

		return (blocking, warnings);
	}

	/// <summary>
	/// Refuses a grant write that the decision blocks, before anything is written. Does nothing when preventive
	/// enforcement is turned off.
	/// </summary>
	/// <exception cref="SoDViolationException">The grant would violate a policy at or above the enforcement severity.</exception>
	public static Task EnsureAllowedAsync(
		IServiceProvider services,
		string userId,
		string qualifier,
		string grantType,
		string? tenantId,
		CancellationToken cancellationToken) =>
		EnsureAllowedAsync(services, userId, [new SoDProposedGrant(qualifier, grantType, tenantId)], replacedGrantType: null, cancellationToken);

	/// <summary>
	/// Refuses a write of a set of grants for one user, evaluated together, before anything is written.
	/// </summary>
	/// <exception cref="SoDViolationException">The grants would violate a policy at or above the enforcement severity.</exception>
	public static async Task EnsureAllowedAsync(
		IServiceProvider services,
		string userId,
		IReadOnlyList<SoDProposedGrant> proposedGrants,
		string? replacedGrantType,
		CancellationToken cancellationToken)
	{
		var options = services.GetRequiredService<IOptions<SoDOptions>>().Value;
		if (!options.EnablePreventiveEnforcement)
		{
			return;
		}

		var (blocking, _) = await DecideAsync(
			services.GetRequiredService<ISoDEvaluator>(), options, userId, proposedGrants, replacedGrantType, cancellationToken)
			.ConfigureAwait(false);

		if (blocking.Count > 0)
		{
			var proposed = string.Join(", ", proposedGrants.Select(static g => $"'{g.Scope}' ({g.GrantType})"));
			throw new SoDViolationException(
				$"Separation of duties refuses granting {proposed} to user '{userId}': policy '{blocking[0].PolicyId}' "
				+ $"and {blocking.Count - 1} other conflict(s) at or above the enforcement severity. Nothing was written.",
				blocking);
		}
	}

	/// <summary>The revoking actor recorded when separation of duties revokes a grant it has just written.</summary>
	public const string RevokedBy = "separation-of-duties";

	/// <summary>
	/// After a grant write has committed, evaluates the user's committed grants as they stand and, when they hold a
	/// conflict at or above the enforcement severity, revokes what the write committed. Does nothing when preventive
	/// enforcement is turned off.
	/// </summary>
	/// <param name="services">The service provider the decision is resolved from.</param>
	/// <param name="userId">The user the write was for.</param>
	/// <param name="revokeWrite">Revokes exactly what the write committed.</param>
	/// <returns>The blocking conflicts found, after the write was revoked; empty when the write stands.</returns>
	/// <remarks>
	/// <para>
	/// The decision before a write reads grants that a concurrent write for the same user may overtake, so two writes
	/// can each pass it and together complete a forbidden pair. Of any two such writes, the one that committed second
	/// reads both here and revokes itself, so no pair outlives its writers. Both may revoke, which refuses toward less
	/// access, never toward a pair.
	/// </para>
	/// <para>
	/// The read and the revoke ignore the caller's cancellation: the write has already committed, and cancelling
	/// here would leave it unverified. A read that faults revokes the write and rethrows (fail closed).
	/// </para>
	/// </remarks>
	public static async Task<IReadOnlyList<SoDConflict>> RevokeIfCommittedConflictAsync(
		IServiceProvider services, string userId, Func<Task> revokeWrite)
	{
		var options = services.GetRequiredService<IOptions<SoDOptions>>().Value;
		if (!options.EnablePreventiveEnforcement)
		{
			return [];
		}

		IReadOnlyList<SoDConflict> conflicts;
		try
		{
			conflicts = await services.GetRequiredService<ISoDEvaluator>()
				.EvaluateCurrentAsync(userId, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception verifyFault)
		{
			try
			{
				await revokeWrite().ConfigureAwait(false);
			}
			catch (Exception revokeFault)
			{
				throw new AggregateException(
					$"Separation of duties could not verify a grant write for user '{userId}' after it committed, and "
					+ "could not revoke it either. The grant may remain in place unverified.",
					verifyFault,
					revokeFault);
			}

			throw;
		}

		var (blocking, _) = Split(conflicts, options);
		if (blocking.Count > 0)
		{
			await revokeWrite().ConfigureAwait(false);
		}

		return blocking;
	}

	/// <summary>The refusal raised after a committed write was found to complete a blocking pair and revoked.</summary>
	public static SoDViolationException Revoked(string userId, string written, IReadOnlyList<SoDConflict> blocking, string? alsoApplied) =>
		new($"Separation of duties revoked {written} from user '{userId}' after writing it: the user's committed grants "
			+ $"hold policy '{blocking[0].PolicyId}' and {blocking.Count - 1} other conflict(s) at or above the enforcement "
			+ "severity, most likely completed by a concurrent grant write for the same user. "
			+ (alsoApplied is null ? string.Empty : alsoApplied + " ")
			+ "Retry once the concurrent write has settled.",
			blocking);

	/// <summary>The instant a separation-of-duties revocation is recorded at.</summary>
	public static DateTimeOffset Now(IServiceProvider services) =>
		(services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
}

/// <summary>
/// The grant store registered by separation-of-duties enforcement: refuses a grant write that would violate a
/// policy at or above the enforcement severity, before the write, and forwards everything else unchanged.
/// </summary>
/// <remarks>
/// <para>
/// This is the enforcement point. Every path that writes a grant through <see cref="IGrantStore"/> — the grant
/// command handlers, provisioning completion, an administrative call made directly on the store — passes here.
/// </para>
/// <para>
/// The evaluator and options are resolved when a grant is written rather than when the store is built, because
/// the default evaluator itself reads grants through <see cref="IGrantStore"/>.
/// </para>
/// </remarks>
internal sealed class SoDEnforcingGrantStore(IGrantStore inner, IServiceProvider services) : IGrantStore, IStoreDecorator
{
	/// <inheritdoc />
	public object InnerStore => inner;

	/// <inheritdoc />
	public async Task<int> SaveGrantAsync(Grant grant, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(grant);

		await SoDGrantEnforcement.EnsureAllowedAsync(
			services, grant.UserId, grant.Qualifier, grant.GrantType, grant.TenantId, cancellationToken).ConfigureAwait(false);

		var saved = await inner.SaveGrantAsync(grant, cancellationToken).ConfigureAwait(false);

		var blocking = await SoDGrantEnforcement.RevokeIfCommittedConflictAsync(services, grant.UserId, () =>
			inner.DeleteGrantAsync(grant.UserId, grant.TenantId, grant.GrantType, grant.Qualifier,
				SoDGrantEnforcement.RevokedBy, SoDGrantEnforcement.Now(services), CancellationToken.None)).ConfigureAwait(false);
		if (blocking.Count > 0)
		{
			throw SoDGrantEnforcement.Revoked(grant.UserId, $"'{grant.Qualifier}' ({grant.GrantType})", blocking, alsoApplied: null);
		}

		return saved;
	}

	/// <inheritdoc />
	public Task<Grant?> GetGrantAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
		inner.GetGrantAsync(userId, tenantId, grantType, qualifier, cancellationToken);

	/// <inheritdoc />
	public Task<IReadOnlyList<Grant>> GetAllGrantsAsync(string userId, CancellationToken cancellationToken) =>
		inner.GetAllGrantsAsync(userId, cancellationToken);

	/// <inheritdoc />
	public Task<IReadOnlyList<Grant>> GetAllGrantsAsync(string userId, bool includeExpired, CancellationToken cancellationToken) =>
		inner.GetAllGrantsAsync(userId, includeExpired, cancellationToken);

	/// <inheritdoc />
	public Task<int> DeleteGrantAsync(string userId, string tenantId, string grantType, string qualifier, string? revokedBy,
		DateTimeOffset? revokedOn, CancellationToken cancellationToken) =>
		inner.DeleteGrantAsync(userId, tenantId, grantType, qualifier, revokedBy, revokedOn, cancellationToken);

	/// <inheritdoc />
	public Task<bool> GrantExistsAsync(string userId, string tenantId, string grantType, string qualifier, CancellationToken cancellationToken) =>
		inner.GrantExistsAsync(userId, tenantId, grantType, qualifier, cancellationToken);

	/// <inheritdoc />
	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(SoDEnforcingGrantStore))
		{
			return this;
		}

		var capability = inner.GetService(serviceType);

		// The activity-group grant contract writes grants too, so it is handed out enforced as well.
		return serviceType == typeof(IActivityGroupGrantStore) && capability is IActivityGroupGrantStore activityGroupGrants
			? SoDEnforcingActivityGroupGrantStore.Wrap(activityGroupGrants, services)
			: capability;
	}
}

/// <summary>
/// The activity-group grant store as separation-of-duties enforcement registers it: each activity-group grant is
/// checked before it is inserted, with the same decision as every other grant write.
/// </summary>
internal class SoDEnforcingActivityGroupGrantStore(IActivityGroupGrantStore inner, IServiceProvider services)
	: IActivityGroupGrantStore, IStoreDecorator
{
	/// <inheritdoc />
	public object InnerStore => inner;

	/// <summary>Gets the store this decorator forwards to.</summary>
	protected IActivityGroupGrantStore Inner => inner;

	/// <summary>Gets the service provider the decision is resolved from.</summary>
	protected IServiceProvider Services => services;

	/// <summary>
	/// Wraps <paramref name="store"/> once, keeping its atomic replacement capability when it has one.
	/// </summary>
	public static IActivityGroupGrantStore Wrap(IActivityGroupGrantStore store, IServiceProvider services) =>
		store switch
		{
			SoDEnforcingActivityGroupGrantStore already => already,
			IActivityGroupGrantReplacement => new SoDEnforcingAtomicActivityGroupGrantStore(store, services),
			_ => new SoDEnforcingActivityGroupGrantStore(store, services),
		};

	/// <inheritdoc />
	public async Task<int> InsertActivityGroupGrantAsync(string userId, string fullName, string tenantId, string grantType,
		string qualifier, DateTimeOffset? expiresOn, string grantedBy, CancellationToken cancellationToken)
	{
		await SoDGrantEnforcement.EnsureAllowedAsync(services, userId, qualifier, grantType, tenantId, cancellationToken)
			.ConfigureAwait(false);

		var inserted = await inner.InsertActivityGroupGrantAsync(
			userId, fullName, tenantId, grantType, qualifier, expiresOn, grantedBy, cancellationToken).ConfigureAwait(false);

		// An activity-group grant is a grant row the decision reads through IGrantStore, so it is revoked there too.
		var blocking = await SoDGrantEnforcement.RevokeIfCommittedConflictAsync(services, userId, () =>
			services.GetRequiredService<IGrantStore>().DeleteGrantAsync(userId, tenantId, grantType, qualifier,
				SoDGrantEnforcement.RevokedBy, SoDGrantEnforcement.Now(services), CancellationToken.None)).ConfigureAwait(false);
		if (blocking.Count > 0)
		{
			throw SoDGrantEnforcement.Revoked(userId, $"'{qualifier}' ({grantType})", blocking, alsoApplied: null);
		}

		return inserted;
	}

	/// <inheritdoc />
	public Task<int> DeleteActivityGroupGrantsByUserIdAsync(string userId, string grantType, CancellationToken cancellationToken) =>
		inner.DeleteActivityGroupGrantsByUserIdAsync(userId, grantType, cancellationToken);

	/// <inheritdoc />
	public Task<int> DeleteAllActivityGroupGrantsAsync(string grantType, CancellationToken cancellationToken) =>
		inner.DeleteAllActivityGroupGrantsAsync(grantType, cancellationToken);

	/// <inheritdoc />
	public Task<IReadOnlyList<string>> GetDistinctActivityGroupGrantUserIdsAsync(string grantType, CancellationToken cancellationToken) =>
		inner.GetDistinctActivityGroupGrantUserIdsAsync(grantType, cancellationToken);
}

/// <summary>
/// The enforcing activity-group grant store over a store that replaces a set of grants in one step: every entry of a
/// replacement is checked before the replacement runs, and one refused entry refuses the whole replacement.
/// </summary>
/// <remarks>
/// Each user's entries are evaluated together, with the user's other grants, and without the grants of the type
/// being replaced (the replacement removes them). So two entries of one snapshot that conflict with each other
/// refuse it, as does one entry that conflicts with a grant the user keeps.
/// </remarks>
internal sealed class SoDEnforcingAtomicActivityGroupGrantStore(IActivityGroupGrantStore inner, IServiceProvider services)
	: SoDEnforcingActivityGroupGrantStore(inner, services), IActivityGroupGrantReplacement
{
	private IActivityGroupGrantReplacement Replacement => (IActivityGroupGrantReplacement)Inner;

	/// <inheritdoc />
	public async Task<IReadOnlyCollection<string>> ReplaceActivityGroupGrantsAsync(
		string grantType, ActivityGroupGrantSnapshot snapshot, CancellationToken cancellationToken)
	{
		await EnsureAllowedAsync(snapshot, grantType, cancellationToken).ConfigureAwait(false);
		var previous = await Replacement.ReplaceActivityGroupGrantsAsync(grantType, snapshot, cancellationToken).ConfigureAwait(false);
		await RevokeConflictedUsersAsync(snapshot).ConfigureAwait(false);
		return previous;
	}

	/// <inheritdoc />
	public async Task<IReadOnlyCollection<string>> ReplaceActivityGroupGrantsForUserAsync(
		string userId, string grantType, ActivityGroupGrantSnapshot snapshot, CancellationToken cancellationToken)
	{
		await EnsureAllowedAsync(snapshot, grantType, cancellationToken).ConfigureAwait(false);
		var previous = await Replacement.ReplaceActivityGroupGrantsForUserAsync(userId, grantType, snapshot, cancellationToken)
			.ConfigureAwait(false);
		await RevokeConflictedUsersAsync(snapshot).ConfigureAwait(false);
		return previous;
	}

	/// <summary>
	/// After a replacement has committed, verifies every user it named and revokes that user's replaced entries when
	/// the user's committed grants hold a blocking pair. Every user is verified even when one of them faults.
	/// </summary>
	private async Task RevokeConflictedUsersAsync(ActivityGroupGrantSnapshot snapshot)
	{
		var grants = Services.GetRequiredService<IGrantStore>();
		var revokedOn = SoDGrantEnforcement.Now(Services);
		var conflicts = new List<SoDConflict>();
		var revokedUsers = new List<string>();
		List<Exception>? faults = null;
		foreach (var user in snapshot.Entries.GroupBy(static e => e.UserId, StringComparer.Ordinal))
		{
			IReadOnlyList<SoDConflict> blocking;
			try
			{
				blocking = await SoDGrantEnforcement.RevokeIfCommittedConflictAsync(Services, user.Key, async () =>
				{
					foreach (var entry in user)
					{
						_ = await grants.DeleteGrantAsync(entry.UserId, entry.TenantId, entry.GrantType, entry.Qualifier,
							SoDGrantEnforcement.RevokedBy, revokedOn, CancellationToken.None).ConfigureAwait(false);
					}
				}).ConfigureAwait(false);
			}
			catch (Exception fault)
			{
				// Rethrown below, once every other user named by the replacement has been verified.
				(faults ??= []).Add(fault);
				continue;
			}

			if (blocking.Count > 0)
			{
				conflicts.AddRange(blocking);
				revokedUsers.Add(user.Key);
			}
		}

		var refusal = conflicts.Count == 0
			? null
			: SoDGrantEnforcement.Revoked(
				string.Join("', '", revokedUsers),
				"the replaced activity-group grants",
				conflicts,
				"The replacement had already removed those users' previous grants of the type, and it stands for every "
				+ "other user it named.");
		if (faults is not null)
		{
			throw new AggregateException(refusal is null ? faults : [.. faults, refusal]);
		}

		if (refusal is not null)
		{
			throw refusal;
		}
	}

	private async Task EnsureAllowedAsync(ActivityGroupGrantSnapshot snapshot, string grantType, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		foreach (var user in snapshot.Entries.GroupBy(static e => e.UserId, StringComparer.Ordinal))
		{
			await SoDGrantEnforcement.EnsureAllowedAsync(
				Services,
				user.Key,
				[.. user.Select(static e => new SoDProposedGrant(e.Qualifier, e.GrantType, e.TenantId))],
				replacedGrantType: grantType,
				cancellationToken).ConfigureAwait(false);
		}
	}
}
