// Copyright (c) 2026 The Excalibur Project

using System.Text;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using DeliveryInboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// A fault while RECORDING an outcome is not a delivery failure, and must not be charged to the handler.
/// </summary>
/// <remarks>
/// <para>
/// The drain used to call the processed-mark INSIDE the try/catch that covers the dispatch. A store blip on
/// that mark was therefore caught by the dispatch's own handler and routed down the failure path: the entry
/// was charged an attempt, or, at the attempt ceiling, DEAD-LETTERED -- for a message whose handler had
/// already SUCCEEDED and committed its effects. An operator then sees a dead-letter record for work that was
/// done, and the attempt budget is spent on a store problem rather than on delivery.
/// </para>
/// <para>
/// These arms bind the separation. The mutant that reddens both: move the
/// <c>MarkDeduplicatedAsync</c>/<c>FinalizeProcessedAsync</c> pair back inside the dispatch <c>try</c> in
/// <c>InboxProcessor.ProcessBatchParallelAsync</c>, so a finalize fault reaches the dispatch catch again.
/// </para>
/// <para>
/// The probe store does NOT implement <c>ILeasedInboxStore</c>, deliberately: that selects the unleased
/// finalize path, where the processed mark is a bare <c>MarkProcessedAsync</c> and is therefore the single
/// write this suite needs to fault. The leased path's own fencing is bound elsewhere.
/// </para>
/// </remarks>
public sealed class InboxProcessorFinalizeFaultShould
{
	private const string ProbeMessageId = "inbox-finalize-fault";
	private const string HandlerTypeName = "Excalibur.Outbox.Tests.FinalizeFaultProbeHandler";
	private const string MessageTypeName =
		"Excalibur.Outbox.Tests.InboxProcessorFinalizeFaultShould+FinalizeFaultProbeMessage";

	[Fact]
	public async Task DispatchTheEntry_SoTheArmsBelowAreNotVacuous()
	{
		// Positive control. Every assertion in this suite is of the form "X did NOT happen", and a drain that
		// never selected or never dispatched the entry satisfies all of them while measuring nothing.
		await using var harness = await Harness.CreateAsync(seededFailures: 1).ConfigureAwait(false);

		_ = await harness.Processor.DispatchPendingMessagesAsync(CancellationToken.None).ConfigureAwait(false);

		A.CallTo(() => harness.Dispatcher.DispatchAsync(
				A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappened();

		harness.Store.ProcessedMarkAttempts.ShouldBeGreaterThan(
			0,
			"the drain must have reached the processed mark, or the fault these arms rely on never occurred");
	}

	[Fact]
	public async Task NotChargeAnAttempt_WhenTheHandlerSucceededAndOnlyTheProcessedMarkFaulted()
	{
		// Seeded one failure short of the ceiling (RetryCount 1, MaxAttempts 3), so the pre-fix failure path
		// took the charge-an-attempt branch rather than the dead-letter one.
		await using var harness = await Harness.CreateAsync(seededFailures: 1).ConfigureAwait(false);

		_ = await harness.Processor.DispatchPendingMessagesAsync(CancellationToken.None).ConfigureAwait(false);

		harness.Store.FailureWrites.ShouldBe(
			0,
			"the handler succeeded and only the processed mark faulted, so nothing may record a DELIVERY "
			+ "failure against the entry: the attempt budget exists to bound redelivery, not to absorb store "
			+ "faults");

		var entry = await harness.GetEntryAsync().ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.RetryCount.ShouldBe(
			1,
			"the attempt count must be exactly what the seed left. Charging an attempt here spends the "
			+ "message's budget on a store problem, and a message whose handler keeps succeeding against a "
			+ "store that keeps faulting would reach the ceiling and be dead-lettered having been handled "
			+ "every time");
	}

	[Fact]
	public async Task NotDeadLetter_WhenTheHandlerSucceededAtTheCeilingAndOnlyTheProcessedMarkFaulted()
	{
		// Seeded AT the ceiling (RetryCount 2, MaxAttempts 3, so attempt == 3), which is the state in which
		// the pre-fix code routed a finalize fault to the dead-letter queue.
		await using var harness = await Harness.CreateAsync(seededFailures: 2).ConfigureAwait(false);

		_ = await harness.Processor.DispatchPendingMessagesAsync(CancellationToken.None).ConfigureAwait(false);

		A.CallTo(harness.DeadLetterQueue)
			.Where(call => call.Method.Name == nameof(IDeadLetterQueue.EnqueueAsync))
			.MustNotHaveHappened();

		var entry = await harness.GetEntryAsync().ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.Status.ShouldNotBe(
			InboxStatus.Processed,
			"the processed mark faulted, so the entry must NOT read as processed -- it is left for the drain "
			+ "to re-select, which is the honest outcome when the record of a successful handler could not be "
			+ "written");
	}

	/// <summary>An inbox store whose processed mark always faults, counting what the drain attempted.</summary>
	/// <remarks>
	/// Deliberately NOT an <c>ILeasedInboxStore</c>: see the suite remarks. Failure writes are counted rather
	/// than blocked, so an arm can assert that none was attempted instead of inferring it from state.
	/// </remarks>
	private sealed class FaultingFinalizeInboxStore(IInboxStore inner) : IInboxStore, IInboxStoreAdmin
	{
		public int ProcessedMarkAttempts { get; private set; }

		public int FailureWrites { get; private set; }

		public ValueTask<InboxEntry> CreateEntryAsync(
			string messageId,
			string handlerType,
			string messageType,
			byte[] payload,
			IDictionary<string, object> metadata,
			CancellationToken cancellationToken) =>
			inner.CreateEntryAsync(messageId, handlerType, messageType, payload, metadata, cancellationToken);

		public ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
		{
			ProcessedMarkAttempts++;
			throw new InvalidOperationException("Probe: the processed mark faulted.");
		}

		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
		{
			ProcessedMarkAttempts++;
			throw new InvalidOperationException("Probe: the processed mark faulted.");
		}

		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.IsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.GetEntryAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken)
		{
			FailureWrites++;
			return inner.MarkFailedAsync(messageId, handlerType, errorMessage, cancellationToken);
		}

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
			int maxRetries, DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsFailedEntriesAsync(maxRetries, olderThan, batchSize, cancellationToken);

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
			DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsRecoveryEntriesAsync(olderThan, batchSize, cancellationToken);

		public ValueTask<bool> RecordRecoveryDispositionAsync(KeyedTenantPartition tenant, string messageId, string handlerType,
			int expectedRetryCount, InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
		{
			FailureWrites++;
			return ((IInboxStoreAdmin)inner).RecordRecoveryDispositionAsync(tenant, messageId, handlerType,
				expectedRetryCount, disposition, recordFailure, errorMessage, cancellationToken);
		}

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			KeyedTenantPartition tenant,
			string messageId,
			string handlerType,
			string errorMessage,
			int retryCount,
			CancellationToken cancellationToken)
		{
			FailureWrites++;
			return ((IInboxStoreAdmin)inner).MarkFailedAsync(
				tenant, messageId, handlerType, errorMessage, retryCount, cancellationToken);
		}

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsEntriesAsync(cancellationToken);

		public ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsStatisticsAsync(cancellationToken);

		public ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).CleanupAllTenantsProcessedEntriesAsync(olderThan, cancellationToken);
	}

	private sealed class Harness : IAsyncDisposable
	{
		private readonly ServiceProvider _services;
		private readonly IInboxStore _inner;

		private Harness(
			ServiceProvider services,
			IInboxStore inner,
			FaultingFinalizeInboxStore store,
			InboxProcessor processor,
			IDispatcher dispatcher,
			IDeadLetterQueue deadLetterQueue)
		{
			_services = services;
			_inner = inner;
			Store = store;
			Processor = processor;
			Dispatcher = dispatcher;
			DeadLetterQueue = deadLetterQueue;
		}

		public FaultingFinalizeInboxStore Store { get; }

		public InboxProcessor Processor { get; }

		public IDispatcher Dispatcher { get; }

		public IDeadLetterQueue DeadLetterQueue { get; }

		public static async Task<Harness> CreateAsync(int seededFailures)
		{
			MessageTypeRegistry.RegisterType<FinalizeFaultProbeMessage>();

			var dispatcher = A.Fake<IDispatcher>();
			_ = A.CallTo(() => dispatcher.DispatchAsync(
					A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
				.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));

			var deadLetterQueue = A.Fake<IDeadLetterQueue>();

			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddInMemoryInboxStore();
			_ = services.AddScoped(_ => dispatcher);
			var provider = services.BuildServiceProvider();

			var inner = provider.GetRequiredKeyedService<IInboxStore>("inmemory");

			var payload = Encoding.UTF8.GetBytes(
				JsonSerializer.Serialize(new FinalizeFaultProbeMessage(ProbeMessageId)));

			_ = await inner.CreateEntryAsync(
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
				_ = await inner
					.MarkFailedAsync(ProbeMessageId, HandlerTypeName, "seeded failure", CancellationToken.None)
					.ConfigureAwait(false);
			}

			var seeded = await inner.GetEntryAsync(ProbeMessageId, HandlerTypeName, CancellationToken.None)
					.ConfigureAwait(false)
				?? throw new InvalidOperationException("Seeded inbox entry was not stored under its own key.");
			seeded.LastAttemptAt = DateTimeOffset.UtcNow.AddHours(-1);

			seeded.RetryCount.ShouldBe(
				seededFailures,
				"the seed must leave the attempt count where the arm expects it, or the ceiling branch under "
				+ "test is not the branch that runs");

			var store = new FaultingFinalizeInboxStore(inner);

			var processor = new InboxProcessor(
				CreateOptions(),
				store,
				MeteredServiceProvider.With(provider),
				new DispatchJsonSerializer(),
				NullLogger<InboxProcessor>.Instance,
				circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance,
				deadLetterQueue: deadLetterQueue);

			processor.Init("dispatcher-finalize-fault");

			return new Harness(provider, inner, store, processor, dispatcher, deadLetterQueue);
		}

		/// <summary>Reads through the INNER store, so the read is not itself observed by the probe.</summary>
		public ValueTask<InboxEntry?> GetEntryAsync() =>
			_inner.GetEntryAsync(ProbeMessageId, HandlerTypeName, CancellationToken.None);

		public async ValueTask DisposeAsync()
		{
			await Processor.DisposeAsync().ConfigureAwait(false);
			await _services.DisposeAsync().ConfigureAwait(false);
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
				MaxAttempts = 3,
			});
	}

	/// <summary>A namespaced probe message: its <c>FullName</c> and <c>Name</c> differ.</summary>
	private sealed record FinalizeFaultProbeMessage(string Id) : IDispatchEvent;
}
