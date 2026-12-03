// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch;

/// <summary>
/// Defines a handler for processing events in the messaging pipeline.
/// </summary>
/// <typeparam name="TEvent"> The type of event to handle. </typeparam>
/// <remarks>
/// Implement this interface to react to events that have occurred in the system. Unlike action handlers, multiple event handlers can
/// process the same event, supporting the publish-subscribe pattern. Common use cases include:
/// <list type="bullet">
/// <item> Updating read models and projections </item>
/// <item> Triggering workflows and side effects </item>
/// <item> Sending notifications and alerts </item>
/// <item> Maintaining audit logs and analytics </item>
/// <item> Cache invalidation and synchronization </item>
/// </list>
/// Event handlers should be idempotent as events may be redelivered. The contravariant in modifier allows handlers to process base event types.
/// </remarks>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
	Justification = "Event handler pattern intentionally uses the Handler suffix.")]
public interface IEventHandler<in TEvent>
	where TEvent : IDispatchEvent
{
	/// <summary>
	/// Handles the specified event asynchronously.
	/// </summary>
	/// <param name="eventMessage"> The event to handle. </param>
	/// <param name="context"> The context of the dispatch that delivered this message: its correlation and causation identifiers, tenant, user and items. It is valid only while this call is running; do not keep a reference to it after the returned operation completes. </param>
	/// <param name="cancellationToken"> The cancellation token to observe. </param>
	/// <returns> A value task representing the asynchronous operation; a synchronously completing handler allocates nothing for it. </returns>
	/// <remarks>
	/// Implementations should be idempotent to handle potential redelivery. Event handlers execute independently; one handler's failure
	/// doesn't affect others. Consider the eventual consistency implications when designing event handlers.
	/// <para>
	/// A fault thrown here reaches the publisher unchanged when it is the only one: the publisher catches
	/// this exact exception type whether one handler or several are subscribed. Only when two or more
	/// handlers fail for the same event does the publisher see an <see cref="AggregateException"/> carrying
	/// all of them.
	/// </para>
	/// </remarks>
	ValueTask HandleAsync(TEvent eventMessage, IMessageContext context, CancellationToken cancellationToken);
}
