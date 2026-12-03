// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Cdc;

/// <summary>
/// Base contract for CDC processors that support batch (poll-based) processing.
/// All CDC providers implement this interface.
/// </summary>
/// <typeparam name="TEvent">The provider-specific change event type.</typeparam>
/// <remarks>
/// <para>
/// This interface defines the minimal CDC processing contract: a single batch
/// processing method. All CDC providers — both poll-based (SQL Server, InMemory)
/// and streaming (MongoDB, CosmosDB, Postgres, DynamoDB, Firestore) — implement
/// this interface.
/// </para>
/// <para>
/// Streaming providers that support continuous processing with position tracking
/// additionally implement <see cref="ICdcStreamProcessor{TEvent, TPosition}"/>,
/// which extends this interface.
/// </para>
/// <para>
/// <b>Usage pattern:</b>
/// <list type="bullet">
/// <item><description>Depend on <c>ICdcProcessor&lt;TEvent&gt;</c> when your code
/// only needs batch processing and should work with all providers.</description></item>
/// <item><description>Depend on <c>ICdcStreamProcessor&lt;TEvent, TPosition&gt;</c>
/// when you need continuous streaming with position management.</description></item>
/// </list>
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Works with ANY CDC provider (SQL Server, MongoDB, etc.)
/// public class BatchProcessor
/// {
///     private readonly ICdcProcessor&lt;MyChangeEvent&gt; _processor;
///
///     public async Task ProcessAsync(CancellationToken ct)
///     {
///         var count = await _processor.ProcessBatchAsync(
///             async (evt, token) => await HandleAsync(evt, token),
///             ct);
///     }
/// }
/// </code>
/// </example>
public interface ICdcProcessor<TEvent> : IAsyncDisposable, IDisposable
{
	/// <summary>
	/// Processes a single batch of CDC changes and returns.
	/// </summary>
	/// <param name="eventHandler">A delegate that handles each change event.</param>
	/// <param name="cancellationToken">A token to observe for cancellation requests.</param>
	/// <returns>The number of events processed in this batch.</returns>
	/// <remarks>
	/// <para>
	/// Use this method for serverless scenarios or when you need explicit
	/// control over batch processing cadence.
	/// </para>
	/// <para>
	/// <b>THIS METHOD ADVANCES NO DURABLE POSITION, AND WHETHER YOU OWE A CONFIRM DEPENDS ON YOUR
	/// PROCESSOR'S TYPE.</b> That is visible in the type system rather than per-provider prose:
	/// </para>
	/// <list type="bullet">
	/// <item>
	/// <description>
	/// If your processor is only an <see cref="ICdcProcessor{TEvent}"/>, its position lives on the SERVER
	/// — a capture-table LSN, a replication slot, a resume token — so there is nothing of yours to
	/// confirm and no confirm method to call. Processing a batch is the whole operation.
	/// </description>
	/// </item>
	/// <item>
	/// <description>
	/// If it is an <see cref="ICdcStreamProcessor{TEvent, TPosition}"/>, the position lives on the CLIENT
	/// and <b>you must confirm it</b> through that interface's
	/// <c>ConfirmPositionAsync</c>. A batch saves nothing and every batch starts from the stored position, so
	/// a host that never confirms re-reads the same window on its next invocation, forever — which bites hardest in
	/// the serverless scenario this method is recommended for, where every invocation is a fresh process
	/// loading a stored checkpoint that nothing moved. See that interface for the sequence and the
	/// ordering rule.
	/// </description>
	/// </item>
	/// </list>
	/// <para>
	/// This replaces an earlier statement that "providers differ in whether a durable position is advanced
	/// on this path at all" and directed readers to "the documentation of the provider you register". The
	/// divergence it described is real, but it is a property of the INTERFACE you hold, and the
	/// per-provider documentation it pointed at did not exist.
	/// </para>
	/// <para>
	/// <b>Redelivery after an abnormal end is provider-specific and this contract does not strengthen
	/// it.</b> Providers differ in whether a batch that ends abnormally — a handler that throws, a
	/// cancelled token, a process that stops — redelivers the changes it had already read.
	/// </para>
	/// <para>
	/// <b>Consumer obligation: handlers MUST be idempotent.</b> A provider that does redeliver does so
	/// without coordinating with the handler, so a handler that succeeded before a batch failed can be
	/// called again with the same change.
	/// </para>
	/// <para>
	/// <b>A return of zero does not necessarily mean "no changes were available".</b> A provider that
	/// holds per-stream state MAY serve overlapping calls single-flight: while one call is processing, a
	/// second returns <c>0</c> immediately without touching the stream, and the work is picked up by a
	/// later invocation. This is specified behaviour rather than a failure — overlapping invocations are
	/// ordinary for the documented timer-trigger usage, and refusing them with an exception would surface
	/// as an unobserved task exception in most hosts. A provider that does this MUST log each skip so it
	/// is distinguishable from a stalled processor. Treat the return value as "changes processed by THIS
	/// call", never as "changes outstanding".
	/// </para>
	/// <para>
	/// <b>THE EXCEPTION CONTRACT, stated because its absence is what let two providers diverge.</b> This
	/// member documented no exception behaviour at all, so there was nothing for an implementation to
	/// diverge FROM and nothing a consumer could write one handler against. A requirement is DECLARED,
	/// never inferred from whatever an implementation happens to do.
	/// </para>
	/// <list type="table">
	/// <item>
	/// <term>the token is cancelled</term>
	/// <description>
	/// <see cref="OperationCanceledException"/>, ALWAYS, on every provider. An implementation whose
	/// client reports a cancelled read as a provider fault MUST translate it, and must do so inside the
	/// innermost layer its resilience pipeline wraps -- otherwise the exception travels that whole
	/// pipeline as a fault and only the consumer-visible type is fixed. A caller must be able to handle
	/// shutdown with one catch across every provider; that parity IS the contract.
	/// </description>
	/// </item>
	/// <item>
	/// <term>a provider or infrastructure fault</term>
	/// <description>
	/// surfaces as the provider's own exception type, unwrapped. This interface deliberately does not
	/// impose a common fault type: a caller diagnosing a database problem needs the provider's error
	/// number and message, and a wrapper would cost them that while adding nothing they can act on.
	/// </description>
	/// </item>
	/// <item>
	/// <term>a handler the caller supplied throws</term>
	/// <description>
	/// propagates unchanged. It is the caller's exception and swallowing it would hide a defect in their
	/// own code behind a processor that appeared to be working.
	/// </description>
	/// </item>
	/// </list>
	/// </remarks>
	/// <exception cref="OperationCanceledException">
	/// <paramref name="cancellationToken"/> was cancelled. This is the documented shutdown path and is
	/// the same on every provider.
	/// </exception>
	Task<int> ProcessBatchAsync(
		Func<TEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken);
}
