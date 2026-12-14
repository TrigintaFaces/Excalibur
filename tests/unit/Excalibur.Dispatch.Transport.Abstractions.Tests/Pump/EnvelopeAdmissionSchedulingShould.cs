// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Microsoft.Extensions.DependencyInjection;

using Fixture = Excalibur.Dispatch.Transport.Abstractions.Tests.Pump.EnvelopeAdmissionFixture;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>Exercises preparation, dispatch and settlement through the actual bounded receive loop.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Concurrency")]
public sealed class EnvelopeAdmissionSchedulingShould
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task KeepAdmissionOrderWhenTheFirstDeliveryHasNotReachedItsPermit(bool refuseNext)
	{
		using var schedule = new Schedule { HoldFirstScope = true };
		var first = schedule.Add("first");
		var next = schedule.Add("next");
		if (refuseNext)
		{
			next.Message.MessageType = "unknown-scheduling-message";
		}
		await using var host = await StartAsync(schedule);
		try
		{
			await host.EnqueueAsync(first.Message);
			await schedule.FirstScopeEntered.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			await (refuseNext ? next.Received.Task : next.Restoring.Task).WaitAsync(Deadline);

			// The first scope is deliberately still inside consumer DI initialization, before restoration
			// or permit acquisition. A later ready delivery must not claim the free permit and overtake it.
			await Should.ThrowAsync<TimeoutException>(() => next.Settling.Task.WaitAsync(TimeSpan.FromMilliseconds(250)));
			next.Handling.Task.IsCompleted.ShouldBeFalse();
			schedule.FirstScopeRelease.Set();
			var results = new[] { await host.ReadSettlementAsync(), await host.ReadSettlementAsync() };
			await host.DrainAsync(2);
			results.Select(static result => result.DeliveryId).ToArray().ShouldBe([first.Message.DeliveryId, next.Message.DeliveryId]);
			results[0].Kind.ShouldBe("ack");
			results[1].Kind.ShouldBe(refuseNext ? "dead-letter" : "ack");
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task KeepThePreparingHeadAheadOfASurvivorAfterALostSuccessorRetires()
	{
		using var schedule = new Schedule { HoldFirstScope = true };
		using var lost = new CancellationTokenSource();
		var first = schedule.Add("first");
		var abandoned = schedule.Add("abandoned", holdRestoration: true);
		var survivor = schedule.Add("survivor");
		TransportDeliveryLease.Attach(abandoned.Message, lost.Token);
		await using var host = await StartAsync(schedule);
		try
		{
			await host.EnqueueAsync(first.Message);
			await schedule.FirstScopeEntered.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(abandoned.Message);
			await abandoned.Restoring.Task.WaitAsync(Deadline);
			await lost.CancelAsync();
			await host.EnqueueAsync(survivor.Message);
			// This positive observation proves prompt buffer retirement of the lost successor.
			await survivor.Restoring.Task.WaitAsync(Deadline);
			await Should.ThrowAsync<TimeoutException>(() => survivor.Settling.Task.WaitAsync(TimeSpan.FromMilliseconds(250)));
			survivor.Handling.Task.IsCompleted.ShouldBeFalse();
			schedule.FirstScopeRelease.Set();
			var results = await ExpectSettlementsAsync(host, 2);
			await host.DrainAsync(2);
			results.Select(static result => result.DeliveryId).ToArray().ShouldBe([first.Message.DeliveryId, survivor.Message.DeliveryId]);
			abandoned.Handling.Task.IsCompleted.ShouldBeFalse();
			abandoned.Settling.Task.IsCompleted.ShouldBeFalse();
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task AllowAnUnrelatedReadyDeliveryPastPreparationWhenConcurrencyExceedsOne()
	{
		using var schedule = new Schedule { HoldFirstScope = true };
		var first = schedule.Add("first");
		var next = schedule.Add("next");
		await using var host = await StartAsync(schedule, concurrency: 2);
		try
		{
			await host.EnqueueAsync(first.Message);
			await schedule.FirstScopeEntered.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			(await host.ReadSettlementAsync()).DeliveryId.ShouldBe(next.Message.DeliveryId);
			first.Handling.Task.IsCompleted.ShouldBeFalse();
			schedule.FirstScopeRelease.Set();
			(await host.ReadSettlementAsync()).DeliveryId.ShouldBe(first.Message.DeliveryId);
			await host.DrainAsync(2);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task RestoreAnUnrelatedDeliveryWhileTheOnlyHandlerPermitIsOccupied()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdHandler: true);
		var next = schedule.Add("next");
		await using var host = await StartAsync(schedule);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Handling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			await next.Restoring.Task.WaitAsync(Deadline);

			host.Observations.Deserializations.ShouldBe(1);
			next.Handling.Task.IsCompleted.ShouldBeFalse();
			first.ReleaseHandler();
			await ExpectSettlementsAsync(host, 2);
			await host.DrainAsync(2);
			host.Observations.Deserializations.ShouldBe(2);
			schedule.MostHandlers.ShouldBe(1);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task KeepTheOrderingKeyThroughPreparationAndSettlement()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdSettlement: true);
		var next = schedule.Add("next");
		var sentinel = schedule.Add("sentinel");
		first.Message.MessageGroupId = next.Message.MessageGroupId = "ordered";
		await using var host = await StartAsync(schedule, concurrency: 2);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Settling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			await host.EnqueueAsync(sentinel.Message);
			var otherKey = await host.ReadSettlementAsync();
			otherKey.DeliveryId.ShouldBe(sentinel.Message.DeliveryId);
			// The receive loop admitted the earlier queued delivery before the later sentinel.
			next.Restoring.Task.IsCompleted.ShouldBeFalse();
			next.Handling.Task.IsCompleted.ShouldBeFalse();
			first.ReleaseSettlement();
			await ExpectSettlementsAsync(host, 2);
			await host.DrainAsync(3);
			next.Restoring.Task.IsCompletedSuccessfully.ShouldBeTrue();
			next.Handling.Task.IsCompletedSuccessfully.ShouldBeTrue();
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task DrainTheQueuedOrderingKeyTailBeforeCompletingShutdown()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdHandler: true);
		var tail = schedule.Add("tail", holdSettlement: true);
		var sentinel = schedule.Add("sentinel");
		first.Message.MessageGroupId = tail.Message.MessageGroupId = "ordered";
		await using var host = await StartAsync(schedule, concurrency: 2);
		using var deadline = new CancellationTokenSource(Deadline);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Handling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(tail.Message);
			await host.EnqueueAsync(sentinel.Message);
			(await host.ReadSettlementAsync()).DeliveryId.ShouldBe(sentinel.Message.DeliveryId);

			var stopping = host.StopAsync(deadline.Token);
			await first.CancellationObserved.Task.WaitAsync(Deadline);
			first.ReleaseHandler();
			await tail.Settling.Task.WaitAsync(Deadline);
			// Give a faulty one-shot Task.WhenAll snapshot time to complete after its old head.
			// The tail is positively inside receiver settlement and cannot finish until released.
			await Should.ThrowAsync<TimeoutException>(() => host.Execution.WaitAsync(TimeSpan.FromMilliseconds(250)));
			stopping.IsCompleted.ShouldBeFalse();
			tail.ReleaseSettlement();
			await stopping;
			await host.DrainAsync(3);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task KeepEarlyRefusalSettlementWithinTheConfiguredConcurrency()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdSettlement: true);
		var next = schedule.Add("next");
		first.Message.MessageType = next.Message.MessageType = "unknown-scheduling-message";
		await using var host = await StartAsync(schedule);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Settling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			await next.Received.Task.WaitAsync(Deadline);
			await Should.ThrowAsync<TimeoutException>(() => next.Settling.Task.WaitAsync(TimeSpan.FromMilliseconds(250)));
			first.ReleaseSettlement();
			await ExpectSettlementsAsync(host, 2, "dead-letter");
			await host.DrainAsync(2);
			schedule.MostSettlements.ShouldBe(1);
			schedule.RestoreCalls.ShouldBe(0);
			host.Observations.Deserializations.ShouldBe(0);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task KeepFallbackProtectionWithinTheHandlerConcurrency()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdRestoration: true);
		var next = schedule.Add("next");
		await using var host = await StartAsync(schedule, wrapPayloadRestoration: false);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Restoring.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			await schedule.SecondScope.Task.WaitAsync(Deadline);
			await Should.ThrowAsync<TimeoutException>(() => next.Restoring.Task.WaitAsync(TimeSpan.FromMilliseconds(250)));
			first.ReleaseRestoration();
			await ExpectSettlementsAsync(host, 2);
			await host.DrainAsync(2);
			schedule.MostRestorers.ShouldBe(1);
			host.Observations.Deserializations.ShouldBe(2);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task CancelALostPermitWaiterWithoutReleasingAnotherDeliveryPermit()
	{
		using var schedule = new Schedule();
		using var lost = new CancellationTokenSource();
		var first = schedule.Add("first", holdHandler: true);
		var abandoned = schedule.Add("abandoned");
		var survivor = schedule.Add("survivor");
		TransportDeliveryLease.Attach(abandoned.Message, lost.Token);
		await using var host = await StartAsync(schedule);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Handling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(abandoned.Message);
			await abandoned.Restoring.Task.WaitAsync(Deadline);
			await lost.CancelAsync();
			await host.EnqueueAsync(survivor.Message);
			await survivor.Restoring.Task.WaitAsync(Deadline);
			survivor.Handling.Task.IsCompleted.ShouldBeFalse();
			host.Observations.Deserializations.ShouldBe(1);
			first.ReleaseHandler();
			var settlements = await ExpectSettlementsAsync(host, 2);
			await host.DrainAsync(2);
			settlements.ShouldNotContain(item => item.DeliveryId == abandoned.Message.DeliveryId);
			abandoned.Handling.Task.IsCompleted.ShouldBeFalse();
			schedule.MostHandlers.ShouldBe(1);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task RequeueAStoppedPermitWaiterOnlyAfterTheActivePermitIsReleased()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdHandler: true);
		var next = schedule.Add("next");
		await using var host = await StartAsync(schedule);
		using var deadline = new CancellationTokenSource(Deadline);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Handling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(next.Message);
			await next.Restoring.Task.WaitAsync(Deadline);
			var stopping = host.StopAsync(deadline.Token);
			await first.CancellationObserved.Task.WaitAsync(Deadline);
			await Should.ThrowAsync<TimeoutException>(() => next.Settling.Task.WaitAsync(TimeSpan.FromMilliseconds(250)));
			first.ReleaseHandler();
			var results = new[] { await host.ReadSettlementAsync(), await host.ReadSettlementAsync() };
			await stopping;
			await host.DrainAsync(2);
			results.Single(item => item.DeliveryId == next.Message.DeliveryId).Kind.ShouldBe("requeue");
			next.Handling.Task.IsCompleted.ShouldBeFalse();
			schedule.MostSettlements.ShouldBe(1);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Fact]
	public async Task RetainAnAlreadyClassifiedRestorationFailureWhenShutdownCancelsItsSettlementWait()
	{
		using var schedule = new Schedule();
		var first = schedule.Add("first", holdHandler: true);
		var failed = schedule.Add("failed");
		failed.FailRestoration = true;
		await using var host = await StartAsync(schedule);
		using var deadline = new CancellationTokenSource(Deadline);
		try
		{
			await host.EnqueueAsync(first.Message);
			await first.Handling.Task.WaitAsync(Deadline);
			await host.EnqueueAsync(failed.Message);
			await schedule.SecondScopeDisposed.Task.WaitAsync(Deadline);
			failed.Message.ProviderData.ShouldContainKey(TransportPayloadProtection.RestoreFailedProviderData);
			var stopping = host.StopAsync(deadline.Token);
			await first.CancellationObserved.Task.WaitAsync(Deadline);
			first.ReleaseHandler();
			var results = new[] { await host.ReadSettlementAsync(), await host.ReadSettlementAsync() };
			await stopping;
			await host.DrainAsync(2);
			var rejected = results.Single(item => item.DeliveryId == failed.Message.DeliveryId);
			rejected.Kind.ShouldBe("dead-letter");
			rejected.Reason.ShouldNotBeNull().ShouldContain("scheduled restoration failure");
			host.Observations.Deserializations.ShouldBe(1);
		}
		finally
		{
			schedule.ReleaseAll();
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ExcludeDispatchQueueTimeButChargePreparationAgainstTheResumedBudget(bool awaitAdmission)
	{
		using var permits = new SemaphoreSlim(awaitAdmission ? 1 : 0, 1);
		var admission = NewSignal();
		using var session = new TransportProcessingSession(permits, TimeSpan.FromSeconds(3), CancellationToken.None,
			CancellationToken.None, awaitAdmission ? admission.Task : null);
		await Task.Delay(TimeSpan.FromSeconds(2)); // delay-ok: spend preparation time inside the real three-second Stopwatch/CTS budget; resumed cancellation below must retain that charge.
		var entry = session.EnterDispatchAsync().AsTask();
		await Task.Delay(TimeSpan.FromMilliseconds(3500)); // delay-ok: hold the admission/permit queue beyond the original real budget; the pending entry must survive until explicit release.
		entry.IsCompleted.ShouldBeFalse("admission and permit waiting must not consume the processing budget");
		if (awaitAdmission)
		{
			permits.CurrentCount.ShouldBe(1, "an admission waiter must not take the permit ahead of its predecessor");
			admission.SetResult();
		}
		else
		{
			_ = permits.Release();
		}
		var token = await entry.WaitAsync(Deadline);
		token.IsCancellationRequested.ShouldBeFalse("a fresh phase token must survive the retired preparation timer");
		var cancelled = NewSignal();
		using var registration = token.Register(() => cancelled.TrySetResult());
		// Preparation used at least two of the three seconds: resetting a full three-second
		// timeout at dispatch would fail this bound, while the remaining budget is about one second.
		await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
		session.IsCancellationRequested.ShouldBeTrue();
	}

	[Fact]
	public async Task KeepTheOriginalBudgetWhenTheDispatchPermitIsImmediatelyAvailable()
	{
		using var permits = new SemaphoreSlim(1, 1);
		using var session = new TransportProcessingSession(permits, TimeSpan.FromSeconds(3), CancellationToken.None, CancellationToken.None);
		var preparationToken = session.Token;
		await Task.Delay(TimeSpan.FromSeconds(2)); // delay-ok: consume the real preparation budget before immediate dispatch; the original token and remaining cancellation bound are asserted below.
		var token = await session.EnterDispatchAsync();
		token.ShouldBe(preparationToken, "immediate acquisition retains the existing token and timer");
		permits.CurrentCount.ShouldBe(0);
		var cancelled = NewSignal();
		using var registration = token.Register(() => cancelled.TrySetResult());
		// The preparation phase already spent two seconds. Renewing a full three-second
		// timeout here would violate this bound even though no permit queue was involved.
		await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
		session.IsCancellationRequested.ShouldBeTrue();
	}

	[Fact]
	public async Task RefuseAnExpiredPreparationWithoutTakingOrLosingAPermit()
	{
		using var permits = new SemaphoreSlim(1, 1);
		var session = new TransportProcessingSession(permits, TimeSpan.FromMilliseconds(50), CancellationToken.None, CancellationToken.None);
		try
		{
			var cancelled = NewSignal();
			using var registration = session.Token.Register(() => cancelled.TrySetResult());
			await cancelled.Task.WaitAsync(Deadline);
			await Should.ThrowAsync<OperationCanceledException>(async () => { _ = await session.EnterDispatchAsync(); });
			permits.CurrentCount.ShouldBe(1);
			await session.EnsureSettlementPermitAsync();
			permits.CurrentCount.ShouldBe(0, "timeout classification still owns the settlement permit");
		}
		finally
		{
			session.Dispose();
		}
		permits.CurrentCount.ShouldBe(1);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReleaseNothingWhenStopOrLostCancelsAnUnacquiredPermit(bool deliveryLost)
	{
		using var permits = new SemaphoreSlim(0, 1);
		using var cancellation = new CancellationTokenSource();
		var session = new TransportProcessingSession(permits, TimeSpan.FromMinutes(1),
			deliveryLost ? CancellationToken.None : cancellation.Token,
			deliveryLost ? cancellation.Token : CancellationToken.None);
		try
		{
			var entry = session.EnterDispatchAsync().AsTask();
			entry.IsCompleted.ShouldBeFalse();
			await cancellation.CancelAsync();
			await Should.ThrowAsync<OperationCanceledException>(() => entry);
			permits.CurrentCount.ShouldBe(0);
		}
		finally
		{
			session.Dispose();
		}
		permits.CurrentCount.ShouldBe(0, "the unavailable permit belongs to another delivery");
		_ = permits.Release();
		permits.CurrentCount.ShouldBe(1);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReleaseAnAcquiredPermitExactlyOnceAfterStopOrLost(bool deliveryLost)
	{
		using var permits = new SemaphoreSlim(1, 1);
		using var cancellation = new CancellationTokenSource();
		var session = new TransportProcessingSession(permits, TimeSpan.FromMinutes(1),
			deliveryLost ? CancellationToken.None : cancellation.Token,
			deliveryLost ? cancellation.Token : CancellationToken.None);
		try
		{
			var token = await session.EnterDispatchAsync();
			permits.CurrentCount.ShouldBe(0);
			await cancellation.CancelAsync();
			token.IsCancellationRequested.ShouldBeTrue();
			await session.EnsureSettlementPermitAsync().AsTask().WaitAsync(Deadline);
			permits.CurrentCount.ShouldBe(0, "settlement reuses the acquired permit");
		}
		finally
		{
			session.Dispose();
		}
		permits.CurrentCount.ShouldBe(1);
	}

	[Fact]
	public async Task WaitForSettlementCapacityEvenAfterTheProcessingTokenWasCancelled()
	{
		using var permits = new SemaphoreSlim(0, 1);
		using var stopping = new CancellationTokenSource();
		var session = new TransportProcessingSession(permits, TimeSpan.FromMinutes(1), stopping.Token, CancellationToken.None);
		try
		{
			await stopping.CancelAsync();
			var settling = session.EnsureSettlementPermitAsync().AsTask();
			settling.IsCompleted.ShouldBeFalse();
			_ = permits.Release();
			await settling.WaitAsync(Deadline);
			permits.CurrentCount.ShouldBe(0);
		}
		finally
		{
			session.Dispose();
		}
		permits.CurrentCount.ShouldBe(1);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RetireALostSettlementWaiterButKeepAKnownOutcomeThroughShutdown(bool deliveryLost)
	{
		using var permits = new SemaphoreSlim(1, 1);
		using var cancellation = new CancellationTokenSource();
		var admission = NewSignal();
		var session = new TransportProcessingSession(permits, TimeSpan.FromMinutes(1),
			deliveryLost ? CancellationToken.None : cancellation.Token,
			deliveryLost ? cancellation.Token : CancellationToken.None, admission.Task);
		var settling = session.EnsureSettlementPermitAsync().AsTask();
		try
		{
			settling.IsCompleted.ShouldBeFalse("the known outcome is now positively waiting behind an earlier admission");
			await cancellation.CancelAsync();
			if (deliveryLost)
			{
				await Should.ThrowAsync<OperationCanceledException>(() => settling.WaitAsync(TimeSpan.FromSeconds(1)));
				permits.CurrentCount.ShouldBe(1, "a lost delivery acquires no settlement ownership");
			}
			else
			{
				settling.IsCompleted.ShouldBeFalse("shutdown cannot replace an already classified outcome");
				admission.SetResult();
				await settling.WaitAsync(Deadline);
				permits.CurrentCount.ShouldBe(0);
			}
		}
		finally
		{
			_ = admission.TrySetResult();
			try
			{
				await settling.WaitAsync(Deadline);
			}
			catch (OperationCanceledException) when (deliveryLost)
			{
			}
			session.Dispose();
		}
		permits.CurrentCount.ShouldBe(1);
	}

	private static Task<Fixture> StartAsync(Schedule schedule, int concurrency = 1, bool wrapPayloadRestoration = true) =>
		Fixture.StartAsync(
			configure: (services, observations) =>
			{
				_ = services.AddSingleton<ITransportPayloadProtector>(new ScheduledProtector(schedule));
				_ = services.AddScoped<IDispatcher>(provider =>
				{
					var scope = Interlocked.Increment(ref schedule.Scopes);
					if (scope == 1 && schedule.HoldFirstScope)
					{
						_ = schedule.FirstScopeEntered.TrySetResult();
						if (!schedule.FirstScopeRelease.Wait(Deadline))
						{
							throw new TimeoutException("The controlled first scope was not released.");
						}
					}
					if (scope == 2)
					{
						_ = schedule.SecondScope.TrySetResult();
					}
					return new ScheduledDispatcher(provider, schedule, scope);
				});
			},
			decorateInner: inner => new ScheduledReceiver(inner, schedule),
			configureOptions: options => options.MaxConcurrentMessages = concurrency,
			wrapPayloadRestoration: wrapPayloadRestoration);

	private static async Task<List<Fixture.Settlement>> ExpectSettlementsAsync(Fixture host, int count, string kind = "ack")
	{
		var results = new List<Fixture.Settlement>();
		for (var index = 0; index < count; index++)
		{
			var result = await host.ReadSettlementAsync();
			result.Kind.ShouldBe(kind, result.Reason);
			results.Add(result);
		}
		return results;
	}

	private sealed class Schedule : IDisposable
	{
		internal readonly Dictionary<string, Delivery> ByName = new(StringComparer.Ordinal);
		internal readonly Dictionary<string, Delivery> ById = new(StringComparer.Ordinal);
		internal readonly ConcurrentBag<CancellationTokenRegistration> Registrations = [];
		internal readonly TaskCompletionSource FirstScopeEntered = NewSignal();
		internal readonly ManualResetEventSlim FirstScopeRelease = new(false);
		internal readonly TaskCompletionSource SecondScope = NewSignal();
		internal readonly TaskCompletionSource SecondScopeDisposed = NewSignal();
		internal bool HoldFirstScope { get; init; }
		internal int Scopes;
		internal int RestoreCalls;
		internal int Restorers;
		internal int MostRestorers;
		internal int Handlers;
		internal int MostHandlers;
		internal int Settlements;
		internal int MostSettlements;

		internal Delivery Add(string name, bool holdHandler = false, bool holdRestoration = false, bool holdSettlement = false)
		{
			var delivery = new Delivery(Fixture.Message(new Fixture.AcceptedEvent(name)));
			((Dictionary<string, object>)delivery.Message.Properties)[TransportPayloadProtection.MarkerItem] = name;
			ByName.Add(name, delivery);
			ById.Add(delivery.Message.DeliveryId, delivery);
			if (!holdHandler)
			{
				delivery.ReleaseHandler();
			}
			if (!holdRestoration)
			{
				delivery.ReleaseRestoration();
			}
			if (!holdSettlement)
			{
				delivery.ReleaseSettlement();
			}
			return delivery;
		}

		internal void ObserveCancellation(Delivery delivery, CancellationToken token) =>
			Registrations.Add(token.Register(static state => ((Delivery)state!).CancellationObserved.TrySetResult(), delivery));

		internal void ReleaseAll()
		{
			FirstScopeRelease.Set();
			foreach (var delivery in ByName.Values)
			{
				delivery.ReleaseHandler();
				delivery.ReleaseRestoration();
				delivery.ReleaseSettlement();
			}
		}

		public void Dispose()
		{
			ReleaseAll();
			foreach (var registration in Registrations)
			{
				registration.Dispose();
			}
			FirstScopeRelease.Dispose();
		}
	}

	private sealed class Delivery(TransportReceivedMessage message)
	{
		internal TransportReceivedMessage Message { get; } = message;
		internal TaskCompletionSource Received { get; } = NewSignal();
		internal TaskCompletionSource Restoring { get; } = NewSignal();
		internal TaskCompletionSource Handling { get; } = NewSignal();
		internal TaskCompletionSource Settling { get; } = NewSignal();
		internal TaskCompletionSource CancellationObserved { get; } = NewSignal();
		internal TaskCompletionSource RestorationRelease { get; } = NewSignal();
		internal TaskCompletionSource HandlerRelease { get; } = NewSignal();
		internal TaskCompletionSource SettlementRelease { get; } = NewSignal();
		internal bool FailRestoration { get; set; }
		internal void ReleaseRestoration() => RestorationRelease.TrySetResult();
		internal void ReleaseHandler() => HandlerRelease.TrySetResult();
		internal void ReleaseSettlement() => SettlementRelease.TrySetResult();
	}

	private sealed class ScheduledProtector(Schedule schedule) : ITransportPayloadProtector
	{
		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			throw new NotSupportedException();
		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public async ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
		{
			var delivery = schedule.ByName[marker];
			schedule.ObserveCancellation(delivery, cancellationToken);
			_ = Interlocked.Increment(ref schedule.RestoreCalls);
			Raise(ref schedule.MostRestorers, Interlocked.Increment(ref schedule.Restorers));
			try
			{
				_ = delivery.Restoring.TrySetResult();
				await delivery.RestorationRelease.Task.WaitAsync(cancellationToken);
				if (delivery.FailRestoration)
				{
					throw new InvalidOperationException("scheduled restoration failure");
				}
				return payload;
			}
			finally
			{
				_ = Interlocked.Decrement(ref schedule.Restorers);
			}
		}
	}

	private sealed class ScheduledDispatcher(IServiceProvider services, Schedule schedule, int scope) : IDispatcher, IAsyncDisposable
	{
		public IServiceProvider ServiceProvider => services;
		public ValueTask DisposeAsync()
		{
			if (scope == 2)
			{
				_ = schedule.SecondScopeDisposed.TrySetResult();
			}
			return ValueTask.CompletedTask;
		}
		public async ValueTask<IMessageResult> DispatchAsync<TMessage>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchMessage
		{
			context.RequestServices.ShouldBeSameAs(services);
			var delivery = schedule.ByName[((Fixture.AcceptedEvent)(object)message).Value];
			schedule.ObserveCancellation(delivery, cancellationToken);
			Raise(ref schedule.MostHandlers, Interlocked.Increment(ref schedule.Handlers));
			try
			{
				_ = delivery.Handling.TrySetResult();
				// Deliberately retain ownership during cancellation until the test releases this callback.
				await delivery.HandlerRelease.Task;
				return MessageResult.Success();
			}
			finally
			{
				_ = Interlocked.Decrement(ref schedule.Handlers);
			}
		}

		public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchAction<TResponse> => throw new NotSupportedException();
	}

	private sealed class ScheduledReceiver(ITransportReceiver inner, Schedule schedule) : DelegatingTransportReceiver(inner)
	{
		public override async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			var messages = await base.ReceiveAsync(maxMessages, cancellationToken);
			foreach (var message in messages)
			{
				_ = schedule.ById[message.DeliveryId].Received.TrySetResult();
			}
			return messages;
		}

		public override async Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
		{
			await EnterSettlementAsync(message);
			try
			{
				await base.AcknowledgeAsync(message, cancellationToken);
			}
			finally
			{
				_ = Interlocked.Decrement(ref schedule.Settlements);
			}
		}

		public override async Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
		{
			await EnterSettlementAsync(message);
			try
			{
				await base.RejectAsync(message, reason, requeue, cancellationToken);
			}
			finally
			{
				_ = Interlocked.Decrement(ref schedule.Settlements);
			}
		}

		private async Task EnterSettlementAsync(TransportReceivedMessage message)
		{
			Raise(ref schedule.MostSettlements, Interlocked.Increment(ref schedule.Settlements));
			var delivery = schedule.ById[message.DeliveryId];
			_ = delivery.Settling.TrySetResult();
			await delivery.SettlementRelease.Task;
		}
	}

	private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

	private static void Raise(ref int target, int value)
	{
		var observed = Volatile.Read(ref target);
		while (value > observed)
		{
			var previous = Interlocked.CompareExchange(ref target, value, observed);
			if (previous == observed)
			{
				return;
			}
			observed = previous;
		}
	}
}
