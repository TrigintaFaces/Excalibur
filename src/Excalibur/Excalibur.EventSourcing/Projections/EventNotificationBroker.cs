// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Default implementation of <see cref="IEventNotificationBroker"/> that invokes the notification
/// handlers after events are committed.
/// </summary>
/// <remarks>
/// <para>
/// Handlers run sequentially, one event at a time in commit order, resolved from a fresh DI scope,
/// under a bound this broker mints rather than the caller's cancellation token.
/// </para>
/// <para>Inline projections complete through the shared ordered processor after notifications.</para>
/// </remarks>
internal sealed class EventNotificationBroker : IEventNotificationBroker
{
	private readonly IServiceScopeFactory _scopeFactory;
	private readonly IOptions<EventNotificationOptions> _options;
	private readonly ILogger<EventNotificationBroker> _logger;
	private readonly TimeProvider _timeProvider;
	private readonly InlineProjectionCoordinator? _inline;
	private readonly IReadOnlyDictionary<Type, IEventNotificationDispatch> _dispatchers;

	public EventNotificationBroker(
		IServiceScopeFactory scopeFactory,
		IOptions<EventNotificationOptions> options,
		ILogger<EventNotificationBroker> logger,
		IEnumerable<EventNotificationServiceCollectionExtensions.IConfigureProjection> projectionConfigurations,
		TimeProvider? timeProvider = null,
		InlineProjectionCoordinator? inline = null,
		IEnumerable<IEventNotificationDispatch>? dispatchers = null)
	{
		ArgumentNullException.ThrowIfNull(scopeFactory);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_scopeFactory = scopeFactory;
		_options = options;
		_logger = logger;
		_timeProvider = timeProvider ?? TimeProvider.System;
		_inline = inline;
		_dispatchers = dispatchers?.ToDictionary(d => d.EventType) ?? new Dictionary<Type, IEventNotificationDispatch>();

		// Eagerly invoke all deferred projection configurations (B2 fix).
		// IConfigureProjection instances are registered by AddProjection<T>() but
		// need to be resolved and invoked to populate the IProjectionRegistry.
		foreach (var config in projectionConfigurations)
		{
			config.Configure();
		}
	}

	/// <inheritdoc />
	public async Task<ProjectionCompletion> NotifyAsync(
		IReadOnlyList<IDomainEvent> events,
		EventNotificationContext context)
	{
		ArgumentNullException.ThrowIfNull(events);
		ArgumentNullException.ThrowIfNull(context);

		if (events.Count == 0)
		{
			// Nothing was committed, so there is nothing for a projection to catch up to and no wait was
			// requested. Distinct from a wait that was requested and did not complete.
			return new ProjectionCompletion(ProjectionFreshness.NotRequested);
		}

		var opts = _options.Value;

		// THE TOKEN IS MINTED HERE, AND IT IS NOT THE CALLER'S. Every consumer of this phase -- inline
		// projections and notification handlers alike -- routes through this one method, so the detach
		// lives here and no call site gets to decide. The caller's token was threaded straight through
		// until now, which meant a shut-down host or an abandoned request could cancel work whose
		// subject was already durable: the save succeeded, the read model did not get it, and the
		// caller was told the save failed.
		//
		// A bound rather than CancellationToken.None, because an unresponsive store must not be able to
		// hold a save open forever. It is a backstop; see PostCommitTimeout for why it is not a budget.
		using var bound = new CancellationTokenSource(opts.PostCommitTimeout, _timeProvider);

		// Notifications retain their own failure policy. Inline completion below drives the ordered
		// durable stream through this commit's position; it never folds the local events a second time.
		var notifications = InvokeNotificationHandlersAsync(events, context, opts.FailurePolicy, bound.Token);
		try
		{
			await notifications.WaitAsync(bound.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (bound.IsCancellationRequested)
		{
			// Stop waiting even if an asynchronous handler ignores cancellation. The invocation owns its
			// scope until it really finishes; disposing it here would invalidate a running handler's
			// dependencies. Observe any eventual failure, and do not retry an effect already in flight.
			_ = ObserveTimedOutNotificationAsync(notifications);
			var timeout = new TimeoutException("The post-commit notification deadline expired. Events remain committed; a running handler may still complete.");
			_logger.LogError(timeout, "Post-commit notification timed out for aggregate {AggregateType}/{AggregateId}.",
				context.AggregateType, context.AggregateId);
			if (opts.FailurePolicy == NotificationFailurePolicy.Propagate)
			{
				throw timeout;
			}
		}
		if (_inline is not null)
		{
			return await _inline.CompleteAsync(context, events).ConfigureAwait(false);
		}

		// No Inline projection is registered, so nothing was waited for. This is not a degraded answer:
		// an Async-only host never asked for read-your-writes at the save, and saying "not requested"
		// keeps that distinguishable from a wait that was asked for and did not complete.
		return new ProjectionCompletion(ProjectionFreshness.NotRequested);
	}

	private async Task ObserveTimedOutNotificationAsync(Task notifications)
	{
		try
		{
			await notifications.ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "A post-commit notification failed after its caller stopped waiting.");
		}
	}

	private async Task InvokeNotificationHandlersAsync(
		IReadOnlyList<IDomainEvent> events,
		EventNotificationContext context,
		NotificationFailurePolicy failurePolicy,
		CancellationToken cancellationToken)
	{
		// Notification handlers may be registered scoped; this broker is a singleton, so resolve
		// them from a fresh DI scope rather than the captured root provider (which throws under
		// scope validation: "Cannot resolve scoped service ... from root provider").
		await using var scope = _scopeFactory.CreateAsyncScope();

		foreach (var @event in events)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var eventType = @event.GetType();

			// Every supported registration supplies a typed dispatcher for its event type, and a handler
			// registered any other way is refused at host start, so an event with no dispatcher has no
			// handler to run.
			if (!_dispatchers.TryGetValue(eventType, out var dispatcher))
			{
				continue;
			}

			foreach (var handler in dispatcher.GetHandlers(scope.ServiceProvider))
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (handler is null)
				{
					continue;
				}

				try
				{
					await dispatcher.InvokeAsync(handler, @event, context, cancellationToken).ConfigureAwait(false);
				}
#pragma warning disable CA1031 // Catch general exceptions -- handlers should not crash the notification pipeline
				catch (Exception ex)
#pragma warning restore CA1031
				{
					HandleNotificationError(ex, handler, eventType, context, failurePolicy);
				}
			}
		}
	}

	private void HandleNotificationError(
		Exception ex,
		object handler,
		Type eventType,
		EventNotificationContext context,
		NotificationFailurePolicy failurePolicy)
	{
		_logger.LogError(
			ex,
			"Event notification handler '{HandlerType}' failed for event '{EventType}' " +
			"on aggregate {AggregateType}/{AggregateId}.",
			handler.GetType().Name,
			eventType.Name,
			context.AggregateType,
			context.AggregateId);

		if (failurePolicy == NotificationFailurePolicy.Propagate)
		{
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
		}
	}
}
