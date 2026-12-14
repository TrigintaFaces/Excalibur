// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;

namespace Excalibur.Domain.Model;

/// <summary>
/// Provides snapshot and history replay capabilities for an aggregate root.
/// </summary>
/// <remarks>
/// <para>
/// This interface is separated from <see cref="IAggregateRoot"/> following the
/// Interface Segregation Principle (ISP). Not all consumers of aggregates need
/// snapshot or history replay capabilities; many only need core event sourcing
/// operations (raising events, reading uncommitted events, committing).
/// </para>
/// <para>
/// Implementations that support snapshots should implement both <see cref="IAggregateRoot"/>
/// and <see cref="IAggregateSnapshotSupport"/>. The <see cref="AggregateRoot{TKey}"/> base class
/// implements both interfaces.
/// </para>
/// </remarks>
public interface IAggregateSnapshotSupport
{
	/// <summary>
	/// Gets the event-store category under which this aggregate's events and snapshots are addressed.
	/// </summary>
	/// <value>The category name. It reaches storage verbatim.</value>
	/// <remarks>
	/// <para>
	/// <b>It names a CATEGORY, not a stream.</b> A stream is addressed by this name together with the
	/// aggregate's own key, so two instances of one type already occupy different streams and nothing has
	/// to vary this value to separate them.
	/// </para>
	/// <para>
	/// <b>The value is a constant of the type.</b> It must be identical for every instance, every key,
	/// every call, every request, every process, and every version of the assembly, for as long as any
	/// event exists under it. It is not a function of instance state, <b>the aggregate's own key</b>,
	/// ambient state, configuration, tenant or time. The key is named explicitly because deriving the
	/// category from it — returning <c>$"order-{Id}"</c> so that each order gets "its own stream" — is the
	/// most likely wrong implementation and reads as good practice. It is already wrong by construction: a
	/// stream is addressed by this value TOGETHER WITH the key, so two instances of one type occupy
	/// different streams without the category varying at all, and varying it routes one aggregate's
	/// history across several categories instead.
	/// Optimistic concurrency is scoped to a stream: the expected version a save presents is only
	/// meaningful against the stream the events were read from, so a value that varied would compare a
	/// version against a different stream and the check would stop protecting anything while still
	/// appearing to run.
	/// </para>
	/// <para>
	/// The value must be non-empty, no longer than the limit the stream-name attribute states, must begin
	/// and end with an ASCII letter or digit, and must otherwise contain only letters, digits and the
	/// separators <c>.</c>, <c>_</c>, <c>:</c> and <c>-</c>. Declaring it with that attribute establishes
	/// all of this when the attribute is constructed; a type that implements this interface directly is
	/// responsible for the same guarantees.
	/// </para>
	/// <para>
	/// <b>Reading this is otherwise a total operation.</b> The one exception below is a programming error
	/// rather than a runtime condition, and it is unreachable for an aggregate whose repository was
	/// registered, because registration refuses an undeclared type before any instance exists. A caller
	/// building a diagnostic, a log scope or a cache key does not have to handle it.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">
	/// Only for an aggregate that never passed repository registration: one deriving from the framework's
	/// aggregate base while declaring no stream name, or a constructed generic type. A type implementing
	/// this interface directly supplies its own value and does not throw.
	/// </exception>
	string AggregateType { get; }

	/// <summary>
	/// Gets or sets the ETag for optimistic concurrency control.
	/// </summary>
	/// <value>
	/// The ETag value representing the current state version, or <see langword="null"/> if not set.
	/// Used for detecting concurrent modifications when saving aggregates.
	/// </value>
	string? ETag { get; set; }

	/// <summary>
	/// Loads the aggregate state from a history of events.
	/// </summary>
	/// <param name="history">
	/// The sequence of historical events to replay, each paired with the authoritative stream version the
	/// event store assigned to it.
	/// </param>
	/// <remarks>
	/// This method replays events to rebuild aggregate state without adding them
	/// to the uncommitted events collection. Use this for event sourcing replay.
	/// The version is read from the envelope rather than the event payload, so an event that does not
	/// carry its own position replays correctly.
	/// </remarks>
	void LoadFromHistory(IEnumerable<HistoricEvent> history);

	/// <summary>
	/// Loads the aggregate state from a snapshot.
	/// </summary>
	/// <param name="snapshot"> The snapshot to load from. </param>
	void LoadFromSnapshot(ISnapshot snapshot);

	/// <summary>
	/// Creates a snapshot of the current aggregate state.
	/// </summary>
	/// <returns> A snapshot representing the current state. </returns>
	/// <remarks>
	/// This method may require runtime type inspection and dynamic code generation,
	/// which are not compatible with Native AOT compilation scenarios. Consider using
	/// source generation for snapshot creation in AOT-compiled applications.
	/// </remarks>
	ISnapshot CreateSnapshot();
}
