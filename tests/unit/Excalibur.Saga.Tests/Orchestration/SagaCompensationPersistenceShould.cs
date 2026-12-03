// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Saga.Tests.Orchestration;

/// <summary>
/// An undo leaves the PERSISTED saga state only when it succeeded, and a compensation pass that ends in
/// failure is still saved before the failure propagates.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect these arms bind.</b> A compensation pass cleared the whole owed set in memory before
/// running anything, and the coordinator saved only after a handled outcome. With undos
/// [refund, release-stock] where the release fails: if the failure escaped, nothing was saved, the
/// redelivery reloaded both and the refund ran twice; if the handler caught it, the cleared set was saved
/// and the release was never attempted again.
/// </para>
/// <para>
/// <b>Why the store is the real one.</b> Every assertion reads the state back through the registered
/// saga store, which hands out an independent copy on load. Asserting on the in-memory saga object is
/// what let the previous guarantee statement hold while the persisted state said the opposite.
/// </para>
/// <para>
/// <b>Non-vacuity.</b> Restore the take-everything-up-front behaviour and the two failing-undo arms go
/// RED; drop the save on the failure path and
/// <see cref="PersistOnlyTheFailedUndo_BeforeTheFailurePropagates"/> goes RED while the caught-failure arm
/// stays green. <see cref="OweNothing_OnceEveryUndoHasSucceeded"/> is the liveness partner: without it, a
/// pass that never removed anything would satisfy both.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Saga.Orchestration")]
public sealed class SagaCompensationPersistenceShould
{
	[Fact]
	public async Task PersistOnlyTheFailedUndo_BeforeTheFailurePropagates()
	{
		await using var fixture = await Fixture.StartedAsync();
		fixture.Undos.FailReleaseStock = true;

		_ = await Should.ThrowAsync<AggregateException>(
			() => fixture.DeliverAsync(new PaymentFailed { SagaId = fixture.SagaId.ToString() }, "msg-2"));

		(await fixture.LoadAsync()).PendingCompensations.ShouldBe(
			["ReserveStock"],
			"the refund succeeded and the stock release did not, so the stored state must owe exactly the "
			+ "release. Owing both re-runs the refund on redelivery; owing neither abandons the release.");

		// The transport redelivers the same message once the downstream service is back.
		fixture.Undos.FailReleaseStock = false;
		await fixture.DeliverAsync(new PaymentFailed { SagaId = fixture.SagaId.ToString() }, "msg-2");

		fixture.Undos.Ran.ShouldBe(
			["ChargeCard", "ReserveStock"],
			"the redelivery must run only the undo that had not succeeded. A second refund here is the "
			+ "duplicated compensation the persisted state exists to prevent.");
		(await fixture.LoadAsync()).PendingCompensations.ShouldBeEmpty();
	}

	[Fact]
	public async Task KeepTheFailedUndoOwed_WhenTheHandlerCatchesTheFailure()
	{
		await using var fixture = await Fixture.StartedAsync();
		fixture.Undos.FailReleaseStock = true;

		// The handler swallows the aggregate and reports the event handled.
		await fixture.DeliverAsync(new PaymentFailed { SagaId = fixture.SagaId.ToString(), Swallow = true }, "msg-2");

		(await fixture.LoadAsync()).PendingCompensations.ShouldBe(
			["ReserveStock"],
			"a handler that catches the failure must not thereby discharge the undo. Saving a cleared set "
			+ "here means the stock is never released and nothing records that it was owed.");
	}

	[Fact]
	public async Task OweNothing_OnceEveryUndoHasSucceeded()
	{
		await using var fixture = await Fixture.StartedAsync();

		(await fixture.LoadAsync()).PendingCompensations.ShouldBe(
			["ReserveStock", "ChargeCard"],
			"fixture premise: both steps committed and both undos are owed in the stored state");

		await fixture.DeliverAsync(new PaymentFailed { SagaId = fixture.SagaId.ToString() }, "msg-2");

		fixture.Undos.Ran.ShouldBe(["ChargeCard", "ReserveStock"]);
		(await fixture.LoadAsync()).PendingCompensations.ShouldBeEmpty(
			"an undo that succeeded must leave the stored state, or every later pass repeats it");
	}

	private sealed class Fixture(ServiceProvider provider, SagaCoordinator coordinator, SagaInfo info) : IAsyncDisposable
	{
		public Guid SagaId { get; } = Guid.NewGuid();

		public UndoLog Undos { get; } = provider.GetRequiredService<UndoLog>();

		public static async Task<Fixture> StartedAsync()
		{
			var services = new ServiceCollection();
			services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
			services.AddSingleton(A.Fake<IDispatcher>());
			services.AddSingleton<UndoLog>();
			services.AddExcaliburSaga();
			services.AddExcaliburOrchestration();
			services.AddInMemorySagaStore();
			var provider = services.BuildServiceProvider();

			var info = new SagaInfo(typeof(OrderSaga), typeof(OrderSagaState));
			info.StartsWith<OrderPlaced>();
			info.Handles<PaymentFailed>();

			var fixture = new Fixture(provider, (SagaCoordinator)provider.GetRequiredService<ISagaCoordinator>(), info);
			await fixture.DeliverAsync(new OrderPlaced { SagaId = fixture.SagaId.ToString() }, "msg-1");
			return fixture;
		}

		public Task DeliverAsync(ISagaEvent evt, string messageId)
		{
			var context = A.Fake<IMessageContext>();
			A.CallTo(() => context.MessageId).Returns(messageId);

			return coordinator.HandleEventInternalAsync<OrderSaga, OrderSagaState>(
				context, evt, info, CancellationToken.None);
		}

		public async Task<OrderSagaState> LoadAsync() =>
			(await provider.GetRequiredService<ISagaStore>().LoadAsync<OrderSagaState>(SagaId, CancellationToken.None))
			.ShouldNotBeNull();

		public ValueTask DisposeAsync() => provider.DisposeAsync();
	}

	private sealed class UndoLog
	{
		public List<string> Ran { get; } = [];

		public bool FailReleaseStock { get; set; }
	}

	private sealed class OrderSagaState : SagaState
	{
	}

	private sealed class OrderPlaced : ISagaEvent
	{
		public required string SagaId { get; init; }

		public string? StepId => null;
	}

	private sealed class PaymentFailed : ISagaEvent
	{
		public required string SagaId { get; init; }

		public string? StepId => null;

		public bool Swallow { get; init; }
	}

	private sealed class OrderSaga : SagaBase<OrderSagaState>
	{
		public OrderSaga(OrderSagaState initialState, IDispatcher dispatcher, ILogger<OrderSaga> logger, UndoLog undos)
			: base(initialState, dispatcher, logger)
		{
			RegisterCompensation("ChargeCard", _ =>
			{
				undos.Ran.Add("ChargeCard");
				return Task.CompletedTask;
			});
			RegisterCompensation("ReserveStock", _ =>
			{
				if (undos.FailReleaseStock)
				{
					throw new InvalidOperationException("the warehouse is unreachable");
				}

				undos.Ran.Add("ReserveStock");
				return Task.CompletedTask;
			});
		}

		public override bool HandlesEvent(object eventMessage) => eventMessage is OrderPlaced or PaymentFailed;

		public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
		{
			if (eventMessage is OrderPlaced)
			{
				RecordPendingCompensation("ReserveStock");
				RecordPendingCompensation("ChargeCard");
				return SagaEventOutcome.Handled;
			}

			try
			{
				await CompensateAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (AggregateException) when (((PaymentFailed)eventMessage).Swallow)
			{
			}

			return SagaEventOutcome.Handled;
		}
	}
}
