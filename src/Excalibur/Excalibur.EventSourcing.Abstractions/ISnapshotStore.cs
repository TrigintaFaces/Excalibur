// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing;

/// <summary>
/// Provides storage operations for aggregate snapshots.
/// </summary>
/// <remarks>
/// <para>
/// Snapshots are used to optimize aggregate hydration by storing periodic state checkpoints.
/// This interface is intentionally separate from event storage for clean separation of concerns.
/// </para>
/// <para>
/// Interface uses ValueTask for synchronous completion optimization.
/// In-memory implementations complete synchronously without allocation overhead.
/// </para>
/// <para>
/// <b>Tenant confinement.</b> Every operation is confined to the ambient tenant established for this
/// store instance: <see cref="GetLatestSnapshotAsync"/> returns the caller's own tenant's latest
/// snapshot and never another tenant's snapshot for the same aggregate, and every save or delete can
/// neither affect nor be affected by another tenant's snapshots under the same identifier. Which
/// mechanism a given provider uses to hold that boundary is declared by its capability marker —
/// <see cref="ITenantScopingCapability{TContract}"/> for a store that reads an ambient tenant — and the
/// package's own <c>ARCHITECTURE.md</c> states the falsifiable guarantee and how it is verified. A store
/// presenting no marker is not confined by the framework.
/// </para>
/// <para>
/// <b>A persistent provider requires a provisioned schema.</b> A provider backed by a relational store
/// requires a snapshot table carrying every column the statements it emits bind, and when one is absent it
/// throws a provider-specific exception this interface does not declare. Apply the provider's schema scripts
/// before the first save, or enable its automatic migration; a host that would rather refuse to start than
/// serve against a schema it cannot use calls <c>AddSnapshotStoreSchemaValidation()</c>.
/// </para>
/// </remarks>
[TenantOwned]
public interface ISnapshotStore : IServiceProvider
{
	/// <summary>
	/// Resolves an optional snapshot-store capability, or <see langword="null"/> when it is unavailable.
	/// </summary>
	/// <param name="serviceType">The capability interface to resolve.</param>
	/// <returns>
	/// An instance assignable to <paramref name="serviceType"/> when this store provides the capability;
	/// otherwise <see langword="null"/>.
	/// </returns>
	/// <remarks>
	/// Resolve capabilities through this method rather than testing the store's type. A store is commonly
	/// reached through a decorator — telemetry, tenant scoping, encryption — whose interface list is fixed
	/// when it is compiled, while the capabilities of the store it wraps are known only at run time. A type
	/// test therefore reports the decorator's own list and hides every capability beneath it. The default
	/// implementation answers for any capability this instance itself implements, so a store that implements
	/// one directly need not override it; decorators override it to answer for the store they wrap.
	/// </remarks>
	/// <exception cref="ArgumentNullException"><paramref name="serviceType"/> is <see langword="null"/>.</exception>
	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType.IsInstanceOfType(this) ? this : null;
	}

	/// <summary>
	/// Gets the latest snapshot for an aggregate.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The latest snapshot, or null if no snapshot exists.</returns>
	/// <remarks>
	/// Confined to the ambient tenant established for this store instance: a snapshot stored under
	/// another tenant for this <paramref name="aggregateId"/> is reported as not found, the same as one
	/// that was never taken.
	/// </remarks>
	ValueTask<ISnapshot?> GetLatestSnapshotAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken);

	/// <summary>
	/// Saves a snapshot for an aggregate, keeping the highest version stored for it.
	/// </summary>
	/// <param name="snapshot">The snapshot to save.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task that represents the asynchronous save operation.</returns>
	/// <remarks>
	/// <para>
	/// <b>Total.</b> Every well-formed snapshot is an acceptable argument. There is no version, payload
	/// size, or identifier shape a caller must avoid, and no state of the store in which a save is
	/// illegal.
	/// </para>
	/// <para>
	/// <b>Monotone upsert, scoped to the interval since the last deletion.</b> After
	/// <c>SaveSnapshotAsync</c> returns normally, the version readable for
	/// <c>(aggregateId, aggregateType)</c> within the ambient tenant is at least the version passed. A
	/// save carrying a version lower than or equal to the stored one is a successful no-op. Monotonicity
	/// does NOT hold across a deletion: <c>DeleteSnapshotsAsync</c>,
	/// <c>DeleteSnapshotsOlderThanAsync</c> and provider-level expiry all remove stored versions, after
	/// which a save may legitimately make a LOWER version readable than was readable before. Saves and
	/// deletions on the same key are not ordered with respect to one another, so a save superseded by a
	/// concurrent deletion has not dropped a snapshot. A caller that requires a specific version to be
	/// readable must re-read it; a normal return does not entitle the caller to infer which version is
	/// readable now, only that the store established one at least as high at the moment it completed. A
	/// store that returns normally having neither stored the snapshot nor established that is in
	/// violation; unresolvable contention is reported as <c>ConcurrencyException</c>, never as success.
	/// </para>
	/// <para>
	/// <b>Modifies only its own key.</b> No other aggregate, aggregate type, or tenant is observably
	/// affected.
	/// </para>
	/// <para>
	/// <b>Faults.</b> Throws only for an invalid argument, for cancellation, or for an infrastructure
	/// failure that prevented the store from establishing the outcome above. Implementations MUST NOT
	/// report a lost race as a fault, and MUST NOT return normally having neither stored the snapshot nor
	/// established that a version at least as high is stored — a silent drop reports success for a
	/// snapshot nobody holds.
	/// </para>
	/// </remarks>
	/// <exception cref="ConcurrencyException">
	/// May be thrown by an implementation that retries a contended write when it exhausts its attempts
	/// without either storing the snapshot or establishing that a version at least as high is already
	/// stored. This is the infrastructure-failure case above, reported in the abstraction's own currency:
	/// the outcome is UNKNOWN, which is why it is a fault rather than the successful no-op that a proven
	/// supersede produces. Implementations that write without retrying cannot reach this state and do not
	/// throw it.
	/// </exception>
	ValueTask SaveSnapshotAsync(
		ISnapshot snapshot,
		CancellationToken cancellationToken);

	/// <summary>
	/// Deletes all snapshots for an aggregate.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task that represents the asynchronous delete operation.</returns>
	ValueTask DeleteSnapshotsAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken);

	/// <summary>
	/// Deletes snapshots older than a specified version.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="olderThanVersion">Delete snapshots with version less than this value.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task that represents the asynchronous delete operation.</returns>
	ValueTask DeleteSnapshotsOlderThanAsync(
		string aggregateId,
		string aggregateType,
		long olderThanVersion,
		CancellationToken cancellationToken);
}
