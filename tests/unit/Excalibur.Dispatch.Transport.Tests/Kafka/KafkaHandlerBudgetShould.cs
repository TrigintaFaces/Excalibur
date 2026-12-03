// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using System.Diagnostics.Metrics;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// The push subscriber runs each handler against a budget below <c>max.poll.interval.ms</c>, because the consumer is
/// evicted from its group if it does not poll within that interval and the partition's records then run on the new
/// owner. A handler that outlives the budget is cancelled and treated as lost: nothing is committed for its record,
/// which is sought back. A handler that finishes inside the budget is settled as before.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class KafkaHandlerBudgetShould
{
	private const string Topic = "orders";
	private static readonly TopicPartition Partition0 = new(Topic, new Partition(0));
	private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

	[Fact]
	public async Task Cancel_a_handler_that_outlives_the_budget_and_commit_nothing_for_its_record()
	{
		await using var fixture = new Fixture(records: 1);
		CancellationToken handlerToken = default;
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		fixture.Start(async (_, token) =>
		{
			handlerToken = token;
			started.TrySetResult();
			using var either = CancellationTokenSource.CreateLinkedTokenSource(token, fixture.Kill);
			await Task.Delay(Timeout.InfiniteTimeSpan, either.Token);
			return MessageAction.Acknowledge;
		});

		await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
		fixture.Clock.Advance(Budget);
		await WaitUntilAsync(() => handlerToken.IsCancellationRequested, "the handler's token is cancelled at the budget");

		await WaitUntilAsync(() => fixture.Seeks > 0, "LIVENESS: the lost record is sought back at once, without a backoff");
		fixture.Commits.ShouldBe(0, "nothing may be committed for a record whose handler outlived the budget");
	}

	[Fact]
	public async Task Treat_a_handler_that_ignores_its_token_and_returns_after_the_budget_as_lost()
	{
		await using var fixture = new Fixture(records: 1);
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		fixture.Start(async (_, _) =>
		{
			started.TrySetResult();
			await release.Task.WaitAsync(fixture.Kill);
			return MessageAction.Acknowledge;
		});

		await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
		fixture.Clock.Advance(Budget + TimeSpan.FromSeconds(1));
		release.TrySetResult();
		await WaitUntilAsync(() => fixture.Exceeded > 0, "the overrun is counted");

		// No backoff: the handler has already used the budget, and waiting a backoff on the poll loop as well would
		// carry the consumer past max.poll.interval.ms. The clock is not advanced here.
		await WaitUntilAsync(() => fixture.Seeks > 0, "LIVENESS: the lost record is sought back at once, without a backoff");
		fixture.Commits.ShouldBe(0, "an acknowledgement after the budget may not commit: the partition may already be another member's");
	}

	[Fact]
	public async Task Commit_a_record_whose_handler_finishes_inside_the_budget()
	{
		await using var fixture = new Fixture(records: 1);

		fixture.Start((_, _) => Task.FromResult(MessageAction.Acknowledge));

		await WaitUntilAsync(() => fixture.Commits > 0, "LIVENESS: a handler inside the budget is settled and committed");
		fixture.Seeks.ShouldBe(0);
		fixture.Exceeded.ShouldBe(0);
	}

	[Fact]
	public async Task Give_every_record_a_fresh_budget()
	{
		// The first handler finishes quickly; the clock then moves past one budget while the SECOND handler runs. A
		// budget carried over from the first record would cancel the second early.
		await using var fixture = new Fixture(records: 2);
		var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var calls = 0;

		fixture.Start(async (_, token) =>
		{
			if (Interlocked.Increment(ref calls) == 1)
			{
				fixture.Clock.Advance(Budget - TimeSpan.FromSeconds(1));
				return MessageAction.Acknowledge;
			}

			secondStarted.TrySetResult();
			await release.Task.WaitAsync(fixture.Kill);
			token.IsCancellationRequested.ShouldBeFalse("the second record's budget starts when its handler starts");
			return MessageAction.Acknowledge;
		});

		await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
		fixture.Clock.Advance(TimeSpan.FromSeconds(2));
		release.TrySetResult();

		await WaitUntilAsync(() => fixture.Commits >= 2, "LIVENESS: both records are committed");
		fixture.Exceeded.ShouldBe(0);
	}

	/// <summary>
	/// Polls for the condition. With a clock, each poll also advances it by the redelivery backoff, because the backoff's
	/// timer is created after the handler returns and an advance made before then would never reach it.
	/// </summary>
	/// <remarks>
	/// The advance runs on a pool thread the test does not wait for. <see cref="FakeTimeProvider.Advance"/> runs due
	/// timers inline, so the subscriber resumes on the advancing thread and keeps it: its poll loop is synchronous, as it
	/// is on a real consumer. Advanced from the test thread, the test stalls until the subscription is stopped.
	/// </remarks>
	[Fact]
	public async Task Rearm_a_reused_budget_on_the_system_clock()
	{
		// On the system clock the budget source is reset and reused after a handler that finishes in time; on a fake
		// clock it never is, so only this arm reaches the reuse. The second handler must still be cancelled.
		await using var fixture = new Fixture(records: 2, budget: TimeSpan.FromMilliseconds(500), systemClock: true);
		var secondCancelled = false;
		var calls = 0;

		fixture.Start(async (_, token) =>
		{
			if (Interlocked.Increment(ref calls) == 1)
			{
				return MessageAction.Acknowledge;
			}

			using var either = CancellationTokenSource.CreateLinkedTokenSource(token, fixture.Kill);
			try
			{
				await Task.Delay(Timeout.InfiniteTimeSpan, either.Token);
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				Volatile.Write(ref secondCancelled, true);
				throw;
			}

			return MessageAction.Acknowledge;
		});

		await WaitUntilAsync(() => Volatile.Read(ref secondCancelled), "the reused budget is armed again for the second record");
		await WaitUntilAsync(() => fixture.Seeks > 0, "LIVENESS: the second record is sought back");
		fixture.Exceeded.ShouldBe(1);
	}

	private static async Task WaitUntilAsync(Func<bool> condition, string because, FakeTimeProvider? clock = null)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (!condition())
		{
			DateTime.UtcNow.ShouldBeLessThan(deadline, because);
			if (clock is not null)
			{
				_ = Task.Run(() => clock.Advance(TimeSpan.FromSeconds(1)));
			}

			await Task.Delay(10);
		}
	}

	private sealed class Fixture : IAsyncDisposable
	{
		private readonly IConsumer<string, byte[]> _consumer = A.Fake<IConsumer<string, byte[]>>();
		private readonly Meter _meter = new($"tests.kafka-budget.{Guid.NewGuid():N}");
		private readonly MeterListener _listener = new();
		private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
		private readonly CancellationTokenSource _kill = new();
		private readonly ManualResetEventSlim _idle = new();
		private readonly KafkaTransportSubscriber _subscriber;
		private int _seeks;
		private int _commits;
		private long _exceeded;
		private Task? _run;

		public Fixture(int records, TimeSpan? budget = null, bool systemClock = false)
		{
			var next = 0;
			A.CallTo<KafkaConsumeResult?>(() => _consumer.Consume(A<TimeSpan>._))
				.ReturnsLazily((TimeSpan timeout) =>
				{
					if (next < records)
					{
						return Record(10 + next++);
					}

					// The real client blocks for its poll timeout when nothing is fetched. Returning at once spins the
					// loop, and every spin is a call the fake records.
					_ = _idle.Wait(timeout);
					return null;
				});
			A.CallTo(() => _consumer.Seek(A<TopicPartitionOffset>._)).Invokes(() => Interlocked.Increment(ref _seeks));
			A.CallTo(() => _consumer.Commit(A<IEnumerable<TopicPartitionOffset>>._)).Invokes(() => Interlocked.Increment(ref _commits));
			A.CallTo(() => _consumer.StoreOffset(A<TopicPartitionOffset>._)).Invokes(() => Interlocked.Increment(ref _commits));

			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (instrument.Meter == _meter)
				{
					listener.EnableMeasurementEvents(instrument);
				}
			};
			_listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _exceeded, value));
			_listener.Start();

			var progress = new KafkaPartitionProgress();
			progress.OnPartitionsAssigned([Partition0]);
			_subscriber = new KafkaTransportSubscriber(
				_consumer, Topic, NullLogger<KafkaTransportSubscriber>.Instance, 1024, false, progress, poison: null,
				timeProvider: systemClock ? TimeProvider.System : Clock, handlerBudget: budget ?? Budget, meter: _meter);
		}

		public FakeTimeProvider Clock { get; } = new();

		/// <summary>Cancelled at disposal, so a handler waiting for ever ends and a failing arm fails instead of hanging.</summary>
		public CancellationToken Kill => _kill.Token;

		public int Seeks => Volatile.Read(ref _seeks);

		public int Commits => Volatile.Read(ref _commits);

		public long Exceeded => Interlocked.Read(ref _exceeded);

		public void Start(Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler) =>
			_run = Task.Run(() => _subscriber.SubscribeAsync(handler, _stop.Token));

		public async ValueTask DisposeAsync()
		{
			await _stop.CancelAsync();
			await _kill.CancelAsync();
			_idle.Set();
			if (_run is not null)
			{
				await _run;
			}

			await _subscriber.DisposeAsync();
			_consumer.Dispose();
			_listener.Dispose();
			_meter.Dispose();
			_stop.Dispose();
			_kill.Dispose();
			_idle.Dispose();
		}

		private static KafkaConsumeResult Record(long offset) =>
			new()
			{
				Topic = Topic,
				Partition = new Partition(0),
				Offset = new Offset(offset),
				Message = new Message<string, byte[]> { Key = "k", Value = [1] },
			};
	}
}
