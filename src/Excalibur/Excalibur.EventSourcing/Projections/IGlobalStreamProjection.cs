// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Defines a projection that processes events from the global event stream
/// across all aggregates and types.
/// </summary>
/// <typeparam name="TState">The projection state type.</typeparam>
/// <remarks>
/// <para>
/// Global stream projections differ from per-aggregate projections in that they
/// receive events from all streams. This enables cross-aggregate views such as
/// dashboards, reporting, and analytics.
/// </para>
/// <para>
/// <b>WHAT <c>TState</c> IS, AND WHY YOU MUST SAY.</b> The host constructs a fresh <c>TState</c> on every
/// run and restores its POSITION from a checkpoint store. Those two facts are only compatible under one of
/// two readings, and your host cannot infer which one you built:
/// </para>
/// <para>
/// If the state object IS the projection -- a counter, a dashboard aggregate, an in-memory view you read
/// directly -- then it must be folded from the beginning of the stream on every run, because it starts
/// empty every run. This is the DEFAULT, so a consumer who declares nothing gets the behaviour this
/// parameter's name implies.
/// </para>
/// <para>
/// If instead your apply method writes the durable effect itself -- to a store, an index, a queue -- and
/// the state merely carries per-run context, declare
/// <c>GlobalStreamProjectionOptions.StateDurability = ProcessLocalScratch</c>. The host then resumes from
/// the checkpoint instead of repeating work that already landed.
/// </para>
/// <para>
/// Either way, effects your apply method performs outside the state object must be idempotent: the effect
/// and the checkpoint commit are separate operations, so a crash between them redelivers.
/// </para>
/// <para>
/// Implement this interface and register it with a
/// <see cref="GlobalStreamProjectionHost{TState}"/> to process events continuously.
/// </para>
/// </remarks>
public interface IGlobalStreamProjection<TState>
	where TState : class
{
	/// <summary>
	/// Applies a domain event to the projection state.
	/// </summary>
	/// <param name="domainEvent">The domain event to apply.</param>
	/// <param name="state">
	/// The projection state for this run. What that means -- and whether it is CURRENT -- depends on the
	/// durability your host declares.
	/// </param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	Task ApplyAsync(IDomainEvent domainEvent, TState state, CancellationToken cancellationToken);
}
