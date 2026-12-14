// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing.Snapshots;

/// <summary>
/// The snapshot manager used when the host configures a snapshot trigger and registers no manager of
/// its own. It adds no behaviour: the aggregate builds and applies its own snapshot, and every read and
/// write goes to the registered <see cref="ISnapshotStore"/>.
/// </summary>
/// <param name="store">The registered snapshot store, or <see langword="null"/> when the host has none.</param>
internal sealed class DefaultSnapshotManager(ISnapshotStore? store) : ISnapshotManager
{
	/// <inheritdoc/>
	public Task<ISnapshot> CreateSnapshotAsync<TAggregate>(
		TAggregate aggregate,
		CancellationToken cancellationToken)
		where TAggregate : IAggregateRoot, IAggregateSnapshotSupport
	{
		ArgumentNullException.ThrowIfNull(aggregate);
		return Task.FromResult(aggregate.CreateSnapshot());
	}

	/// <inheritdoc/>
	public Task SaveSnapshotAsync(string streamId, ISnapshot snapshot, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		// The snapshot's category is CONSUMER-SUPPLIED and reaches storage verbatim. ISnapshot declares it
		// as a required init-only property, so a consumer-built snapshot carried an arbitrary value --
		// "orders/2024", an empty string, a name longer than any provider's key column -- straight into
		// the store with nothing between. EventData guards its own identity fields at construction for
		// exactly this reason and says so in a comment; a snapshot guarded none of its own.
		//
		// Checked here rather than on the record because the property is `required ... init`: validating
		// in a setter would refuse the object initializer every consumer uses, and an ISnapshot is also
		// constructed by a store when READING one back, where the stored value is not ours to reject. One
		// call on the write path, which is already a storage round trip.
		StreamNameAttribute.ThrowIfNotAddressable(snapshot.AggregateType, nameof(snapshot));

		// A trigger with no store behind it would otherwise report a snapshot that was never written.
		return store is null
			? throw new InvalidOperationException(
				$"A snapshot was due for aggregate '{streamId}' but no snapshot store is registered. " +
				"Register a snapshot store, or remove the snapshot strategy and auto-snapshot configuration.")
			: store.SaveSnapshotAsync(snapshot, cancellationToken).AsTask();
	}

	/// <inheritdoc />
	public async Task<ISnapshot?> GetLatestSnapshotAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken) =>
		store is null
			? null
			: await store.GetLatestSnapshotAsync(aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc/>
	public Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(
		ISnapshot snapshot,
		CancellationToken cancellationToken)
		where TAggregate : IAggregateRoot, IAggregateSnapshotSupport, new()
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		var aggregate = new TAggregate();
		aggregate.LoadFromSnapshot(snapshot);
		return Task.FromResult(aggregate);
	}
}
