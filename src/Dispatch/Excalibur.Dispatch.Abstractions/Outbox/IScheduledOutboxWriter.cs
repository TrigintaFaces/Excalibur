// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// Capability an <see cref="IOutboxWriter"/> implements when it can carry a scheduled delivery time.
/// </summary>
/// <remarks>
/// <para>
/// Implement this optional capability alongside <see cref="IOutboxWriter"/> to support
/// <see cref="OutboxWriterExtensions.WriteScheduledAsync"/>. Preserve the requested timestamp through
/// buffering and staging so delivery cannot become eligible before that time.
/// </para>
/// <para>
/// The extension throws <see cref="NotSupportedException"/> when the writer lacks this capability.
/// It never falls back to immediate delivery. Successful completion means buffered, not durably stored.
/// </para>
/// </remarks>
public interface IScheduledOutboxWriter
{
	/// <summary>
	/// Buffers a message for delivery no earlier than <paramref name="scheduledAt"/>.
	/// </summary>
	/// <param name="message">The message to stage.</param>
	/// <param name="destination">Optional destination/topic for the message.</param>
	/// <param name="scheduledAt">The earliest eligible delivery time.</param>
	/// <param name="context">The context of the dispatch this write belongs to: inside a handler, the context parameter of <c>HandleAsync</c>. The message is buffered on it until the dispatch completes.</param>
	/// <param name="cancellationToken">Cancellation token for cancellable implementations. The framework's synchronous buffer does not observe it.</param>
	/// <returns>A task representing buffering, not durable storage or delivery.</returns>
	ValueTask WriteScheduledAsync(
		IDispatchMessage message,
		string? destination,
		DateTimeOffset scheduledAt,
		IMessageContext context,
		CancellationToken cancellationToken);
}
