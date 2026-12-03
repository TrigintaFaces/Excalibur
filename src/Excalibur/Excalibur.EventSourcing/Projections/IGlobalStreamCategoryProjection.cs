// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// A global-stream projection that reads one or more categories: the events of the declared aggregate
/// types only.
/// </summary>
/// <typeparam name="TState">The projection state type.</typeparam>
/// <remarks>
/// <para>
/// The host reads the whole global stream in position order and hands this projection only the events
/// whose stored aggregate type is in <see cref="AggregateTypes"/>, compared ordinally. Events of other
/// types are passed over without being deserialized, and the checkpoint advances through them, so a
/// category subscription resumes from the global position after a restart and keeps the global order
/// across the categories it reads.
/// </para>
/// <para>
/// The set is part of the projection's definition. Changing it changes which events the state was folded
/// from, so raise <see cref="GlobalStreamProjectionOptions.SubscriptionRevision"/> and rebuild when it
/// changes.
/// </para>
/// </remarks>
public interface IGlobalStreamCategoryProjection<TState> : IGlobalStreamProjection<TState>
	where TState : class
{
	/// <summary>
	/// Gets the stored aggregate types whose events this projection receives.
	/// </summary>
	/// <value>The aggregate type names, as stored with each event. Read before each page is applied.</value>
	IReadOnlySet<string> AggregateTypes { get; }
}
