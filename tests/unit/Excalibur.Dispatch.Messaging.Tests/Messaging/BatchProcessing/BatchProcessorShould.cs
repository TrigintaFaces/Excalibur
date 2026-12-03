// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.BatchProcessing;
using Excalibur.Dispatch.Options.Performance;

namespace Excalibur.Dispatch.Tests.Messaging.BatchProcessing;

/// <summary>
///     Functional tests for the <see cref="BatchProcessor{T}" /> class.
///     Tests verify correctness of batching behavior without timing-dependent assertions.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class BatchProcessorShould : IAsyncDisposable
{
	private static readonly string[] ThreeItemBatch = ["item1", "item2", "item3"];
	private static readonly string[] TwoItemBatch = ["item1", "item2"];

	private readonly ILogger<BatchProcessor<string>> _logger;
	private readonly ConcurrentBag<BatchProcessor<string>> _disposables = [];

	public BatchProcessorShould()
	{
		_logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<BatchProcessor<string>>.Instance;
	}

	[Fact]
	public void ThrowArgumentNullExceptionForNullBatchProcessor() =>
		_ = Should.Throw<ArgumentNullException>(() =>
			new BatchProcessor<string>(null!, _logger, new global::Tests.Shared.Helpers.TestMeterFactory()));

	[Fact]
	public void ThrowArgumentNullExceptionForNullLogger() =>
		_ = Should.Throw<ArgumentNullException>(() =>
			new BatchProcessor<string>(_ => ValueTask.CompletedTask, null!, new global::Tests.Shared.Helpers.TestMeterFactory()));

	[Fact]
	public void ThrowArgumentNullExceptionForNullMeterFactory() =>
		_ = Should.Throw<ArgumentNullException>(() =>
			new BatchProcessor<string>(_ => ValueTask.CompletedTask, _logger, null!));

	[Fact]
	public void UseDefaultOptionsWhenNotProvided()
	{
		var processor = new BatchProcessor<string>(
			_ => ValueTask.CompletedTask,
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory());

		_disposables.Add(processor);

		_ = processor.ShouldNotBeNull();
	}

	[Fact]
	public async Task ProcessSingleItemImmediately()
	{
		var processedBatches = new ConcurrentBag<IReadOnlyList<string>>();
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 1,
			MaxBatchDelay = TimeSpan.FromSeconds(10),
		};

		var processor = new BatchProcessor<string>(
			batch =>
			{
				processedBatches.Add(batch);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => !processedBatches.IsEmpty, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);
		processedBatches.Count.ShouldBe(1);
		var batches = processedBatches.ToArray();
		batches[0].Count.ShouldBe(1);
		batches[0][0].ShouldBe("item1");
	}

	[Fact]
	public async Task BatchMultipleItemsBasedOnSize()
	{
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 3,
			MaxBatchDelay = TimeSpan.FromSeconds(10), // Long delay to ensure size triggers
		};

		var processedBatches = new ConcurrentQueue<IReadOnlyList<string>>();

		var processor = new BatchProcessor<string>(
			batch =>
			{
				processedBatches.Enqueue(batch.ToArray());
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item2", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item3", CancellationToken.None).ConfigureAwait(false);

		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => !processedBatches.IsEmpty, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);
		processedBatches.Count.ShouldBe(1);
		var batch = processedBatches.TryPeek(out var processedBatch) ? processedBatch : null;
		batch.ShouldNotBeNull();
		batch.Count.ShouldBe(3);
		batch.ShouldBe(ThreeItemBatch);
	}

	[Fact]
	public async Task HandleBatchProcessorExceptions()
	{
		var callCount = 0;

		// Use MaxBatchSize=1 to ensure each item is processed as a separate batch
		// This allows the first batch to fail while the second batch succeeds
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 1,
			MaxBatchDelay = TimeSpan.FromSeconds(10),
		};

		var processor = new BatchProcessor<string>(
			batch =>
			{
				var current = Interlocked.Increment(ref callCount);
				if (current == 1)
				{
					throw new InvalidOperationException("Test exception");
				}
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item2", CancellationToken.None).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref callCount) >= 2, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);
		Volatile.Read(ref callCount).ShouldBeGreaterThanOrEqualTo(2);
	}

	[Fact]
	public async Task ProcessRemainingItemsOnDisposal()
	{
		var processedBatches = new ConcurrentBag<IReadOnlyList<string>>();
		var processedItemCount = 0;

		var processor = new BatchProcessor<string>(
			batch =>
			{
				processedBatches.Add(batch);
				_ = Interlocked.Add(ref processedItemCount, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			new MicroBatchOptions
			{
				MaxBatchSize = 10,
				MaxBatchDelay = TimeSpan.FromSeconds(10),
			});

		_disposables.Add(processor);

		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item2", CancellationToken.None).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => Volatile.Read(ref processedItemCount) >= 2, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);
		Volatile.Read(ref processedItemCount).ShouldBe(2);
		processedBatches.Count.ShouldBe(1);
		var batches = processedBatches.ToArray();
		batches[0].ShouldBe(TwoItemBatch);
	}

	[Fact]
	public async Task HandleConcurrentAdds()
	{
		var processedItems = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
		const int expectedItemCount = 32;
		var totalProcessed = 0;

		var processor = new BatchProcessor<string>(
			batch =>
			{
				foreach (var item in batch)
				{
					_ = processedItems.TryAdd(item, 0);
				}

				_ = Interlocked.Add(ref totalProcessed, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			new MicroBatchOptions { MaxBatchSize = 8, MaxBatchDelay = TimeSpan.FromMilliseconds(100) });

		_disposables.Add(processor);

		var tasks = Enumerable.Range(0, expectedItemCount)
			.Select(async i => await processor.AddAsync($"item{i}", CancellationToken.None).ConfigureAwait(false));

		await Task.WhenAll(tasks).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => Volatile.Read(ref totalProcessed) >= expectedItemCount, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);
		Volatile.Read(ref totalProcessed).ShouldBe(expectedItemCount);
		processedItems.Count.ShouldBe(expectedItemCount);
	}

	[Fact]
	public async Task HandleCancellationGracefully()
	{
		var processor = new BatchProcessor<string>(
			_ => ValueTask.CompletedTask,
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory());

		_disposables.Add(processor);

		using var cts = new CancellationTokenSource();
		await cts.CancelAsync().ConfigureAwait(false);

		await Should.NotThrowAsync(async () =>
			await processor.AddAsync("item1", cts.Token).ConfigureAwait(false)).ConfigureAwait(false);
	}

	[Fact]
	public void DisposeMultipleTimesSafely()
	{
		var processor = new BatchProcessor<string>(
			_ => ValueTask.CompletedTask,
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory());

		Should.NotThrow(() =>
		{
			processor.Dispose();
			processor.Dispose();
			processor.Dispose();
		});
	}

	[Fact]
	public async Task TryWriteSucceedsForUnboundedChannel()
	{
		var processedCount = 0;
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 1,
			MaxBatchDelay = TimeSpan.FromMilliseconds(50), // Short delay to avoid flakiness under load
		};

		var processor = new BatchProcessor<string>(
			batch =>
			{
				_ = Interlocked.Add(ref processedCount, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// First item should succeed via TryWrite
		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);

		// Poll for processing before dispose to avoid race under heavy CI load
		_ = await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref processedCount) >= 1,
			TimeSpan.FromSeconds(120),
			TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);

		await processor.DisposeAsync().ConfigureAwait(false);
		Volatile.Read(ref processedCount).ShouldBe(1);
	}

	[Fact]
	public async Task ProcessEmptyBatchesCorrectly()
	{
		var batchProcessorCalled = false;

		var processor = new BatchProcessor<string>(
			batch =>
			{
				batchProcessorCalled = true;
				batch.Count.ShouldBeGreaterThan(0);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory());

		_disposables.Add(processor);

		await processor.DisposeAsync().ConfigureAwait(false);
		batchProcessorCalled.ShouldBeFalse();
	}

	[Fact]
	public async Task HandleHighFrequencyAdds()
	{
		var processedItems = new ConcurrentBag<string>();
		var totalProcessed = 0;
		var options = new MicroBatchOptions { MaxBatchSize = 5, MaxBatchDelay = TimeSpan.FromMilliseconds(100) };

		var processor = new BatchProcessor<string>(
			batch =>
			{
				foreach (var item in batch)
				{
					processedItems.Add(item);
				}

				_ = Interlocked.Add(ref totalProcessed, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Add items rapidly
		for (var i = 0; i < 50; i++)
		{
			await processor.AddAsync($"item{i}", CancellationToken.None).ConfigureAwait(false);
		}

		// Wait for all items to be processed before disposing.
		// CI runners under heavy parallel load can take 60s+ to schedule the processing task.
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
		try
		{
			while (Volatile.Read(ref totalProcessed) < 50 && !timeout.IsCancellationRequested)
			{
				await Task.Delay(100, timeout.Token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
			// Timeout expired -- DisposeAsync will flush remaining items
		}

		await processor.DisposeAsync().ConfigureAwait(false);

		Volatile.Read(ref totalProcessed).ShouldBe(50);
		processedItems.Count.ShouldBe(50);
	}

	[Fact]
	public async Task RespectMaxBatchSizeExactly()
	{
		var options = new MicroBatchOptions { MaxBatchSize = 5, MaxBatchDelay = TimeSpan.FromSeconds(10) };

		var processedBatches = new ConcurrentQueue<IReadOnlyList<string>>();

		var processor = new BatchProcessor<string>(
			batch =>
			{
				var processedBatch = batch.ToArray();
				processedBatches.Enqueue(processedBatch);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Add two full batches and use async disposal as the completion boundary.
		for (var i = 0; i < 10; i++)
		{
			await processor.AddAsync($"item{i}", CancellationToken.None).ConfigureAwait(false);
		}

		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => processedBatches.Count >= 2, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);
		processedBatches.Count.ShouldBe(2);
		processedBatches.All(batch => batch.Count == options.MaxBatchSize).ShouldBeTrue();
	}

	[Fact]
	public async Task HandleAsyncBatchProcessorExceptions()
	{
		var callCount = 0;
		var processedItems = new ConcurrentBag<string>();

		// Use batch size of 1 to ensure each item is processed separately
		var options = new MicroBatchOptions { MaxBatchSize = 1, MaxBatchDelay = TimeSpan.FromMilliseconds(10) };

		var processor = new BatchProcessor<string>(
			async batch =>
			{
				var currentCall = Interlocked.Increment(ref callCount);
				if (currentCall == 1)
				{
					await Task.Yield();
					throw new InvalidOperationException("Async test exception");
				}

				foreach (var item in batch)
				{
					processedItems.Add(item);
				}
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item2", CancellationToken.None).ConfigureAwait(false);

		// Wait for processing task to start and process items (CI can be extremely slow to schedule)
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
		try
		{
			while (Volatile.Read(ref callCount) < 2 && !timeout.IsCancellationRequested)
			{
				await Task.Delay(100, timeout.Token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
			// Timeout expired -- DisposeAsync will attempt to flush
		}

		await processor.DisposeAsync().ConfigureAwait(false);

		// First call throws but the processor should continue draining subsequent work.
		processedItems.Count.ShouldBeGreaterThan(0);
		callCount.ShouldBeGreaterThan(1);
	}

	[Fact]
	public async Task ProcessLargeBatchesEfficiently()
	{
		var processedItems = new ConcurrentDictionary<string, byte>();
		var options = new MicroBatchOptions { MaxBatchSize = 100, MaxBatchDelay = TimeSpan.FromSeconds(1) };
		var observedBatchSizes = new ConcurrentBag<int>();
		var totalProcessed = 0;

		var processor = new BatchProcessor<string>(
			batch =>
			{
				observedBatchSizes.Add(batch.Count);
				foreach (var item in batch)
				{
					_ = processedItems.TryAdd(item, 0);
				}

				_ = Interlocked.Add(ref totalProcessed, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Add 500 items rapidly
		var tasks = Enumerable.Range(0, 500)
			.Select(async i => await processor.AddAsync($"item{i}", CancellationToken.None).ConfigureAwait(false));

		await Task.WhenAll(tasks).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => Volatile.Read(ref totalProcessed) >= 500, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		Volatile.Read(ref totalProcessed).ShouldBe(500);
		processedItems.Count.ShouldBe(500);
		observedBatchSizes.Count.ShouldBeGreaterThan(0);
		observedBatchSizes.All(size => size > 0 && size <= options.MaxBatchSize).ShouldBeTrue();
	}

	[Fact]
	public async Task MaintainPerformanceUnderStress()
	{
		var processedCount = 0;
		// Calculate actual item count to avoid integer division rounding issues
		const int targetItemCount = 1000;
		var threadCount = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
		var itemsPerThread = targetItemCount / threadCount;
		var actualItemCount = itemsPerThread * threadCount;
		var options = new MicroBatchOptions { MaxBatchSize = 50, MaxBatchDelay = TimeSpan.FromMilliseconds(100) };

		var processor = new BatchProcessor<string>(
			batch =>
			{
				_ = Interlocked.Add(ref processedCount, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Add items from multiple threads
		var producerTasks = Enumerable.Range(0, threadCount)
			.Select(threadId => Task.Run(async () =>
			{
				for (var i = 0; i < itemsPerThread; i++)
				{
					await processor.AddAsync($"thread{threadId}-item{i}", CancellationToken.None).ConfigureAwait(false);
				}
			}));

		await Task.WhenAll(producerTasks).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => Volatile.Read(ref processedCount) >= actualItemCount, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		processedCount.ShouldBe(actualItemCount);
	}

	[Fact]
	public async Task HandleBackpressureGracefully()
	{
		var processedBatches = new ConcurrentQueue<IReadOnlyList<string>>();
		var firstBatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var releaseFirstBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var batchCount = 0;
		// Large MaxBatchDelay so batching is purely size-driven for this test: the second pair
		// (item2,item3) must form a single size-2 batch. A short delay can expire while the first
		// batch's handler is blocked (the backpressure window), splitting the second batch into two
		// partial flushes under heavy CI load and yielding 3 batches instead of 2 (flaky).
		var options = new MicroBatchOptions { MaxBatchSize = 2, MaxBatchDelay = TimeSpan.FromMinutes(5) };

		var processor = new BatchProcessor<string>(
			async batch =>
			{
				var processedBatch = batch.ToArray();
				processedBatches.Enqueue(processedBatch);
				var observedBatchCount = Interlocked.Increment(ref batchCount);
				if (observedBatchCount == 1)
				{
					_ = firstBatchStarted.TrySetResult();
					await releaseFirstBatch.Task.ConfigureAwait(false);
				}
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		await processor.AddAsync("item0", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item1", CancellationToken.None).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.AwaitSignalAsync(
			firstBatchStarted.Task,
			global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(45))).ConfigureAwait(false);

		await processor.AddAsync("item2", CancellationToken.None).ConfigureAwait(false);
		await processor.AddAsync("item3", CancellationToken.None).ConfigureAwait(false);
		_ = releaseFirstBatch.TrySetResult();
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => Volatile.Read(ref batchCount) >= 2, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		Volatile.Read(ref batchCount).ShouldBe(2);
		processedBatches.Count.ShouldBe(2);
		processedBatches.All(batch => batch.Count <= options.MaxBatchSize).ShouldBeTrue();
	}

	[Fact]
	public async Task HandleMemoryPressureScenarios()
	{
		var processedCount = 0;
		// Add many items to test memory usage
		var itemCount = 10000;
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 1000, // Large batches to test memory efficiency
			MaxBatchDelay = TimeSpan.FromMilliseconds(100),
		};

		var processor = new BatchProcessor<string>(
			batch =>
			{
				_ = Interlocked.Add(ref processedCount, batch.Count);
				// Simulate some memory allocation
				var buffer = new byte[1024];
				buffer[0] = 1; // Use the buffer to prevent optimization
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);
		var tasks = Enumerable.Range(0, itemCount)
			.Select(async i => await processor.AddAsync($"large-payload-item-{i}-with-extra-data", CancellationToken.None).ConfigureAwait(false));

		await Task.WhenAll(tasks).ConfigureAwait(false);
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(() => Volatile.Read(ref processedCount) >= itemCount, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		processedCount.ShouldBe(itemCount);

		// Force garbage collection to ensure no memory leaks
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
	}

	[Fact]
	public async Task ProcessVariableSizedBatches()
	{
		var batchSizes = new ConcurrentBag<int>();
		var totalProcessed = 0;
		var options = new MicroBatchOptions { MaxBatchSize = 20, MaxBatchDelay = TimeSpan.FromSeconds(10) };

		var processor = new BatchProcessor<string>(
			batch =>
			{
				batchSizes.Add(batch.Count);
				_ = Interlocked.Add(ref totalProcessed, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Queue more than one batch worth of items and use async disposal to flush the trailing partial batch.
		for (var i = 0; i < 32; i++)
		{
			await processor.AddAsync($"item{i}", CancellationToken.None).ConfigureAwait(false);
		}

		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => batchSizes.Count > 1, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		batchSizes.Count.ShouldBeGreaterThan(1);
		batchSizes.All(size => size <= options.MaxBatchSize).ShouldBeTrue();
		batchSizes.ShouldContain(options.MaxBatchSize);
		batchSizes.ShouldContain(size => size < options.MaxBatchSize);
		Volatile.Read(ref totalProcessed).ShouldBe(32);
	}

	[Fact]
	public async Task HandleRapidAddRemovePatterns()
	{
		const int burstCount = 5;
		const int itemsPerBurst = 15;
		const int expectedProcessedItemCount = burstCount * itemsPerBurst;

		var processedItems = new ConcurrentBag<string>();
		var totalProcessed = 0;
		var options = new MicroBatchOptions { MaxBatchSize = 10, MaxBatchDelay = TimeSpan.FromMilliseconds(100) };

		var processor = new BatchProcessor<string>(
			batch =>
			{
				foreach (var item in batch)
				{
					processedItems.Add(item);
				}

				_ = Interlocked.Add(ref totalProcessed, batch.Count);
				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Rapid bursts followed by pauses
		for (var burst = 0; burst < burstCount; burst++)
		{
			var burstTasks = Enumerable.Range(0, itemsPerBurst)
				.Select(i => processor.AddAsync($"burst{burst}-item{i}", CancellationToken.None).AsTask());

			await Task.WhenAll(burstTasks).ConfigureAwait(false);
		}

		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref totalProcessed) >= expectedProcessedItemCount, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		Volatile.Read(ref totalProcessed).ShouldBe(expectedProcessedItemCount);
		processedItems.Count.ShouldBe(expectedProcessedItemCount); // 5 bursts * 15 items each
	}

	[Fact]
	public async Task ValidateThreadSafetyUnderLoad()
	{
		var processedItems = new ConcurrentBag<string>();
		var exceptions = new ConcurrentBag<Exception>();
		var totalProcessed = 0;
		var options = new MicroBatchOptions { MaxBatchSize = 25, MaxBatchDelay = TimeSpan.FromMilliseconds(100) };

		var processor = new BatchProcessor<string>(
			batch =>
			{
				try
				{
					foreach (var item in batch)
					{
						processedItems.Add(item);
					}

					_ = Interlocked.Add(ref totalProcessed, batch.Count);

					// Simulate some processing work
					var sum = 0;
					for (var i = 0; i < 100; i++)
					{
						sum += i;
					}
				}
				catch (Exception ex)
				{
					exceptions.Add(ex);
				}

				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		var itemsPerThread = 100;
		var threadCount = Math.Min(Environment.ProcessorCount, 8);

		// Launch multiple producer threads
		var producerTasks = Enumerable.Range(0, threadCount)
			.Select(threadId => Task.Run(async () =>
			{
				try
				{
					for (var i = 0; i < itemsPerThread; i++)
					{
						await processor.AddAsync($"thread{threadId}-item{i}", CancellationToken.None).ConfigureAwait(false);

						// Occasionally add small delays to create more realistic patterns
						if (i % 10 == 0)
						{
							await Task.Yield();
						}
					}
				}
				catch (Exception ex)
				{
					exceptions.Add(ex);
				}
			}));

		await Task.WhenAll(producerTasks).ConfigureAwait(false);
		var expectedCount = threadCount * itemsPerThread;
		await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Volatile.Read(ref totalProcessed) >= expectedCount, TimeSpan.FromSeconds(120));
		await processor.DisposeAsync().ConfigureAwait(false);

		exceptions.ShouldBeEmpty();
		Volatile.Read(ref totalProcessed).ShouldBe(expectedCount);
		processedItems.Count.ShouldBe(expectedCount);

		// Verify no duplicate items (thread safety)
		var uniqueItems = processedItems.Distinct().Count();
		uniqueItems.ShouldBe(expectedCount);
	}

	/// <summary>
	/// Regression test for S699: DisposeAsync race condition.
	/// Under thread pool saturation, DisposeAsync could complete the channel before
	/// ProcessBatchesAsync started reading, causing silent item loss.
	/// The fix adds a TaskCompletionSource signal awaited by DisposeAsync.
	/// </summary>
	[Fact]
	public async Task ProcessItemsWhenDisposedImmediatelyAfterAdd()
	{
		// Arrange
		var processedItems = new ConcurrentBag<string>();
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 1,
			MaxBatchDelay = TimeSpan.FromSeconds(10),
		};

		var processor = new BatchProcessor<string>(
			batch =>
			{
				foreach (var item in batch)
				{
					processedItems.Add(item);
				}

				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Act - Add item then immediately dispose (the race condition scenario)
		await processor.AddAsync("race-condition-item", CancellationToken.None).ConfigureAwait(false);
		await processor.DisposeAsync().ConfigureAwait(false);

		// Assert - Item must be processed despite immediate disposal.
		// DisposeAsync guarantees channel drain (30s timeout + safety net, S701).
		processedItems.Count.ShouldBe(1);
		processedItems.ShouldContain("race-condition-item");
	}

	/// <summary>
	/// Regression test for S699: Multiple items added then immediate dispose.
	/// Verifies that all items queued before disposal are processed.
	/// </summary>
	[Fact]
	public async Task ProcessAllItemsWhenDisposedImmediatelyAfterMultipleAdds()
	{
		// Arrange
		var processedItems = new ConcurrentBag<string>();
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 5,
			MaxBatchDelay = TimeSpan.FromSeconds(10),
		};

		var processor = new BatchProcessor<string>(
			batch =>
			{
				foreach (var item in batch)
				{
					processedItems.Add(item);
				}

				return ValueTask.CompletedTask;
			},
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			options);

		_disposables.Add(processor);

		// Act - Add multiple items then immediately dispose
		for (var i = 0; i < 5; i++)
		{
			await processor.AddAsync($"item-{i}", CancellationToken.None).ConfigureAwait(false);
		}

		await processor.DisposeAsync().ConfigureAwait(false);

		// Assert - All items must be processed.
		// DisposeAsync guarantees channel drain (30s timeout + safety net, S701).
		processedItems.Count.ShouldBe(5);
		for (var i = 0; i < 5; i++)
		{
			processedItems.ShouldContain($"item-{i}");
		}
	}

	/// <summary>
	/// Regression test for S699: Double DisposeAsync is idempotent.
	/// Ensures the TCS signal pattern does not break idempotent disposal.
	/// </summary>
	[Fact]
	public async Task HandleDoubleDisposeAsyncGracefully()
	{
		// Arrange
		var processor = new BatchProcessor<string>(
			_ => ValueTask.CompletedTask,
			_logger, new global::Tests.Shared.Helpers.TestMeterFactory(),
			new MicroBatchOptions { MaxBatchSize = 1, MaxBatchDelay = TimeSpan.FromSeconds(1) });

		_disposables.Add(processor);

		// Act - Dispose twice; second call should be a no-op
		await processor.DisposeAsync().ConfigureAwait(false);
		await processor.DisposeAsync().ConfigureAwait(false);

		// Assert - No exception thrown (test passes if we reach here)
	}

	public async ValueTask DisposeAsync()
	{
		foreach (var disposable in _disposables)
		{
			if (disposable is not null)
			{
				await disposable.DisposeAsync().ConfigureAwait(false);
			}
		}
	}
}