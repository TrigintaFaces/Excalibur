// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.Services;
using Excalibur.Saga.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.Infrastructure;

namespace Excalibur.Saga.Tests.Orchestration;

/// <summary>
/// An event a saga DECLINED, or a continuation whose saga does not exist, is reported as an unsuccessful
/// dispatch, so the delivery is not acknowledged and the timeout is not retired.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect these arms bind.</b> A saga that declines an event under its own guard records nothing,
/// on the stated ground that the event "stays deliverable and will be offered again". Nothing offered it
/// again: the coordinator returned normally, the saga middleware returned the handler's successful
/// result, the transport acknowledged the message and the timeout delivery service deleted the timeout
/// row. A timeout that arrived before its guard held was gone, and the saga waited forever.
/// </para>
/// <para>
/// <b>What is real here.</b> The saga store, the timeout store, the coordinator, the saga middleware and
/// the timeout delivery service are all resolved from a container built by the production registration
/// methods. The only stand-in is the dispatcher, which runs that same registered saga middleware over a
/// handler that succeeds — the smallest pipeline in which the middleware's result is the dispatch result.
/// </para>
/// <para>
/// <b>Non-vacuity.</b> Each safety arm has a liveness partner over the same fixture with the guard
/// satisfied. Without them, a middleware that failed every saga event, or a delivery service that never
/// retired anything, would satisfy the safety arms.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Saga.Orchestration")]
public sealed class DeclinedSagaEventIsNotAcknowledgedShould
{
	private static readonly TimeSpan Patience = TestTimeouts.Scale(TimeSpan.FromSeconds(15));

	static DeclinedSagaEventIsNotAcknowledgedShould() =>
		SagaRegistry.Register<GuardedSaga, GuardedSagaState>(info =>
		{
			_ = info.StartsWith<CaseOpened>();
			_ = info.Handles<ApprovalReminder>();
		});

	[Fact]
	public async Task ReportADeclinedEventAsUnsuccessful_AndLeaveItDeliverable()
	{
		await using var fixture = await Fixture.StartedAsync(guardHolds: false);
		var reminder = new ApprovalReminder { SagaId = fixture.SagaId.ToString() };

		var declined = await fixture.DispatchAsync(reminder, "msg-2");

		declined.Succeeded.ShouldBeFalse(
			"the saga declined the event, so nothing acted on it. Reporting success here is what lets a "
			+ "transport acknowledge, and a timeout row be deleted, for an event nobody handled.");
		fixture.Guard.Acted.ShouldBe(0);

		// The redelivery the unsuccessful result buys must still be able to act.
		fixture.Guard.Holds = true;
		var redelivered = await fixture.DispatchAsync(reminder, "msg-2");

		redelivered.Succeeded.ShouldBeTrue();
		fixture.Guard.Acted.ShouldBe(
			1,
			"a declined event must stay deliverable: the same message offered again once the guard holds "
			+ "has to reach the handler, or declining would have consumed it after all");
	}

	[Fact]
	public async Task ReturnTheHandlersOwnResult_WhenTheSagaActed()
	{
		await using var fixture = await Fixture.StartedAsync(guardHolds: true);

		var result = await fixture.DispatchAsync(new ApprovalReminder { SagaId = fixture.SagaId.ToString() }, "msg-2");

		result.ShouldBeSameAs(
			fixture.HandlerResult,
			"an event the saga acted on is a successful dispatch and its result is passed through untouched. "
			+ "Without this arm, a middleware that failed every saga event would satisfy the declined arm.");
		fixture.Guard.Acted.ShouldBe(1);
	}

	[Fact]
	public async Task LeaveADeclinedTimeoutInTheStore()
	{
		await using var fixture = await Fixture.StartedAsync(guardHolds: false);
		await fixture.ScheduleDueReminderAsync();

		await fixture.RunDeliveryUntilDispatchedAsync();

		fixture.Timeouts.GetPendingCount().ShouldBe(
			1,
			"the saga declined the timeout, so it was not delivered. Retiring the row here deletes the "
			+ "only thing that would ever wake the saga.");
		fixture.Guard.Acted.ShouldBe(0);
	}

	[Fact]
	public async Task RetireATimeoutTheSagaActedOn()
	{
		await using var fixture = await Fixture.StartedAsync(guardHolds: true);
		await fixture.ScheduleDueReminderAsync();

		await fixture.StartDeliveryAsync();

		(await WaitHelpers.WaitUntilAsync(() => fixture.Timeouts.GetPendingCount() == 0, Patience)).ShouldBeTrue(
			"a timeout the saga acted on must still be retired. Without this arm, a delivery service that "
			+ "never retired anything would satisfy the declined arm.");
		fixture.Guard.Acted.ShouldBe(1);
	}

	[Fact]
	public async Task ReportAContinuationThatArrivesBeforeItsStartAsUnsuccessful_AndRedeliverIt()
	{
		await using var fixture = await Fixture.CreatedAsync(guardHolds: true);
		var reminder = new ApprovalReminder { SagaId = fixture.SagaId.ToString() };

		var early = await fixture.DispatchAsync(reminder, "msg-2");

		early.Succeeded.ShouldBeFalse(
			"no saga exists yet, so nothing acted on the continuation. Reporting success here is what lets a "
			+ "transport acknowledge a continuation that raced ahead of its start event, and lose it.");
		fixture.Guard.Acted.ShouldBe(0);

		(await fixture.DispatchAsync(new CaseOpened { SagaId = fixture.SagaId.ToString() }, "msg-1"))
			.Succeeded.ShouldBeTrue("the start event creates the saga the continuation was waiting for");

		var redelivered = await fixture.DispatchAsync(reminder, "msg-2");

		redelivered.Succeeded.ShouldBeTrue();
		fixture.Guard.Acted.ShouldBe(
			1,
			"the continuation must stay deliverable: offered again once the saga exists, it has to reach the "
			+ "handler, or reporting it unsuccessful would have consumed it after all");
	}

	[Fact]
	public async Task LeaveATimeoutForAMissingSagaInTheStore()
	{
		await using var fixture = await Fixture.CreatedAsync(guardHolds: true);
		await fixture.ScheduleDueReminderAsync();

		await fixture.RunDeliveryUntilDispatchedAsync();

		fixture.Timeouts.GetPendingCount().ShouldBe(
			1,
			"no saga handled the timeout, so it was not delivered and must not be retired as though it were");
		fixture.Guard.Acted.ShouldBe(0);
	}

	private sealed class Fixture(ServiceProvider provider) : IAsyncDisposable
	{
		private bool _deliveryStarted;

		public Guid SagaId { get; } = Guid.NewGuid();

		public Guard Guard { get; } = provider.GetRequiredService<Guard>();

		public IMessageResult HandlerResult { get; } = provider.GetRequiredService<SagaMiddlewareOnlyDispatcher>().HandlerResult;

		public InMemorySagaTimeoutStore Timeouts { get; } =
			(InMemorySagaTimeoutStore)provider.GetRequiredService<ISagaTimeoutStore>();

		public static async Task<Fixture> StartedAsync(bool guardHolds)
		{
			var fixture = await CreatedAsync(guardHolds);
			(await fixture.DispatchAsync(new CaseOpened { SagaId = fixture.SagaId.ToString() }, "msg-1"))
				.Succeeded.ShouldBeTrue("fixture premise: the saga exists before the guarded event arrives");
			return fixture;
		}

		public static Task<Fixture> CreatedAsync(bool guardHolds)
		{
			var services = new ServiceCollection();
			services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
			services.AddSingleton(new Guard { Holds = guardHolds });
			services.AddSingleton<SagaMiddlewareOnlyDispatcher>();
			services.AddSingleton<IDispatcher>(sp => sp.GetRequiredService<SagaMiddlewareOnlyDispatcher>());
			services.AddExcaliburSaga();
			services.AddExcaliburOrchestration();
			services.AddInMemorySagaStore();
			services.AddSagaTimeoutDelivery(options => options.PollInterval = TimeSpan.FromMilliseconds(100));
			var provider = services.BuildServiceProvider();
			provider.GetRequiredService<ISagaTypeRegistry>().RegisterType(typeof(ApprovalReminder));

			return Task.FromResult(new Fixture(provider));
		}

		public ValueTask<IMessageResult> DispatchAsync(IDispatchMessage message, string messageId) =>
			provider.GetRequiredService<IDispatcher>().DispatchAsync(
				message, new MessageContext(message, provider) { MessageId = messageId }, CancellationToken.None);

		public Task ScheduleDueReminderAsync() =>
			Timeouts.ScheduleTimeoutAsync(
				new SagaTimeout(
					TimeoutId: Guid.NewGuid().ToString(),
					SagaId: SagaId.ToString(),
					SagaType: nameof(GuardedSaga),
					TimeoutType: typeof(ApprovalReminder).AssemblyQualifiedName!,
					TimeoutData: JsonSerializer.SerializeToUtf8Bytes(new ApprovalReminder { SagaId = SagaId.ToString() }),
					DueAt: DateTimeOffset.UtcNow.AddMinutes(-1),
					ScheduledAt: DateTimeOffset.UtcNow.AddMinutes(-5)),
				CancellationToken.None);

		// The container owns the service, so it is resolved where it is used rather than held.
		private SagaTimeoutDeliveryService Delivery =>
			provider.GetServices<IHostedService>().OfType<SagaTimeoutDeliveryService>().Single();

		public Task StartDeliveryAsync()
		{
			_deliveryStarted = true;
			return Delivery.StartAsync(CancellationToken.None);
		}

		// Starts the pump, waits until it has dispatched the reminder, then stops it and joins the pump so
		// the disposition of that delivery is settled before the caller reads the store.
		public async Task RunDeliveryUntilDispatchedAsync()
		{
			var dispatcher = provider.GetRequiredService<SagaMiddlewareOnlyDispatcher>();
			await StartDeliveryAsync();
			await WaitHelpers.AwaitSignalAsync(dispatcher.ReminderDispatched.Task, Patience);
			await StopDeliveryAsync();
		}

		public async ValueTask DisposeAsync()
		{
			await StopDeliveryAsync();
			await provider.DisposeAsync();
		}

		private async Task StopDeliveryAsync()
		{
			if (!_deliveryStarted)
			{
				return;
			}

			_deliveryStarted = false;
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
	}

	// The registered saga middleware over a handler that succeeds. Nothing else is in the pipeline, so
	// what this returns is what the middleware decided.
	private sealed class SagaMiddlewareOnlyDispatcher(IServiceProvider services) : IDispatcher
	{
		public IServiceProvider? ServiceProvider => services;

		public IMessageResult HandlerResult { get; } = MessageResult.Success();

		public TaskCompletionSource ReminderDispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public async ValueTask<IMessageResult> DispatchAsync<TMessage>(
			TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchMessage
		{
			var middleware = services.GetServices<IDispatchMiddleware>().OfType<SagaHandlingMiddleware>().Single();
			try
			{
				return await middleware.InvokeAsync(
					message, context, (_, _, _) => ValueTask.FromResult(HandlerResult), cancellationToken);
			}
			finally
			{
				if (message is ApprovalReminder)
				{
					_ = ReminderDispatched.TrySetResult();
				}
			}
		}

		public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(
			TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchAction<TResponse> =>
			throw new NotSupportedException();
	}

	private sealed class Guard
	{
		public bool Holds { get; set; }

		public int Acted { get; set; }
	}

	private sealed class GuardedSagaState : SagaState
	{
	}

	private sealed class CaseOpened : ISagaEvent
	{
		public string SagaId { get; init; } = string.Empty;

		public string? StepId => null;
	}

	private sealed class ApprovalReminder : ISagaEvent
	{
		public string SagaId { get; init; } = string.Empty;

		public string? StepId => null;
	}

	private sealed class GuardedSaga(
		GuardedSagaState initialState, IDispatcher dispatcher, ILogger<GuardedSaga> logger, Guard guard)
		: SagaBase<GuardedSagaState>(initialState, dispatcher, logger)
	{
		public override bool HandlesEvent(object eventMessage) => eventMessage is CaseOpened or ApprovalReminder;

		public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
		{
			if (eventMessage is CaseOpened)
			{
				return Task.FromResult(SagaEventOutcome.Handled);
			}

			if (!guard.Holds)
			{
				return Task.FromResult(SagaEventOutcome.Declined);
			}

			guard.Acted++;
			return Task.FromResult(SagaEventOutcome.Handled);
		}
	}
}
