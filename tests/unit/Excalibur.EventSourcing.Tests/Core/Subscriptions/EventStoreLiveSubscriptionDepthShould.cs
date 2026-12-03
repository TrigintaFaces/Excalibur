// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Contract")]
public sealed class EventStoreLiveSubscriptionDepthShould : IAsyncDisposable
{
	private readonly IEventStore _eventStore = A.Fake<IEventStore>();
	private readonly IEventStoreStreamReader _reader = A.Fake<IEventStoreStreamReader>();
	private readonly IEventSerializer _eventSerializer = A.Fake<IEventSerializer>();
	private readonly EventSubscriptionOptions _options;
	private readonly EventStoreLiveSubscription _sut;

	public EventStoreLiveSubscriptionDepthShould()
	{
		A.CallTo(() => _eventStore.GetService(typeof(IEventStoreStreamReader))).Returns(_reader);
		_options = new EventSubscriptionOptions
		{
			PollingInterval = TimeSpan.FromMilliseconds(50),
			MaxBatchSize = 10,
			StartPosition = SubscriptionStartPosition.Beginning,
		};

		_sut = new EventStoreLiveSubscription(
			_eventStore,
			_eventSerializer,
			_options,
			NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
	}

	public async ValueTask DisposeAsync()
	{
		await _sut.DisposeAsync().ConfigureAwait(false);
	}

	[Fact]
	public void ThrowWhenEventStoreIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(
			null!,
			_eventSerializer,
			_options,
			NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance));
	}

	[Fact]
	public void ThrowWhenEventSerializerIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(
			_eventStore,
			null!,
			_options,
			NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance));
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(
			_eventStore,
			_eventSerializer,
			null!,
			NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(
			_eventStore,
			_eventSerializer,
			_options,
			null!, UntenantedContext.Instance));
	}

	[Fact]
	public async Task SubscribeAsyncThrowsWhenStreamIdIsNull()
	{
		await Should.ThrowAsync<ArgumentException>(async () =>
			await _sut.SubscribeAsync(null!, "Order", _ => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public async Task SubscribeAsyncThrowsWhenStreamIdIsEmpty()
	{
		await Should.ThrowAsync<ArgumentException>(async () =>
			await _sut.SubscribeAsync("", "Order", _ => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public async Task SubscribeAsyncThrowsWhenHandlerIsNull()
	{
		await Should.ThrowAsync<ArgumentNullException>(async () =>
			await _sut.SubscribeAsync("stream-1", "Order", null!, CancellationToken.None));
	}

	[Fact]
	public async Task SubscribeAsyncStartsPolling()
	{
		// Arrange
		var firstPollObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				_ = firstPollObserved.TrySetResult();
				return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});

		using var cts = new CancellationTokenSource();

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			firstPollObserved.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		// Assert - polling should call LoadPageAsync at least once
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();
		await _sut.UnsubscribeAsync(CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public async Task UnsubscribeAsyncStopsPolling()
	{
		// Arrange
		var firstPollObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var loadCalls = 0;
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				var count = Interlocked.Increment(ref loadCalls);
				if (count == 1)
				{
					_ = firstPollObserved.TrySetResult();
				}

				return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});

		// No deadline on this token, matching every other test in this file.
		//
		// It carried TimeSpan.FromSeconds(5) and that made the test racy BY CONSTRUCTION rather than
		// by bad luck: the token cancelled the subscription after 5s, while the wait below allows 30s
		// scaled -- 90s on CI. Miss the 5s window and the first poll can never happen, so the signal
		// can never arrive, and the test then burns the full 90s before failing with a timeout that
		// describes the symptom and hides the cause.
		//
		// The polling interval is 50ms, so the window was ~100x the interval and it still lost, once,
		// on a loaded runner -- which is what an inner deadline nested inside an outer wait does.
		// Nothing here needs it: the test unsubscribes explicitly and teardown disposes the subject.
		using var cts = new CancellationTokenSource();

		await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			firstPollObserved.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		// Act
		await _sut.UnsubscribeAsync(CancellationToken.None);
		var callsAfterUnsubscribe = Volatile.Read(ref loadCalls);
		await global::Tests.Shared.Infrastructure.TestTiming.PauseAsync(TimeSpan.FromMilliseconds(250), CancellationToken.None).ConfigureAwait(false);

		// Assert - no additional polls should occur after unsubscribe completes
		Volatile.Read(ref loadCalls).ShouldBe(callsAfterUnsubscribe);
	}

	[Fact]
	public async Task SubscribeAsyncDeliversEventsToHandler()
	{
		// Arrange
		var storedEvent = new StoredEvent(
			"evt-1", "stream-1", "Order", "TestEvent", "data"u8.ToArray(), null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId };

		var domainEvent = A.Fake<IDomainEvent>();
		var callCount = 0;

		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(_ =>
			{
				callCount++;
				return callCount == 1
					? new ValueTask<IReadOnlyList<StoredEvent>>(new[] { storedEvent })
					: new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});

		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);

		var deliveredEvents = new List<IDomainEvent>();
		var deliveredObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var cts = new CancellationTokenSource();

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", events =>
		{
			deliveredEvents.AddRange(events);
			if (events.Count > 0)
			{
				_ = deliveredObserved.TrySetResult();
			}
			return Task.CompletedTask;
		}, cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			deliveredObserved.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		await _sut.UnsubscribeAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert
		deliveredEvents.Count.ShouldBeGreaterThan(0);
		deliveredEvents.ShouldContain(domainEvent);
	}

	[Fact]
	public async Task SubscribeAsyncHandlesDeserializationErrors()
	{
		// Arrange
		var storedEvent = new StoredEvent(
			"evt-1", "stream-1", "Order", "BadEvent", "data"u8.ToArray(), null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId };

		var loadCalls = 0;
		var secondPollObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				var count = Interlocked.Increment(ref loadCalls);
				if (count >= 2)
				{
					_ = secondPollObserved.TrySetResult();
					return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
				}

				return new ValueTask<IReadOnlyList<StoredEvent>>(new[] { storedEvent });
			});

		A.CallTo(() => _eventSerializer.ResolveType("BadEvent")).Throws(new InvalidOperationException("Unknown type"));

		var deliveredEvents = new List<IDomainEvent>();
		using var cts = new CancellationTokenSource();

		// Act - should not throw, deserialization errors are skipped
		await _sut.SubscribeAsync("stream-1", "Order", events =>
		{
			deliveredEvents.AddRange(events);
			return Task.CompletedTask;
		}, cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			secondPollObserved.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		await _sut.UnsubscribeAsync(CancellationToken.None).ConfigureAwait(false);

		// Assert - no events should be delivered (they were all bad)
		deliveredEvents.ShouldBeEmpty();
	}

	[Fact]
	public async Task SubscribeAsyncUsesStartPositionBeginning()
	{
		// Arrange
		_options.StartPosition = SubscriptionStartPosition.Beginning;
		var observedBeginningPosition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((KeyedTenantPartition _, string _, string _, long fromPosition, int _, CancellationToken _) =>
			{
				if (fromPosition == -1L)
				{
					observedBeginningPosition.TrySetResult();
				}

				return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});

		using var cts = new CancellationTokenSource();

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			observedBeginningPosition.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		await cts.CancelAsync().ConfigureAwait(false);

		// Assert - polling should eventually query from beginning
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", -1L, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();
		await _sut.UnsubscribeAsync(CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public async Task SubscribeAsyncUsesStartPositionFromOptions()
	{
		// Arrange
		_options.StartPosition = SubscriptionStartPosition.Position;
		_options.StartPositionValue = 42L;
		_options.PollingInterval = TimeSpan.FromMilliseconds(25);

		var observedConfiguredPosition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((KeyedTenantPartition _, string _, string _, long fromPosition, int _, CancellationToken _) =>
			{
				if (fromPosition == 42L)
				{
					observedConfiguredPosition.TrySetResult();
				}

				return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});

		using var cts = new CancellationTokenSource();

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, cts.Token);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			observedConfiguredPosition.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		await cts.CancelAsync().ConfigureAwait(false);

		// Assert - polling should eventually use configured start position
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", 42L, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();
		await _sut.UnsubscribeAsync(CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public async Task ThrowsObjectDisposedAfterDispose()
	{
		// Arrange
		await _sut.DisposeAsync();

		// Act & Assert
		await Should.ThrowAsync<ObjectDisposedException>(async () =>
			await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public async Task DisposeAsyncIsIdempotent()
	{
		// Act - calling DisposeAsync multiple times should not throw
		await _sut.DisposeAsync();
		await _sut.DisposeAsync();
	}

	[Fact]
	public async Task UnsubscribeAsyncHandlesNoSubscription()
	{
		// Act - unsubscribe without subscribing should not throw
		await _sut.UnsubscribeAsync(CancellationToken.None);
	}
}

#pragma warning restore CA2012

