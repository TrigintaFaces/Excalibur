// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Outbox;

namespace Excalibur.Dispatch.Middleware.Outbox;

/// <summary>
/// Buffers messages in <see cref="OutboxContext"/> for post-processing flush
/// by <see cref="OutboxStagingMiddleware"/>.
/// </summary>
/// <remarks>
/// This is the <see cref="IOutboxWriter"/> implementation registered by <c>UseOutbox()</c>. Messages are
/// buffered during handler execution and staged after the handler completes.
/// </remarks>
internal sealed class DeferredOutboxWriter : IOutboxWriter, IScheduledOutboxWriter
{
	/// <inheritdoc />
	public ValueTask WriteAsync(
		IDispatchMessage message,
		string? destination,
		IMessageContext context,
		CancellationToken cancellationToken) =>
		Buffer(message, destination, scheduledAt: null, context);

	/// <inheritdoc />
	public ValueTask WriteScheduledAsync(
		IDispatchMessage message,
		string? destination,
		DateTimeOffset scheduledAt,
		IMessageContext context,
		CancellationToken cancellationToken) =>
		Buffer(message, destination, scheduledAt, context);

	private static ValueTask Buffer(IDispatchMessage message, string? destination, DateTimeOffset? scheduledAt, IMessageContext context)
	{
		ArgumentNullException.ThrowIfNull(message);

		ArgumentNullException.ThrowIfNull(context);

		var outboxContext = context.GetItem<OutboxContext>("OutboxContext")
			?? throw new InvalidOperationException(
				"This handler wrote to the outbox, but the dispatch pipeline it ran on has no outbox " +
					"staging stage, so the write has nowhere to be held until downstream processing completes. Two " +
				"things are needed and they are separate. First, register a store for YOUR provider: a " +
				"polling provider such as SQL Server or Postgres registers IOutboxStore, and a change-feed " +
				"provider such as Cosmos DB, DynamoDB or Firestore registers its own contract and declares " +
				"the staging capability. Either satisfies this, so if you are on a change-feed provider do " +
				"NOT add a SQL registration -- the store you need is the one your provider already has. " +
				"Second, add the staging " +
				"middleware to the pipeline this message dispatches on, with " +
				"pipeline.Use<OutboxStagingMiddleware>(). Both are yours to add on purpose: this " +
				"framework seats no middleware you did not ask for, so that a host which does not use " +
				"an outbox pays nothing for one.");

		outboxContext.AddOutboundMessage(message, destination, scheduledAt);

		return ValueTask.CompletedTask;
	}
}
