// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Cdc;

/// <summary>
/// Extended contract for CDC processors that support continuous streaming
/// with position tracking.
/// </summary>
/// <typeparam name="TEvent">The provider-specific change event type.</typeparam>
/// <typeparam name="TPosition">The provider-specific position type used for checkpointing.</typeparam>
/// <remarks>
/// <para>
/// Streaming providers (MongoDB, CosmosDB, Postgres, DynamoDB, Firestore) implement
/// this interface. Poll-only providers (SQL Server, InMemory) implement only
/// <see cref="ICdcProcessor{TEvent}"/>.
/// </para>
/// <para>
/// This interface follows the Interface Segregation Principle: consumers that
/// only need batch processing depend on the base <see cref="ICdcProcessor{TEvent}"/>
/// and work with all providers. Consumers that need streaming with position
/// management depend on this extended interface, which provides compile-time
/// safety — attempting to inject a poll-only provider produces a compile error
/// rather than a runtime <see cref="NotSupportedException"/>.
/// </para>
/// <para>
/// <b>Position tracking:</b> Each provider has a structurally unique position type
/// (LSN pair, resume token, WAL offset, shard iterators, continuation token).
/// The <typeparamref name="TPosition"/> generic parameter captures this without
/// requiring a common marker interface that would add no value.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Only works with streaming CDC providers
/// public class StreamProcessor
/// {
///     private readonly ICdcStreamProcessor&lt;MongoDbDataChangeEvent, MongoDbCdcPosition&gt; _processor;
///
///     public async Task RunAsync(CancellationToken ct)
///     {
///         await _processor.StartAsync(
///             async (evt, token) => await HandleAsync(evt, token),
///             ct);
///     }
/// }
/// </code>
/// </example>
public interface ICdcStreamProcessor<TEvent, TPosition> : ICdcProcessor<TEvent>
{
	/// <summary>
	/// Starts continuous CDC processing until cancellation.
	/// </summary>
	/// <param name="eventHandler">A delegate that handles each change event.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>A task that completes when processing stops due to cancellation.</returns>
	/// <remarks>
	/// This method runs continuously until cancelled. It automatically handles
	/// connection management, reconnection, and position tracking.
	/// Position is confirmed after each successfully processed event.
	/// Use <see cref="ICdcProcessor{TEvent}.ProcessBatchAsync"/> for manual batch control.
	/// </remarks>
	Task StartAsync(
		Func<TEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken);

	/// <summary>
	/// Gets the position processing has reached.
	/// </summary>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>
	/// After a batch, the position that batch reached, which is the value to pass to
	/// <see cref="ConfirmPositionAsync"/>; otherwise the stored position, or a beginning position if none exists.
	/// </returns>
	/// <remarks>
	/// This is NOT the stored position. A provider that reports the stored position here makes the documented
	/// confirm save what is already saved, and the host reads the same window again on every call.
	/// </remarks>
	Task<TPosition> GetCurrentPositionAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Confirms that all events up to the specified position have been processed.
	/// </summary>
	/// <param name="position">The position to confirm.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// <para>
	/// This persists the position to the state store, and it is the ONLY thing that does. On restart,
	/// processing resumes from the last confirmed position.
	/// </para>
	/// <para>
	/// <b>Under <see cref="StartAsync"/> the processor confirms for you. Under
	/// <c>ProcessBatchAsync</c> it does NOT, and calling this is REQUIRED rather than optional.</b>
	/// Processing a batch moves the in-memory position only, so a host that polls batches and never
	/// confirms re-reads the same window on its next invocation, forever. This matters most in the
	/// serverless scenario <c>ProcessBatchAsync</c> is recommended for, where every invocation is a fresh
	/// process loading a stored checkpoint that nothing moved — so the symptom is not a slow drift but a
	/// processor that never advances at all, while reporting a positive processed count every time.
	/// </para>
	/// <para>
	/// <b>The sequence is three calls, and the order of the middle one is the point:</b>
	/// </para>
	/// <code>
	/// var processed = await processor.ProcessBatchAsync(handler, cancellationToken);
	/// if (processed &gt; 0)
	/// {
	///     await CommitMyOwnWorkAsync();   // YOUR side durable first
	///     var position = await processor.GetCurrentPositionAsync(cancellationToken);
	///     await processor.ConfirmPositionAsync(position, cancellationToken);
	/// }
	/// </code>
	/// <para>
	/// <b>Every batch starts from the STORED position.</b> If you do not confirm, because your own commit
	/// failed, the next batch delivers the same changes again, in this process as well as after a restart.
	/// A provider that instead continued from an in-memory position would let a later confirm cover a batch
	/// you never committed. Confirm after a batch that reports zero changes too when the position moved past
	/// changes your filter excluded; it is harmless and saves re-reading them.
	/// </para>
	/// <para>
	/// <b>One thing a batch may save for you.</b> A position that hands nothing of yours to the handler and
	/// without which the stream could not be reopened, such as a namespace invalidation met before any change
	/// in that batch. A provider that does this says so in its own documentation.
	/// </para>
	/// <para>
	/// <b>Why the caller owns this rather than the processor.</b> Confirming is how you say "my side is
	/// durable". A processor that advanced the position itself would checkpoint before your downstream
	/// commit, so a crash in between would lose those changes with nothing to replay them from. Owning the
	/// confirm is the stronger contract, and it matches how the major cloud event processors checkpoint.
	/// </para>
	/// <para>
	/// <b>The sequence cannot skip an unhandled change.</b> The position reported by
	/// <see cref="GetCurrentPositionAsync"/> advances only after a handler has returned for that change,
	/// so it never names a change no handler saw — including after a handler throws mid-batch, where it
	/// stays at the last change that succeeded. Confirming it is therefore always safe.
	/// </para>
	/// <para>
	/// <b>Under overlapping invocations it is safe but not ordered.</b> Two confirms may store positions
	/// out of order, which can re-deliver an already-handled change. That is duplication, never loss, and
	/// CDC handlers must be idempotent regardless.
	/// </para>
	/// </remarks>
	Task ConfirmPositionAsync(TPosition position, CancellationToken cancellationToken);
}
