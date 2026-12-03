// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing;

/// <summary>
/// Repository for loading and saving event-sourced aggregates with generic key support.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
/// <typeparam name="TKey">The type of the aggregate identifier.</typeparam>
/// <remarks>
/// <para>
/// This interface provides CQRS write-side event sourcing repository operations:
/// <list type="bullet">
/// <item>Load and save with strongly-typed keys</item>
/// <item>ETag-based optimistic concurrency control</item>
/// <item>Existence checks and soft delete via tombstone events</item>
/// </list>
/// </para>
/// <para>
/// This interface follows CQRS best practice: it provides write-side operations only.
/// Query operations belong in a separate read model or projection store.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public class OrderRepository : IEventSourcedRepository&lt;OrderAggregate, Guid&gt;
/// {
///     // Implementation
/// }
///
/// // Usage
/// var order = await repository.GetByIdAsync(orderId, ct);
/// await repository.SaveAsync(order, order.ETag, ct);
/// </code>
/// </example>
public interface IEventSourcedRepository<TAggregate, TKey>
	where TAggregate : class, IAggregateRoot<TKey>, IAggregateSnapshotSupport
	where TKey : notnull
{
	/// <summary>
	/// Gets an aggregate by its strongly-typed identifier.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>
	/// The aggregate if found; <see langword="null"/> if, and only if, no stream exists for the identifier.
	/// A fabricated or empty aggregate is never returned.
	/// </returns>
	/// <exception cref="ErasedStreamException">
	/// The stream exists and has been erased. The exception carries no identifier. Do not retry, and do not
	/// log the identifier you passed beside it.
	/// </exception>
	Task<TAggregate?> GetByIdAsync(TKey aggregateId, CancellationToken cancellationToken);

	/// <summary>
	/// Saves an aggregate and its uncommitted events.
	/// </summary>
	/// <param name="aggregate">The aggregate to save.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>A task that represents the asynchronous save operation.</returns>
	Task<SaveResult> SaveAsync(TAggregate aggregate, CancellationToken cancellationToken);

	/// <summary>
	/// Saves an aggregate after checking a caller-supplied ETag precondition.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the check behind an HTTP <c>If-Match</c>: the client sends back the ETag it was given, the host
	/// loads the aggregate, and this overload refuses the save when the loaded aggregate's ETag differs, meaning
	/// the aggregate changed since the client read it. The repository sets the aggregate's ETag from the stream
	/// version when it loads or saves it; the comparison is against that value and does not read the store again.
	/// </para>
	/// <para>
	/// A writer that commits between this host's load and its save is refused by the event store's
	/// expected-version check on append, which every save performs whether or not an ETag is passed. The two
	/// checks together give optimistic concurrency from the client's read to the append. Do not assign the
	/// aggregate's ETag yourself; a value you set is the one this precondition is compared against.
	/// </para>
	/// </remarks>
	/// <param name="aggregate">The aggregate to save.</param>
	/// <param name="expectedETag">
	/// The ETag the caller last saw. If the loaded aggregate's ETag differs,
	/// a <see cref="Excalibur.Data.ConcurrencyException"/> is thrown.
	/// Pass <see langword="null"/> to skip ETag validation.
	/// </param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>A task that represents the asynchronous save operation.</returns>
	/// <exception cref="Excalibur.Data.ConcurrencyException">
	/// Thrown when the expected ETag doesn't match the current aggregate ETag.
	/// </exception>
	Task<SaveResult> SaveAsync(TAggregate aggregate, string? expectedETag, CancellationToken cancellationToken);

	/// <summary>
	/// Checks if an aggregate exists.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns><see langword="true"/> if the aggregate's stream holds any event; otherwise, <see langword="false"/>.</returns>
	/// <remarks>
	/// A store that can report a stream's highest version answers this without loading the stream. An erased
	/// stream still holds its tombstoned events, so this can be <see langword="true"/> for an aggregate whose
	/// <see cref="GetByIdAsync"/> throws <see cref="ErasedStreamException"/>.
	/// </remarks>
	Task<bool> ExistsAsync(TKey aggregateId, CancellationToken cancellationToken);
}

/// <summary>
/// Repository for loading and saving event-sourced aggregates with string identifiers.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
/// <remarks>
/// <para>
/// This is a convenience interface for aggregates using string identifiers.
/// For other key types, use <see cref="IEventSourcedRepository{TAggregate, TKey}"/>.
/// </para>
/// </remarks>
public interface IEventSourcedRepository<TAggregate> : IEventSourcedRepository<TAggregate, string>
	where TAggregate : class, IAggregateRoot<string>, IAggregateSnapshotSupport
{
}
