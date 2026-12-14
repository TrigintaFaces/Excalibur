// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;

using DeliveryInboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests;

/// <summary>Exhausted work remains recoverable until its acknowledged disposition is recorded.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Inbox")]
[Trait("Priority", "1")]
public sealed class InboxProcessorRetryCeilingShould : UnitTestBase
{
	[Fact]
	public async Task RecordTheFinalUnleasedFailureAgainstTheCountBeforeUpdatingTheDeadLetterMessage()
	{
		const string id = "final-unleased-attempt";
		var handler = typeof(FinalAttemptProbe).FullName!;
		MessageTypeRegistry.RegisterType<FinalAttemptProbe>();
		var dispatcher = A.Fake<IDispatcher>();
		A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Failed("controlled handler failure")));
		await using var services = new ServiceCollection().AddLogging().AddMetrics().AddInMemoryInboxStore()
			.AddScoped(_ => dispatcher).BuildServiceProvider();
		var inner = services.GetRequiredKeyedService<IInboxStore>("inmemory");
		var admin = (IInboxStoreAdmin)inner;
		await inner.CreateEntryAsync(id, handler, typeof(FinalAttemptProbe).Name,
			System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new FinalAttemptProbe(id)),
			new Dictionary<string, object>(), CancellationToken.None);
		(await inner.MarkFailedAsync(id, handler, "first failure", CancellationToken.None)).ShouldBe(InboxMarkFailedOutcome.Applied);
		// Hide leasing deliberately; the exclusive test invocation owns the entire entry lifecycle.
		var store = A.Fake<IInboxStore>(options => options.Wrapping(inner).Implements<IInboxStoreAdmin>());
		A.CallTo(() => ((IInboxStoreAdmin)store).GetAllTenantsRecoveryEntriesAsync(
				A<DateTimeOffset?>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((DateTimeOffset? floor, int batch, CancellationToken token) => admin.GetAllTenantsRecoveryEntriesAsync(floor, batch, token));
		A.CallTo(() => ((IInboxStoreAdmin)store).RecordRecoveryDispositionAsync(A<KeyedTenantPartition>._,
				A<string>._, A<string>._, A<int>._, A<InboxRecoveryDisposition>._, A<bool>._, A<string>._, A<CancellationToken>._))
			.ReturnsLazily((KeyedTenantPartition tenant, string messageId, string handlerType, int expectedCount,
				InboxRecoveryDisposition disposition, bool recordFailure, string error, CancellationToken token) =>
			{
				expectedCount.ShouldBe(1);
				recordFailure.ShouldBeTrue();
				return admin.RecordRecoveryDispositionAsync(tenant, messageId, handlerType, expectedCount,
					disposition, recordFailure, error, token);
			});
		var publishedCounts = new List<int>();
		var queue = A.Fake<IDeadLetterQueue>();
		A.CallTo(() => queue.EnqueueAsync(A<IInboxMessage>._, A<DeadLetterReason>._, A<CancellationToken>._,
				A<Exception?>._, A<IDictionary<string, string>?>._))
			.ReturnsLazily((IInboxMessage message, DeadLetterReason reason, CancellationToken token,
				Exception? exception, IDictionary<string, string>? metadata) =>
			{
				metadata!["Attempts"].ShouldBe("2");
				publishedCounts.Add(message.Attempts);
				return Task.FromResult(Guid.NewGuid());
			});

		await DrainAsync(store, services, queue, 2);

		publishedCounts.ShouldBe([2]);
		var outcome = (await inner.GetEntryAsync(id, handler, CancellationToken.None)).ShouldNotBeNull();
		outcome.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.DeadLetterAcknowledged);
		outcome.RetryCount.ShouldBe(2);
		A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	private sealed record FinalAttemptProbe(string Id) : IDispatchEvent;

	[Theory]
	[InlineData(3, 3)]
	[InlineData(5, 5)]
	[InlineData(10, 10)]
	[InlineData(2, 3)]
	[InlineData(2, int.MaxValue)]
	public async Task RecoverExhaustedWorkWithoutAnotherHandlerAttemptAndRetainItsAcknowledgement(
		int configuredMaxAttempts, int recordedFailures)
	{
		const string id = "recovery-budget";
		const string handler = "RecoveryBudgetProbe";
		byte[] payload = [42, 2, 3];
		var dispatcher = A.Fake<IDispatcher>();
		A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Throws(new InvalidOperationException("An exhausted entry must not reach the dispatcher."));
		await using var services = new ServiceCollection().AddLogging().AddMetrics().AddInMemoryInboxStore()
			.AddScoped(_ => dispatcher).BuildServiceProvider();
		var store = services.GetRequiredKeyedService<IInboxStore>("inmemory");
		var admin = (IInboxStoreAdmin)store;
		var created = await store.CreateEntryAsync(id, handler, handler, payload, new Dictionary<string, object>(), CancellationToken.None);
		// Administrative seeding reaches the integer boundary without billions of calls. The real Redis
		// integration detector independently proves ordinary inbound increments from zero.
		(await admin.MarkFailedAsync(KeyedTenantPartition.FromStoredValue(created.TenantId), id, handler, "recorded failures",
			recordedFailures, CancellationToken.None)).ShouldBe(InboxMarkFailedOutcome.Applied);
		var before = (await store.GetEntryAsync(id, handler, CancellationToken.None)).ShouldNotBeNull();
		var lastAttempt = before.LastAttemptAt;
		var publications = new List<string>();
		var queue = A.Fake<IDeadLetterQueue>();
		A.CallTo(() => queue.EnqueueAsync(A<IInboxMessage>._, A<DeadLetterReason>._, A<CancellationToken>._,
				A<Exception?>._, A<IDictionary<string, string>?>._))
			.ReturnsLazily((IInboxMessage message, DeadLetterReason reason, CancellationToken token,
				Exception? exception, IDictionary<string, string>? metadata) =>
			{
				message.ExternalMessageId.ShouldBe(id);
				message.MessageBody.ShouldBe(payload);
				reason.ShouldBe(DeadLetterReason.MaxRetriesExceeded);
				publications.Add(metadata!["Attempts"]);
				return Task.FromResult(Guid.NewGuid());
			});

		await DrainAsync(store, services, queue, configuredMaxAttempts);

		publications.ShouldBe([recordedFailures.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
		var recovered = (await store.GetEntryAsync(id, handler, CancellationToken.None)).ShouldNotBeNull();
		recovered.Status.ShouldBe(InboxStatus.Failed);
		recovered.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.DeadLetterAcknowledged);
		recovered.RetryCount.ShouldBe(recordedFailures);
		recovered.LastAttemptAt.ShouldBe(lastAttempt);
		recovered.Payload.ShouldBe(payload);
		(await store.IsProcessedAsync(id, handler, CancellationToken.None)).ShouldBeFalse();
		(await admin.GetAllTenantsRecoveryEntriesAsync(null, 10, CancellationToken.None)).ShouldBeEmpty();

		// A fresh processor with a higher ceiling must still exclude the acknowledged dead letter.
		await DrainAsync(store, services, queue, recordedFailures == int.MaxValue ? int.MaxValue : recordedFailures + 1);
		publications.Count.ShouldBe(1);
		A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	private static async Task DrainAsync(IInboxStore store, IServiceProvider services, IDeadLetterQueue queue, int maxAttempts)
	{
		var backoff = A.Fake<IBackoffCalculator>();
		A.CallTo(() => backoff.CalculateDelay(A<int>._)).Returns(TimeSpan.Zero);
		await using var processor = new InboxProcessor(Options.Create(new DeliveryInboxOptions
		{
			MaxAttempts = maxAttempts,
			Capacity = { QueueCapacity = 1, ProducerBatchSize = 1, ConsumerBatchSize = 1, PerRunTotal = 1, ParallelProcessingDegree = 1 },
			BatchTuning = { BatchProcessingTimeout = TimeSpan.FromSeconds(10) },
		}), store, services, new DispatchJsonSerializer(), NullLogger<InboxProcessor>.Instance,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance,
			backoffCalculator: backoff, deadLetterQueue: queue);
		processor.Init("recovery-budget-test");
		await processor.DispatchPendingMessagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
	}
}
