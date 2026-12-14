using Microsoft.Extensions.Logging.Abstractions;
// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Serialization;

using DeliveryInboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// Regression tests for InboxProcessor deduplication integration (Sprint 670, T.6).
/// Verifies that the InboxProcessor correctly uses IDeduplicationStore when configured,
/// and operates normally without it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
[Trait("Feature", "Deduplication")]
public sealed class InboxProcessorDeduplicationShould
{
	[Fact]
	public void AcceptOptionalDeduplicationStore()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;
		var dedupStore = A.Fake<IDeduplicationStore>();

		// Act -- should not throw with dedup store provided
		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			deduplicationStore: dedupStore,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		// Assert
		processor.ShouldNotBeNull();
	}

	[Fact]
	public void AcceptNullDeduplicationStore()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;

		// Act -- should not throw without dedup store (opt-in behavior)
		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		// Assert
		processor.ShouldNotBeNull();
	}

	[Fact]
	public void StoreDeduplicationStoreReference_WhenProvided()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;
		var dedupStore = A.Fake<IDeduplicationStore>();

		// Act
		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			deduplicationStore: dedupStore,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		// Assert -- verify the store is actually stored (via reflection)
		var field = typeof(InboxProcessor)
			.GetField("_deduplicationStore", BindingFlags.NonPublic | BindingFlags.Instance);
		field.ShouldNotBeNull();
		field.GetValue(processor).ShouldBe(dedupStore);
	}

	[Fact]
	public async Task IsDuplicate_ReturnFalse_WhenNoDeduplicationStore()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;

		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		// Access the private IsDuplicateAsync method
		var method = typeof(InboxProcessor)
			.GetMethod("IsDuplicateAsync", BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new InvalidOperationException("Expected IsDuplicateAsync method");

		// Act
		var result = await (Task<bool>)method.Invoke(
			processor, ["tenant-a", "msg-123", "HandlerA", CancellationToken.None])!;

		// Assert -- without dedup store, nothing is a duplicate
		result.ShouldBeFalse();
	}

	[Fact]
	public async Task IsDuplicate_CheckStore_WhenDeduplicationStoreProvided()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;
		var dedupStore = A.Fake<IDeduplicationStore>();
		// The identity is the COMPOSED TRIPLE, not the message id. These stubs name it explicitly rather
		// than matching any string, because a stub that accepts anything asserts nothing about the key and
		// would stay green if a term were dropped again. Composed through the same helper the production
		// path uses, so an escaping change cannot make the expectation and the call disagree silently.
		A.CallTo(() => dedupStore.ContainsAsync(
				SegmentedKey.Compose("tenant-a", "msg-duplicate", "HandlerA"), A<CancellationToken>._))
			.Returns(true);
		A.CallTo(() => dedupStore.ContainsAsync(
				SegmentedKey.Compose("tenant-a", "msg-new", "HandlerA"), A<CancellationToken>._))
			.Returns(false);

		// The bare message id must NOT be consulted. Without this the arm above would pass even if the
		// production path asked for both forms, which is the shape a half-applied fix would take.
		A.CallTo(() => dedupStore.ContainsAsync("msg-duplicate", A<CancellationToken>._))
			.Throws(() => new InvalidOperationException(
				"IsDuplicateAsync asked for the bare message id. The deduplication identity must be the "
				+ "composed (TenantId, MessageId, HandlerType) triple: a shorter key makes another tenant's "
				+ "entry, or a sibling handler's entry, read as already handled and be finalized processed "
				+ "with no invocation."));

		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			deduplicationStore: dedupStore,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		var method = typeof(InboxProcessor)
			.GetMethod("IsDuplicateAsync", BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new InvalidOperationException("Expected IsDuplicateAsync method");

		// Act & Assert -- duplicate message detected
		var isDuplicate = await (Task<bool>)method.Invoke(
			processor, ["tenant-a", "msg-duplicate", "HandlerA", CancellationToken.None])!;
		isDuplicate.ShouldBeTrue();

		// Act & Assert -- new message not flagged as duplicate
		var isNew = await (Task<bool>)method.Invoke(
			processor, ["tenant-a", "msg-new", "HandlerA", CancellationToken.None])!;
		isNew.ShouldBeFalse();
	}

	[Fact]
	public async Task MarkDeduplicated_CallAddAsync_WhenStoreProvided()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;
		var dedupStore = A.Fake<IDeduplicationStore>();

		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			deduplicationStore: dedupStore,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		var method = typeof(InboxProcessor)
			.GetMethod("MarkDeduplicatedAsync", BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new InvalidOperationException("Expected MarkDeduplicatedAsync method");

		// Act
		await (Task)method.Invoke(
			processor, ["tenant-a", "msg-processed", "HandlerA", CancellationToken.None])!;

		// Assert
		// The WRITE carries the same composed triple as the read. If these two ever disagree the store
		// records an identity nothing will later look up, which is the silent half of the same defect:
		// the suppression simply never fires and the message is handled again.
		A.CallTo(() => dedupStore.AddAsync(
				SegmentedKey.Compose("tenant-a", "msg-processed", "HandlerA"), null, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => dedupStore.AddAsync("msg-processed", null, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task MarkDeduplicated_NoOp_WhenNoStore()
	{
		// Arrange
		var options = CreateDefaultOptions();
		var inboxStore = A.Fake<IInboxStore>();
		var serviceProvider = A.Fake<IServiceProvider>();
		var serializer = new DispatchJsonSerializer();
		var logger = NullLogger<InboxProcessor>.Instance;

		var processor = new InboxProcessor(
			options, inboxStore, MeteredServiceProvider.With(serviceProvider), serializer, logger,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance, deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

		var method = typeof(InboxProcessor)
			.GetMethod("MarkDeduplicatedAsync", BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new InvalidOperationException("Expected MarkDeduplicatedAsync method");

		// Act & Assert -- should not throw, just silently skip
		await Should.NotThrowAsync(async () =>
			await (Task)method.Invoke(
				processor, ["tenant-a", "msg-123", "HandlerA", CancellationToken.None])!);
	}

	private static IOptions<DeliveryInboxOptions> CreateDefaultOptions()
	{
		return Options.Create(new DeliveryInboxOptions
		{
			Capacity =
			{
				QueueCapacity = 100,
				ProducerBatchSize = 10,
			},
		});
	}
}
