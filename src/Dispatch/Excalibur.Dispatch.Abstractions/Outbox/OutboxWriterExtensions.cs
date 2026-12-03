// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// Extension methods for <see cref="IOutboxWriter"/>.
/// </summary>
public static class OutboxWriterExtensions
{
	/// <summary>
	/// Buffers a message for scheduled outbox delivery.
	/// </summary>
	/// <param name="writer">The outbox writer.</param>
	/// <param name="message">The message to stage.</param>
	/// <param name="destination">Optional destination/topic for the message.</param>
	/// <param name="scheduledAt">The earliest eligible delivery time.</param>
	/// <param name="context">The context of the dispatch this write belongs to: inside a handler, the context parameter of <c>HandleAsync</c>. The message is buffered on it until the dispatch completes.</param>
	/// <param name="cancellationToken">Cancellation token forwarded to the scheduling capability.</param>
	/// <returns>A task representing the write operation.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="writer"/> or <paramref name="message"/> is null.</exception>
	/// <exception cref="NotSupportedException">The writer does not implement <see cref="IScheduledOutboxWriter"/>.</exception>
	public static ValueTask WriteScheduledAsync(
		this IOutboxWriter writer,
		IDispatchMessage message,
		string? destination,
		DateTimeOffset scheduledAt,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(writer);
		ArgumentNullException.ThrowIfNull(message);

		if (writer is IScheduledOutboxWriter scheduled)
		{
			return scheduled.WriteScheduledAsync(message, destination, scheduledAt, context, cancellationToken);
		}

		// REFUSE rather than fall back to an immediate write. Falling back looks harmless -- the message is
		// still delivered at least once -- but it delivers at the wrong TIME, which is the one thing the
		// caller used this overload to ask for, and it did so with no error and nothing logged. A consumer
		// scheduling a reminder, a retry, or a delayed compensation got it sent immediately and had no way
		// to find out. Refusing surfaces the unsupported capability at the scheduled write call.
		throw new NotSupportedException(
			$"The registered outbox writer '{writer.GetType().Name}' cannot schedule a message for later "
			+ "delivery, so this call would have written it for immediate delivery instead. Register a writer "
			+ $"implementing {nameof(IScheduledOutboxWriter)}, or call WriteAsync if immediate delivery is "
			+ "what you intended.");
	}
}
