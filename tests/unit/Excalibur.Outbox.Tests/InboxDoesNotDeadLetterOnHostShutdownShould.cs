// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Serialization;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using DeliveryInboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// A host shutting down is not a delivery failure, so a cancellation arriving mid-dispatch never
/// dead-letters the message it interrupted and never spends an attempt on it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect, and why it is silent.</b> The drain's dispatch <c>try</c> ended in a general
/// <c>catch (Exception ex)</c> that captured the fault and let the code below it record a DELIVERY
/// outcome. A caller cancellation reached that catch like any other exception, so on the FINAL attempt
/// the message was routed to the dead-letter queue under
/// <see cref="DeadLetterReason.MaxRetriesExceeded"/> — a reason that is untrue, for a message whose
/// handler neither completed nor failed — and below the ceiling it was charged an attempt. Repeated
/// shutdowns could therefore walk a message to the dead-letter queue without one real delivery
/// failure, and nothing downstream learns: the operator sees a retry-exhaustion record for work that
/// was never attempted to exhaustion.
/// </para>
/// <para>
/// <b>The guarantee this binds</b> is the one this subsystem's <c>ARCHITECTURE.md</c> already states —
/// caller cancellation propagates WITHOUT recording a delivery failure. Before the fix the published
/// sentence was true of the delivery path and false here.
/// </para>
/// <para>
/// <b>RED by construction.</b> Delete the
/// <c>catch (Exception) when (ct.IsCancellationRequested) { throw; }</c> clause from
/// <c>InboxProcessor.ProcessBatchParallelAsync</c> (it sits between the
/// <c>CircuitBreakerOpenException</c> clause and the general one) and every arm below except the
/// control fails: the ceiling arms see an <c>EnqueueAsync</c> on the dead-letter queue and a
/// <c>Moved to DLQ</c> error on the row, and the below-ceiling arm sees the attempt count advance.
/// </para>
/// <para>
/// <b>Why the filter is on the token and not on the exception type</b>, which the second ceiling arm
/// exists to hold: a cancellation reaches this catch in more than one shape. It can be an
/// <see cref="OperationCanceledException"/> whose own <c>CancellationToken</c> is unset — measured on
/// <c>Microsoft.Data.SqlClient</c> entering a call with an already-cancelled token — and it can be a
/// provider fault that is a cancellation in disguise, carrying no cancellation type at all. Neither is
/// distinguishable by type, so the question the code asks is "are WE stopping?", answered from our own
/// token. Not recording an unrelated fault that happens to coincide with a shutdown is the safe
/// direction: the message stays unprocessed and is redelivered.
/// </para>
/// <para>
/// The probe store is deliberately NOT an <c>ILeasedInboxStore</c>, matching the sibling
/// <c>InboxProcessorFinalizeFaultShould</c>: that selects the unleased path, so the only writes these
/// arms can observe are the ones under test.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
public sealed class InboxDoesNotDeadLetterOnHostShutdownShould
{
	private const string ProbeMessageId = "inbox-shutdown-probe";
	private const string HandlerTypeName = "Excalibur.Outbox.Tests.ShutdownProbeHandler";
	private const string MessageTypeName =
		"Excalibur.Outbox.Tests.InboxDoesNotDeadLetterOnHostShutdownShould+ShutdownProbeMessage";

	/// <summary>The attempt ceiling every arm here configures; a seed of 2 failures puts attempt 3 AT it.</summary>
	private const int MaxAttempts = 3;

	[Fact]
	public async Task DeadLetterAtTheCeiling_WhenNothingWasCancelled_SoTheArmsBelowAreNotVacuous()
	{
		// THE CONTROL, and it is the strong form: it does not merely show the entry was dispatched, it shows
		// that THIS fixture reaches the dead-letter branch. Every cancellation arm below asserts that the
		// branch did NOT run, and a fixture that could never reach it satisfies all of them while measuring
		// nothing at all.
		await using var harness = await Harness.CreateAsync(
			seededFailures: 2,
			cancelDuringDispatch: false,
			fault: static () => new InvalidOperationException("Probe: the handler faulted."));

		_ = await harness.Processor.DispatchPendingMessagesAsync(harness.Caller.Token).ConfigureAwait(false);

		A.CallTo(harness.DeadLetterQueue)
			.Where(static call => call.Method.Name == nameof(IDeadLetterQueue.EnqueueAsync))
			.MustHaveHappened();

		var entry = await harness.GetEntryAsync().ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.LastError.ShouldContain(
			"Moved to DLQ",
			customMessage: "a real delivery failure at the ceiling must still dead-letter, or the arms below "
				+ "are asserting the absence of something that never happens");
	}

	[Fact]
	public async Task NotDeadLetter_WhenTheHostCancelsMidDispatchAtTheCeiling()
	{
		// Seeded AT the ceiling (RetryCount 2, MaxAttempts 3, so attempt == 3), which is the state in which a
		// fault is routed to the dead-letter queue rather than charged an attempt. The cancellation is raised
		// FROM INSIDE the dispatch, which is the shape a shutdown actually takes: the handler was already
		// running when the host stopped. Cancelling before the call instead would stop the drain before it
		// selected anything, and the arm would pass without reaching the branch under test.
		await using var harness = await Harness.CreateAsync(
			seededFailures: 2,
			cancelDuringDispatch: true,
			fault: static () => new OperationCanceledException());

		await harness.DrainAsync().ConfigureAwait(false);

		A.CallTo(harness.DeadLetterQueue)
			.Where(static call => call.Method.Name == nameof(IDeadLetterQueue.EnqueueAsync))
			.MustNotHaveHappened();

		var entry = await harness.GetEntryAsync().ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.LastError.ShouldNotContain(
			"Moved to DLQ",
			customMessage: "the host stopped mid-dispatch, so the message was never delivered and never "
				+ "failed. Dead-lettering it under 'max retries exceeded' records a retry exhaustion that "
				+ "did not happen, and retires a message that only needed redelivering");
		entry.Status.ShouldNotBe(InboxStatus.Processed, "no handler completed");
	}

	[Fact]
	public async Task NotDeadLetter_WhenAProviderFaultCarryingNoCancellationTypeArrivesDuringShutdown()
	{
		// The same shutdown, reported by the provider as an ordinary fault. A filter written on the exception
		// TYPE passes the arm above and fails this one -- which is the whole reason the production filter asks
		// our own token instead.
		await using var harness = await Harness.CreateAsync(
			seededFailures: 2,
			cancelDuringDispatch: true,
			fault: static () => new InvalidOperationException("Probe: a provider fault raised while stopping."));

		await harness.DrainAsync().ConfigureAwait(false);

		A.CallTo(harness.DeadLetterQueue)
			.Where(static call => call.Method.Name == nameof(IDeadLetterQueue.EnqueueAsync))
			.MustNotHaveHappened();

		var entry = await harness.GetEntryAsync().ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.LastError.ShouldNotContain(
			"Moved to DLQ",
			customMessage: "a fault whose type is not a cancellation, raised while OUR token is cancelled, is "
				+ "still not a delivery outcome we can attribute to the handler -- and it is not separable from "
				+ "a real cancellation by type, because providers report one as the other");
	}

	[Fact]
	public async Task NotChargeAnAttempt_WhenTheHostCancelsMidDispatchBelowTheCeiling()
	{
		// Below the ceiling the pre-fix path wrote a delivery failure and advanced the attempt count instead
		// of dead-lettering. Spending the budget on shutdowns is the same defect one rung earlier: enough of
		// them and the message reaches the ceiling having never been delivered once.
		await using var harness = await Harness.CreateAsync(
			seededFailures: 1,
			cancelDuringDispatch: true,
			fault: static () => new OperationCanceledException());

		await harness.DrainAsync().ConfigureAwait(false);

		var entry = await harness.GetEntryAsync().ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.RetryCount.ShouldBe(
			1,
			"the attempt count must be exactly what the seed left. An attempt bounds REDELIVERY; charging one "
			+ "for a host shutdown spends a budget that exists to stop a poison message");
		entry.LastError.ShouldBe("seeded failure", "nothing new was attributed to this message");
	}

	private sealed class Harness : IAsyncDisposable
	{
		private readonly ServiceProvider _services;
		private readonly IInboxStore _store;

		private Harness(
			ServiceProvider services,
			IInboxStore store,
			InboxProcessor processor,
			IDispatcher dispatcher,
			IDeadLetterQueue deadLetterQueue,
			CancellationTokenSource caller)
		{
			_services = services;
			_store = store;
			Processor = processor;
			Dispatcher = dispatcher;
			DeadLetterQueue = deadLetterQueue;
			Caller = caller;
		}

		public InboxProcessor Processor { get; }

		public IDispatcher Dispatcher { get; }

		public IDeadLetterQueue DeadLetterQueue { get; }

		public CancellationTokenSource Caller { get; }

		/// <summary>
		/// Runs one drain pass under the caller's token, tolerating a cancellation thrown out of the drain
		/// itself. Whether the batch loop surfaces the cancellation to its caller is not the property under
		/// test; what the entry and the dead-letter queue hold afterwards is.
		/// </summary>
		public async Task DrainAsync()
		{
			try
			{
				_ = await Processor.DispatchPendingMessagesAsync(Caller.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// Expected on the arms whose fault IS a cancellation.
			}

			A.CallTo(() => Dispatcher.DispatchAsync(
					A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
				.MustHaveHappened();

			Caller.Token.IsCancellationRequested.ShouldBeTrue(
				"the fault must have cancelled the caller's token before it was raised, or the clause under "
				+ "test was never the clause that ran");
		}

		/// <param name="seededFailures">Attempts already spent, so the arm picks its ceiling branch.</param>
		/// <param name="cancelDuringDispatch">
		/// Whether the host stops while the handler is in flight. Stated EXPLICITLY rather than inferred from
		/// the fault's type, which is how this harness was first written and was wrong: the control's fault is
		/// an ordinary <see cref="InvalidOperationException"/> and so is the second cancellation arm's, so no
		/// predicate over the type can separate them — the control cancelled too, and failed because the fix
		/// correctly suppressed the dead-letter it was asserting. The distinction the arms need is the
		/// ARRANGEMENT, not the exception.
		/// </param>
		/// <param name="fault">What the dispatcher raises.</param>
		public static async Task<Harness> CreateAsync(
			int seededFailures, bool cancelDuringDispatch, Func<Exception> fault)
		{
			MessageTypeRegistry.RegisterType<ShutdownProbeMessage>();

			var caller = new CancellationTokenSource();

			var dispatcher = A.Fake<IDispatcher>();
			_ = A.CallTo(() => dispatcher.DispatchAsync(
					A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
				.Throws(_ =>
				{
					// The ORDER is the arrangement: the host stops while the handler is in flight, so the token
					// is already cancelled by the time the fault reaches the drain's catch.
					if (cancelDuringDispatch)
					{
						caller.Cancel();
					}

					return fault();
				});

			var deadLetterQueue = A.Fake<IDeadLetterQueue>();

			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddInMemoryInboxStore();
			_ = services.AddScoped(_ => dispatcher);
			var provider = services.BuildServiceProvider();

			var store = provider.GetRequiredKeyedService<IInboxStore>("inmemory");

			var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ShutdownProbeMessage(ProbeMessageId)));

			_ = await store.CreateEntryAsync(
				ProbeMessageId,
				HandlerTypeName,
				MessageTypeName,
				payload,
				new Dictionary<string, object>(StringComparer.Ordinal),
				CancellationToken.None).ConfigureAwait(false);

			// Put the entry in the state the re-admission drain selects: Failed, with the requested number of
			// attempts already spent, and last attempted long enough ago to clear the always-on age floor.
			for (var i = 0; i < seededFailures; i++)
			{
				_ = await store
					.MarkFailedAsync(ProbeMessageId, HandlerTypeName, "seeded failure", CancellationToken.None)
					.ConfigureAwait(false);
			}

			var seeded = await store.GetEntryAsync(ProbeMessageId, HandlerTypeName, CancellationToken.None)
					.ConfigureAwait(false)
				?? throw new InvalidOperationException("Seeded inbox entry was not stored under its own key.");
			seeded.LastAttemptAt = DateTimeOffset.UtcNow.AddHours(-1);

			seeded.RetryCount.ShouldBe(
				seededFailures,
				"the seed must leave the attempt count where the arm expects it, or the ceiling branch under "
				+ "test is not the branch that runs");

			var processor = new InboxProcessor(
				CreateOptions(),
				store,
				MeteredServiceProvider.With(provider),
				new DispatchJsonSerializer(),
				NullLogger<InboxProcessor>.Instance,
				circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance,
				deadLetterQueue: deadLetterQueue);

			processor.Init("dispatcher-shutdown-probe");

			return new Harness(provider, store, processor, dispatcher, deadLetterQueue, caller);
		}

		public ValueTask<InboxEntry?> GetEntryAsync() =>
			_store.GetEntryAsync(ProbeMessageId, HandlerTypeName, CancellationToken.None);

		public async ValueTask DisposeAsync()
		{
			await Processor.DisposeAsync().ConfigureAwait(false);
			await _services.DisposeAsync().ConfigureAwait(false);
			Caller.Dispose();
		}

		private static IOptions<DeliveryInboxOptions> CreateOptions() =>
			Options.Create(new DeliveryInboxOptions
			{
				Capacity =
				{
					QueueCapacity = 1,
					ProducerBatchSize = 1,
					ConsumerBatchSize = 1,
					PerRunTotal = 1,
					ParallelProcessingDegree = 1,
				},
				MaxAttempts = MaxAttempts,
			});
	}

	/// <summary>A namespaced probe message: its <c>FullName</c> and <c>Name</c> differ.</summary>
	private sealed record ShutdownProbeMessage(string Id) : IDispatchEvent;
}
