// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class EventStoreLiveSubscriptionShould : IAsyncDisposable
{
	private readonly IEventStore _eventStore;
	private readonly IEventStoreStreamReader _reader = A.Fake<IEventStoreStreamReader>();
	private readonly IEventSerializer _eventSerializer;
	private readonly EventStoreLiveSubscription _sut;

	public EventStoreLiveSubscriptionShould()
	{
		_eventStore = A.Fake<IEventStore>();
		A.CallTo(() => _eventStore.GetService(typeof(IEventStoreStreamReader))).Returns(_reader);
		_eventSerializer = A.Fake<IEventSerializer>();
		_sut = new EventStoreLiveSubscription(
			_eventStore,
			_eventSerializer,
			new EventSubscriptionOptions
			{
				PollingInterval = TimeSpan.FromMilliseconds(50),
				MaxBatchSize = 10,
				StartPosition = SubscriptionStartPosition.Beginning
			},
			NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
	}

	public async ValueTask DisposeAsync()
	{
		await _sut.DisposeAsync();
	}

	[Fact]
	public async Task SubscribeAsync_StartPolling()
	{
		// Arrange
		var loadObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA2012
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.Invokes(() => loadObserved.TrySetResult())
			.Returns(new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>()));
#pragma warning restore CA2012

		var receivedEvents = new List<IDomainEvent>();

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", events =>
		{
			receivedEvents.AddRange(events);
			return Task.CompletedTask;
		}, CancellationToken.None);

		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(

			loadObserved.Task,

			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		// Assert - should have attempted to load events
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();
	}

	[Fact]
	public async Task SubscribeAsync_DeliverEventsToHandler()
	{
		// Arrange
		var storedEvents = new List<StoredEvent>
		{
			new("e1", "stream-1", "Order", "TestEvent", Array.Empty<byte>(), null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId }
		};

		var domainEvent = A.Fake<IDomainEvent>();
#pragma warning disable CA2012
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsNextFromSequence(
				new ValueTask<IReadOnlyList<StoredEvent>>(storedEvents),
				new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>()));
#pragma warning restore CA2012

		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);

		var received = new List<IDomainEvent>();
		var eventObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", events =>
		{
			received.AddRange(events);
			if (received.Count > 0)
			{
				eventObserved.TrySetResult();
			}
			return Task.CompletedTask;
		}, CancellationToken.None);

		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(

			eventObserved.Task,

			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		// Assert
		received.ShouldNotBeEmpty();
	}

	[Fact]
	public async Task UnsubscribeAsync_StopPolling()
	{
		// Arrange
		var loadObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA2012
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.Invokes(() => loadObserved.TrySetResult())
			.Returns(new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>()));
#pragma warning restore CA2012

		await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, CancellationToken.None);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			loadObserved.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		// Act
		await _sut.UnsubscribeAsync(CancellationToken.None);

		// Assert - should complete without error
	}

	[Fact]
	public async Task RefuseNullDeserializationBeforeDeliveringOrAdvancingLaterEvents()
	{
		var bad = new StoredEvent("bad", "stream-1", "Order", "TestEvent", [1], null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId };
		var later = new StoredEvent("later", "stream-1", "Order", "TestEvent", [2], null, 1, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId };
		var nextRead = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
		var reads = 0;
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, "stream-1", "Order", A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((KeyedTenantPartition _, string _, string _, long position, int _, CancellationToken _) =>
			{
				if (Interlocked.Increment(ref reads) == 1)
				{
					return new ValueTask<IReadOnlyList<StoredEvent>>(new[] { bad, later });
				}
				nextRead.TrySetResult(position);
				return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});
		A.CallTo(() => _eventSerializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
		A.CallTo(() => _eventSerializer.DeserializeEvent(bad.EventData!, A<Type>._)).Returns((IDomainEvent)null!);
		A.CallTo(() => _eventSerializer.DeserializeEvent(later.EventData!, A<Type>._)).Returns(A.Fake<IDomainEvent>());
		var received = new List<IDomainEvent>();
		await _sut.SubscribeAsync("stream-1", "Order", events =>
		{
			received.AddRange(events);
			return Task.CompletedTask;
		}, CancellationToken.None);
		long requestedPosition;
		try
		{
			requestedPosition = await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
				nextRead.Task, global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			await _sut.UnsubscribeAsync(CancellationToken.None);
		}
		received.ShouldBeEmpty();
		requestedPosition.ShouldBe(-1);
		A.CallTo(() => _eventSerializer.DeserializeEvent(bad.EventData!, A<Type>._)).MustHaveHappened();
		A.CallTo(() => _eventSerializer.DeserializeEvent(later.EventData!, A<Type>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task SubscribeAsync_ThrowOnNullOrEmptyStreamId()
	{
		await Should.ThrowAsync<ArgumentException>(
			() => _sut.SubscribeAsync(null!, "Order", _ => Task.CompletedTask, CancellationToken.None));
		await Should.ThrowAsync<ArgumentException>(
			() => _sut.SubscribeAsync("", "Order", _ => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public async Task SubscribeAsync_ThrowOnNullHandler()
	{
		await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.SubscribeAsync("stream-1", "Order", null!, CancellationToken.None));
	}

	[Fact]
	public async Task DisposeAsync_BeIdempotent()
	{
		// Act & Assert - should not throw
		await _sut.DisposeAsync();
		await _sut.DisposeAsync();
	}

	[Fact]
	public async Task SubscribeAsync_ThrowWhenDisposed()
	{
		// Arrange
		await _sut.DisposeAsync();

		// Act & Assert
		await Should.ThrowAsync<ObjectDisposedException>(
			() => _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public void ThrowOnNullConstructorArgs()
	{
		var es = A.Fake<IEventStore>();
		var serializer = A.Fake<IEventSerializer>();
		var options = new EventSubscriptionOptions();
		var logger = NullLogger<EventStoreLiveSubscription>.Instance;

		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(null!, serializer, options, logger, UntenantedContext.Instance));
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(es, null!, options, logger, UntenantedContext.Instance));
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(es, serializer, null!, logger, UntenantedContext.Instance));
		Should.Throw<ArgumentNullException>(() => new EventStoreLiveSubscription(es, serializer, options, null!, UntenantedContext.Instance));
	}

	[Fact]
	public async Task ContinuePolling_AfterTransientError()
	{
		// Arrange
		var callCount = 0;
		var secondCallObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA2012
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				callCount++;
				if (callCount >= 2)
				{
					secondCallObserved.TrySetResult();
				}

				return callCount == 1
					? throw new InvalidOperationException("transient")
					: new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
			});
#pragma warning restore CA2012

		// Act
		await _sut.SubscribeAsync("stream-1", "Order", _ => Task.CompletedTask, CancellationToken.None);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			secondCallObserved.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30)));
		// Assert - should have retried after error
		callCount.ShouldBeGreaterThan(1);
	}

	private void SetupEmptyLoad()
	{
#pragma warning disable CA2012
		A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
			.Returns(new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>()));
#pragma warning restore CA2012
	}
}
