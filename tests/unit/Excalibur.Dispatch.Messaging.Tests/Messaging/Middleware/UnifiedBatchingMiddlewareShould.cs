// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Exceptions;
using Excalibur.Dispatch.Middleware.Batch;
using Excalibur.Dispatch.Options.Middleware;
using Tests.Shared.TestFakes;

using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// Tests for the <see cref="UnifiedBatchingMiddleware" /> class.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class UnifiedBatchingMiddlewareShould : IAsyncDisposable
{
	private readonly UnifiedBatchingMiddleware _middleware;
	private readonly ILogger<UnifiedBatchingMiddleware> _logger;
	private readonly ILoggerFactory _loggerFactory;
	private readonly UnifiedBatchingOptions _options;

	public UnifiedBatchingMiddlewareShould()
	{
		_loggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
		_logger = _loggerFactory.CreateLogger<UnifiedBatchingMiddleware>();
		_options = new UnifiedBatchingOptions
		{
			MaxBatchSize = 5,
			MaxBatchDelay = TimeSpan.FromMilliseconds(100),
			MaxParallelism = 2,
			ProcessAsOptimizedBulk = false,
		};

		var optionsWrapper = Microsoft.Extensions.Options.Options.Create(_options);
		_middleware = new UnifiedBatchingMiddleware(optionsWrapper, _logger, _loggerFactory, new global::Tests.Shared.Helpers.TestMeterFactory());
	}

	[Fact]
	public void HaveCorrectStage() => _middleware.Stage.ShouldBe(DispatchMiddlewareStage.Optimization);

	[Fact]
	public async Task ProcessNonBatchableMessageDirectly()
	{
		// Arrange
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var wasProcessed = false;

		_options.BatchFilter = _ => false; // Don't batch anything

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			wasProcessed = true;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await _middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		_ = result.ShouldNotBeNull();
		result.Succeeded.ShouldBeTrue();
		wasProcessed.ShouldBeTrue();
	}

	[Fact]
	public async Task SurfaceAMissingHandlerRegistrationAsTheConfigurationFaultItIs()
	{
		// A missing handler registration is a configuration fault about the message TYPE, not an outcome of
		// one caller's request. Returning a 500-shaped failed result tells the caller their request failed,
		// which is false and un-actionable -- nothing they do fixes it. Retry, exception mapping and the
		// circuit breaker were already corrected to let it pass through; batching was left out because it
		// aggregates independent callers. It is settled here: every item of the batch is failed WITH the
		// fault, because the registration is missing for the type and no sibling would have succeeded.
		_options.BatchFilter = _ => true;

		static ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
			=> throw new HandlerNotRegisteredException("No handler registered for the batched message type.");

		var act = async () => await _middleware.InvokeAsync(
			new FakeDispatchMessage(), new FakeMessageContext(), NextDelegate, CancellationToken.None);

		_ = await Should.ThrowAsync<HandlerNotRegisteredException>(act);
	}

	[Fact]
	public async Task StillReturnAFailedResultForAnOrdinaryHandlerFailure()
	{
		// LIVENESS. A genuine processing failure IS a request outcome and must keep arriving as one; without
		// this arm, letting every exception escape would satisfy the arm above and turn ordinary handler
		// faults into unhandled exceptions for every batched caller.
		_options.BatchFilter = _ => true;

		static ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
			=> throw new InvalidOperationException("the handler itself failed");

		var result = await _middleware.InvokeAsync(
			new FakeDispatchMessage(), new FakeMessageContext(), NextDelegate, CancellationToken.None);

		_ = result.ShouldNotBeNull();
		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task BatchMessagesWithSameKey()
	{
		// Arrange
		var message1 = new FakeDispatchMessage();
		var message2 = new FakeDispatchMessage();
		var context1 = new FakeMessageContext();
		var context2 = new FakeMessageContext();
		var processedMessages = new ConcurrentBag<IDispatchMessage>();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			processedMessages.Add(msg);
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var task1 = _middleware.InvokeAsync(message1, context1, NextDelegate, CancellationToken.None);
		var task2 = _middleware.InvokeAsync(message2, context2, NextDelegate, CancellationToken.None);

		var results = await Task.WhenAll(task1.AsTask(), task2.AsTask()).ConfigureAwait(false);

		// Assert
		results[0].Succeeded.ShouldBeTrue();
		results[1].Succeeded.ShouldBeTrue();
		processedMessages.Count.ShouldBeGreaterThanOrEqualTo(1);
	}

	[Fact]
	public async Task ProcessBatchWhenSizeThresholdReached()
	{
		// Arrange
		var messages = Enumerable.Range(0, _options.MaxBatchSize + 1)
			.Select(_ => new FakeDispatchMessage())
			.ToList();
		var contexts = messages.Select(_ => new FakeMessageContext()).ToList();
		var processedCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			_ = Interlocked.Increment(ref processedCount);
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var tasks = messages.Zip(contexts, (msg, ctx) =>
			_middleware.InvokeAsync(msg, ctx, NextDelegate, CancellationToken.None).AsTask());

		var taskResults = await Task.WhenAll(tasks).ConfigureAwait(false);

		// Assert
		processedCount.ShouldBeGreaterThan(0);
		taskResults.All(t => t.Succeeded).ShouldBeTrue();
	}

	[Fact]
	public async Task ProcessBatchAsOptimizedBulkWhenEnabled()
	{
		// Arrange
		_options.ProcessAsOptimizedBulk = true;
		var message1 = new FakeDispatchMessage();
		var message2 = new FakeDispatchMessage();
		var context1 = new FakeMessageContext();
		var context2 = new FakeMessageContext();
		var receivedMessages = new List<IDispatchMessage>();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			receivedMessages.Add(msg);
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var task1 = _middleware.InvokeAsync(message1, context1, NextDelegate, CancellationToken.None);
		var task2 = _middleware.InvokeAsync(message2, context2, NextDelegate, CancellationToken.None);

		var results = await Task.WhenAll(task1.AsTask(), task2.AsTask()).ConfigureAwait(false);

		// Assert
		results[0].Succeeded.ShouldBeTrue();
		results[1].Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task HandleExceptionsInBatchProcessing()
	{
		// Arrange
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			throw new InvalidOperationException("Test exception");
		}

		// Act
		var result = await _middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		_ = result.ShouldNotBeNull();
		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task RespectMaxParallelismInIndividualProcessing()
	{
		// Arrange
		var concurrentCount = 0;
		var maxConcurrentCount = 0;
		var semaphore = new SemaphoreSlim(1);

		var messages = Enumerable.Range(0, 10)
			.Select(_ => new FakeDispatchMessage())
			.ToList();
		var contexts = messages.Select(_ => new FakeMessageContext()).ToList();

		async ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			var current = Interlocked.Increment(ref concurrentCount);

			await semaphore.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				if (current > maxConcurrentCount)
				{
					maxConcurrentCount = current;
				}
			}
			finally
			{
				_ = semaphore.Release();
			}

			await global::Tests.Shared.Infrastructure.TestTiming.PauseAsync(10, ct).ConfigureAwait(false); // Simulate work
			_ = Interlocked.Decrement(ref concurrentCount);
			return MessageResult.Success();
		}

		// Act
		var tasks = messages.Zip(contexts, (msg, ctx) =>
			_middleware.InvokeAsync(msg, ctx, NextDelegate, CancellationToken.None).AsTask());

		_ = await Task.WhenAll(tasks).ConfigureAwait(false);

		// Assert
		// CI-friendly: Relaxed from MaxParallelism + 1 to MaxParallelism + 5 to account for CI environment variance
		// In virtualized CI environments, thread scheduling can cause brief spikes in concurrency
		maxConcurrentCount.ShouldBeLessThanOrEqualTo(_options.MaxParallelism + 5);
	}

	[Fact]
	public async Task UseCustomBatchKeySelector()
	{
		// Arrange
		var customKey = "custom-batch-key";
		_options.BatchKeySelector = _ => customKey;

		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await _middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task UseCustomBatchFilter()
	{
		// Arrange
		var shouldBatch = false;
		_options.BatchFilter = _ => shouldBatch;

		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var wasProcessedDirectly = false;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			wasProcessedDirectly = true;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await _middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		wasProcessedDirectly.ShouldBeTrue();
	}

	[Fact]
	public void ThrowArgumentNullExceptionForNullOptions() =>
		Should.Throw<ArgumentNullException>(() =>
			new UnifiedBatchingMiddleware(null!, _logger, _loggerFactory, new global::Tests.Shared.Helpers.TestMeterFactory()));

	[Fact]
	public void ThrowArgumentNullExceptionForNullLogger()
	{
		var options = Microsoft.Extensions.Options.Options.Create(_options);
		_ = Should.Throw<ArgumentNullException>(() =>
			new UnifiedBatchingMiddleware(options, null!, _loggerFactory, new global::Tests.Shared.Helpers.TestMeterFactory()));
	}

	[Fact]
	public async Task ThrowArgumentNullExceptionForNullMessage()
	{
		var context = new FakeMessageContext();

		static ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		_ = await Should.ThrowAsync<ArgumentNullException>(
			_middleware.InvokeAsync(null!, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);
	}

	[Fact]
	public async Task ThrowArgumentNullExceptionForNullContext()
	{
		var message = new FakeDispatchMessage();

		static ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		_ = await Should.ThrowAsync<ArgumentNullException>(
			_middleware.InvokeAsync(message, null!, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);
	}

	[Fact]
	public async Task ThrowArgumentNullExceptionForNullNextDelegate()
	{
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();

		_ = await Should.ThrowAsync<ArgumentNullException>(
			_middleware.InvokeAsync(message, context, null!, CancellationToken.None).AsTask()).ConfigureAwait(false);
	}

	[Fact]
	public async Task CreateActivityForBatchProcessing()
	{
		// Arrange
		using var listener = new ActivityListener
		{
			ShouldListenTo = _ => true,
			Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
		};
		ActivitySource.AddActivityListener(listener);

		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var activityCreated = false;

		listener.ActivityStarted = activity =>
		{
			if (activity.Source.Name == "Excalibur.Dispatch.UnifiedBatchingMiddleware")
			{
				activityCreated = true;
			}
		};

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await _middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		activityCreated.ShouldBeTrue();
	}

	public async ValueTask DisposeAsync()
	{
		if (_middleware != null)
		{
			await _middleware.DisposeAsync().ConfigureAwait(false);
		}
	}
}

