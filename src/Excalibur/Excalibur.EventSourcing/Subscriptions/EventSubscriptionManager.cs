// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Subscriptions;

/// <summary>
/// Default implementation of <see cref="IEventSubscriptionManager"/> that manages
/// named <see cref="EventStoreLiveSubscription"/> instances.
/// </summary>
/// <remarks>
/// <para>
/// This manager creates and tracks subscription instances in a thread-safe
/// <see cref="ConcurrentDictionary{TKey,TValue}"/>. Subscriptions are created
/// lazily and can be retrieved by name.
/// </para>
/// </remarks>
internal sealed class EventSubscriptionManager : IEventSubscriptionManager
{
	private readonly ConcurrentDictionary<string, IEventSubscription> _subscriptions = new();
	private readonly IEventStore _eventStore;
	private readonly ITenantContext _tenantContext;
	private readonly IEventSerializer _eventSerializer;
	private readonly IUpcastingPipeline? _upcastingPipeline;
	private readonly ILoggerFactory _loggerFactory;
	private readonly Lock _admission = new();
	private volatile bool _disposed;
	private Task? _disposeTask;

	/// <summary>
	/// Initializes a new instance of the <see cref="EventSubscriptionManager"/> class.
	/// </summary>
	/// <param name="eventStore">The event store for creating subscriptions.</param>
	/// <param name="eventSerializer">The event serializer.</param>
	/// <param name="loggerFactory">The logger factory.</param>
	/// <param name="tenantContext">The context governing the selected event store.</param>
	/// <param name="upcastingPipeline">The pipeline delivered events are upcast through, or null for none.</param>
	public EventSubscriptionManager(
		IEventStore eventStore,
		IEventSerializer eventSerializer,
		ILoggerFactory loggerFactory, ITenantContext tenantContext,
		IUpcastingPipeline? upcastingPipeline = null)
	{
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
		_eventSerializer = eventSerializer ?? throw new ArgumentNullException(nameof(eventSerializer));
		_loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
		_upcastingPipeline = upcastingPipeline;
	}

	/// <inheritdoc />
	public IEventSubscription CreateSubscription(string name, EventSubscriptionOptions options)
	{
		ArgumentException.ThrowIfNullOrEmpty(name);
		ArgumentNullException.ThrowIfNull(options);

		lock (_admission)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
		}
		// Logger factories are consumer code and may reenter the manager.
		var logger = _loggerFactory.CreateLogger<EventStoreLiveSubscription>();
		lock (_admission)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			if (_subscriptions.ContainsKey(name))
			{
				throw new InvalidOperationException($"A subscription with the name '{name}' already exists.");
			}
			// This sealed constructor only validates and retains dependencies; no callbacks run here.
			var subscription = new EventStoreLiveSubscription(
				_eventStore, _eventSerializer, options, logger, _tenantContext, _upcastingPipeline);
			_subscriptions[name] = subscription;
			return subscription;
		}
	}

	/// <inheritdoc />
	public IEventSubscription? GetSubscription(string name)
	{
		ArgumentException.ThrowIfNullOrEmpty(name);
		return _subscriptions.GetValueOrDefault(name);
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		TaskCompletionSource completion;
		IEventSubscription[] subscriptions;
		lock (_admission)
		{
			// Check even when shutdown has started: a stop callback must not await its own join.
			foreach (var child in _subscriptions.Values)
			{
				if (child is EventStoreLiveSubscription live) { live.RefusePollingReentrancy(); }
			}
			if (_disposeTask is not null) { return new ValueTask(_disposeTask); }
			_disposed = true;
			subscriptions = _subscriptions.Values.ToArray();
			completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_disposeTask = completion.Task;
		}
		_ = CompleteDisposalAsync(subscriptions, completion);
		return new ValueTask(completion.Task);
	}

	private async Task CompleteDisposalAsync(IEventSubscription[] subscriptions, TaskCompletionSource completion)
	{
		List<Exception>? exceptions = null;
		foreach (var subscription in subscriptions)
		{
			if (subscription is not IAsyncDisposable disposable) { continue; }
			try { await disposable.DisposeAsync().ConfigureAwait(false); }
			catch (Exception error)
			{
				exceptions ??= [];
				exceptions.Add(error);
			}
		}
		lock (_admission) { _subscriptions.Clear(); }
		if (exceptions is { Count: > 0 })
		{
			completion.SetException(new AggregateException("One or more subscriptions failed to dispose.", exceptions));
		}
		else { completion.SetResult(); }
	}
}
