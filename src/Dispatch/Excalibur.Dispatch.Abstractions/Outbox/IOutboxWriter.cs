// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// Buffers outbound messages for staging by the active dispatch pipeline.
/// </summary>
/// <remarks>
/// <para>
/// Inject this interface into handlers after configuring <c>UseOutbox()</c> and an outbox store.
/// Successful completion means the message is buffered, not durably stored or delivered.
/// The buffer retains the message reference; do not mutate it after writing.
/// </para>
/// <para>
/// The framework writer buffers during handler execution. Middleware stages the messages after
/// successful downstream completion. A crash before staging can lose buffered messages;
/// this operation does not enlist a separate business write in a transaction.
/// </para>
/// <para>
/// Buffering requires no runtime code generation or serialization. Configure generated serialization
/// metadata for later staging and delivery when using trimming or Native AOT.
/// For atomic database staging, use the provider's explicit transaction-capable outbox API or
/// the event-sourced repository's transactional staging strategy.
/// </para>
/// </remarks>
public interface IOutboxWriter
{
	/// <summary>
	/// Buffers a message for outbox staging after successful downstream completion.
	/// </summary>
	/// <param name="message">The message to stage.</param>
	/// <param name="destination">Optional destination/topic for the message.</param>
	/// <param name="context">The context of the dispatch this write belongs to: inside a handler, the context parameter of <c>HandleAsync</c>. The message is buffered on it until the dispatch completes.</param>
	/// <param name="cancellationToken">Cancellation token for cancellable implementations. The framework's synchronous buffer does not observe it.</param>
	/// <returns>A task representing buffering, not durable storage or delivery.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="message"/> is null.</exception>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="context"/> is null.</exception>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the dispatch <paramref name="context"/> belongs to has no outbox staging stage.
	/// </exception>
	ValueTask WriteAsync(
		IDispatchMessage message,
		string? destination,
		IMessageContext context,
		CancellationToken cancellationToken);
}
