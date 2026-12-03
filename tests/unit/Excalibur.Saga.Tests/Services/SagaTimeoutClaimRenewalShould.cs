// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Services;
using Excalibur.Saga.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Tests.Shared.Infrastructure;

namespace Excalibur.Saga.Tests.Services;

/// <summary>
/// A claimed batch is delivered one timeout at a time, so the lease taken for the batch must not be what
/// bounds the last timeout in it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect these arms bind.</b> The delivery service claimed up to a batch of timeouts under one lease
/// and delivered them sequentially without renewing it. When the earlier deliveries in the batch took longer
/// than the lease, a second processor re-claimed the later ones and both processors delivered them: the
/// duplicate window was the whole batch's delivery time, not a stall.
/// </para>
/// <para>
/// <b>What is real here.</b> The in-memory timeout store, the delivery service and the clock they share are
/// resolved from a container built by the production registration methods. The only stand-in is the
/// dispatcher, which advances the clock past the lease while the first timeout is "handled", and plays the
/// competing processor by claiming from the same store.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Saga.Services")]
public sealed class SagaTimeoutClaimRenewalShould
{
	private static readonly TimeSpan Patience = TestTimeouts.Scale(TimeSpan.FromSeconds(15));

	// Past the 120 second lease the in-memory store takes for a claim.
	private static readonly TimeSpan BeyondTheLease = TimeSpan.FromSeconds(121);

	[Fact]
	public async Task NotLetAnotherProcessorClaimALaterTimeout_WhileEarlierOnesInTheBatchAreDelivered()
	{
		await using var fixture = Fixture.Create();
		await fixture.ScheduleAsync("first", dueMinutesAgo: 2);
		await fixture.ScheduleAsync("second", dueMinutesAgo: 1);
		fixture.Dispatcher.OnDispatch = async name =>
		{
			if (name == "first")
			{
				fixture.Clock.Advance(BeyondTheLease);
			}
			else
			{
				fixture.CompetitorClaims.AddRange(await fixture.CompetitorClaimAsync());
			}
		};

		await fixture.DeliverUntilDispatchedAsync(2);

		fixture.CompetitorClaims.ShouldBeEmpty(
			"the second timeout's lease is renewed before it is delivered, so a processor polling while it is "
			+ "being handled must not be able to claim it and deliver it a second time");
		fixture.Dispatcher.Dispatched.ShouldBe(["first", "second"]);
		(await WaitHelpers.WaitUntilAsync(() => fixture.PendingCount == 0, Patience)).ShouldBeTrue(
			"liveness: a slow batch must still deliver and retire every timeout in it");
	}

	[Fact]
	public async Task SkipATimeoutWhoseClaimWasTakenOver_BeforeItsTurnInTheBatch()
	{
		await using var fixture = Fixture.Create();
		await fixture.ScheduleAsync("first", dueMinutesAgo: 2);
		await fixture.ScheduleAsync("second", dueMinutesAgo: 1);
		fixture.Dispatcher.OnDispatch = async name =>
		{
			if (name == "first")
			{
				fixture.Clock.Advance(BeyondTheLease);
				fixture.CompetitorClaims.AddRange(await fixture.CompetitorClaimAsync());
			}
		};

		await fixture.DeliverUntilDispatchedAsync(1);
		// The in-memory store and this dispatcher complete synchronously, so a delivery of the second
		// timeout would follow the first within milliseconds; the bound only stops a correct run waiting.
		(await WaitHelpers.WaitUntilAsync(() => fixture.Dispatcher.Dispatched.Count > 1, TimeSpan.FromSeconds(2)))
			.ShouldBeFalse("the second timeout's claim was taken over, so this processor must not deliver it");
		await fixture.StopAsync();

		// The first timeout's own delivery outlasted the lease too, so the competitor re-claimed both; that
		// single slow delivery is the duplicate window that remains, and it is not what this arm is about.
		fixture.CompetitorClaims.Select(c => c.Timeout.TimeoutId).ShouldContain(
			"second", "fixture premise: the competitor took over the second timeout once its lease had lapsed");
		fixture.Dispatcher.Dispatched.ShouldBe(
			["first"],
			"the competitor now owns the second timeout; delivering it here as well is the duplicate");
		fixture.PendingCount.ShouldBe(2, "the competitor's claims, not this processor, own both rows now");
	}

	private sealed class Fixture(ServiceProvider provider) : IAsyncDisposable
	{
		private bool _started;

		public FakeTimeProvider Clock { get; } = provider.GetRequiredService<FakeTimeProvider>();

		public RecordingDispatcher Dispatcher { get; } = provider.GetRequiredService<RecordingDispatcher>();

		public List<ClaimedSagaTimeout> CompetitorClaims { get; } = [];

		public int PendingCount => ((InMemorySagaTimeoutStore)Store).GetPendingCount();

		private ISagaTimeoutStore Store => provider.GetRequiredService<ISagaTimeoutStore>();

		private SagaTimeoutDeliveryService Delivery =>
			provider.GetServices<IHostedService>().OfType<SagaTimeoutDeliveryService>().Single();

		public static Fixture Create()
		{
			var services = new ServiceCollection();
			services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
			var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
			services.AddSingleton(clock);
			services.AddSingleton<TimeProvider>(clock);
			services.AddSingleton<RecordingDispatcher>();
			services.AddSingleton<IDispatcher>(sp => sp.GetRequiredService<RecordingDispatcher>());
			services.AddExcaliburSaga();
			services.AddSagaTimeoutDelivery(options => options.PollInterval = TimeSpan.FromHours(1));
			var provider = services.BuildServiceProvider();
			provider.GetRequiredService<ISagaTypeRegistry>().RegisterType(typeof(Reminder));
			return new Fixture(provider);
		}

		public Task ScheduleAsync(string name, int dueMinutesAgo) =>
			Store.ScheduleTimeoutAsync(
				new SagaTimeout(
					TimeoutId: name,
					SagaId: Guid.NewGuid().ToString(),
					SagaType: "ReminderSaga",
					TimeoutType: typeof(Reminder).AssemblyQualifiedName!,
					TimeoutData: JsonSerializer.SerializeToUtf8Bytes(new Reminder { Name = name }),
					DueAt: Clock.GetUtcNow().AddMinutes(-dueMinutesAgo),
					ScheduledAt: Clock.GetUtcNow().AddMinutes(-10)),
				CancellationToken.None);

		// A second processor polling the same store at the current store time.
		public Task<IReadOnlyList<ClaimedSagaTimeout>> CompetitorClaimAsync() =>
			Store.ClaimDueTimeoutsAsync(Clock.GetUtcNow(), 10, CancellationToken.None);

		public async Task DeliverUntilDispatchedAsync(int count)
		{
			Dispatcher.Expect(count);
			_started = true;
			await Delivery.StartAsync(CancellationToken.None);
			await WaitHelpers.AwaitSignalAsync(Dispatcher.Reached.Task, Patience);
		}

		public async Task StopAsync()
		{
			if (!_started)
			{
				return;
			}

			_started = false;
			await Delivery.StopAsync(CancellationToken.None);
			if (Delivery.ExecuteTask is { } pump)
			{
				try
				{
					await pump;
				}
				catch (OperationCanceledException)
				{
				}
			}
		}

		public async ValueTask DisposeAsync()
		{
			await StopAsync();
			await provider.DisposeAsync();
		}
	}

	private sealed class RecordingDispatcher(IServiceProvider services) : IDispatcher
	{
		private int _expected = int.MaxValue;

		public IServiceProvider? ServiceProvider => services;

		public Func<string, Task> OnDispatch { get; set; } = _ => Task.CompletedTask;

		public List<string> Dispatched { get; } = [];

		public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public void Expect(int count) => _expected = count;

		public async ValueTask<IMessageResult> DispatchAsync<TMessage>(
			TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchMessage
		{
			var name = ((Reminder)(object)message).Name;
			await OnDispatch(name);
			Dispatched.Add(name);
			if (Dispatched.Count >= _expected)
			{
				_ = Reached.TrySetResult();
			}

			return MessageResult.Success();
		}

		public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(
			TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchAction<TResponse> =>
			throw new NotSupportedException();
	}

	private sealed class Reminder : IDispatchMessage
	{
		public string Name { get; init; } = string.Empty;
	}
}
