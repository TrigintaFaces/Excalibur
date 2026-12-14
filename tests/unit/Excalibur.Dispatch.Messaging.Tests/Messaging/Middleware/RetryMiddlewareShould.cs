// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Telemetry;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Options.Resilience;
using Tests.Shared.TestFakes;

using Microsoft.Extensions.Logging.Abstractions;

using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// Tests for the <see cref="RetryMiddleware" /> class.
/// </summary>
[Collection("Performance Tests")]
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class RetryMiddlewareShould
{
	private readonly ILogger<RetryMiddleware> _logger;

	public RetryMiddlewareShould()
	{
		_logger = NullLoggerFactory.Instance.CreateLogger<RetryMiddleware>();
	}

	private RetryMiddleware CreateMiddleware(RetryOptions options)
	{
		return new RetryMiddleware(Microsoft.Extensions.Options.Options.Create(options), NullTelemetrySanitizer.Instance, _logger);
	}

	#region Default Configuration Tests

	[Fact]
	public void HaveCorrectStage()
	{
		// Arrange
		var options = new RetryOptions();
		var middleware = CreateMiddleware(options);

		// Assert
		middleware.Stage.ShouldBe(DispatchMiddlewareStage.ErrorHandling);
	}

	[Fact]
	public void HaveDefaultMaxAttemptsOfThree()
	{
		// Arrange
		var options = new RetryOptions();

		// Assert
		options.MaxRetryAttempts.ShouldBe(3);
	}

	[Fact]
	public void HaveDefaultBaseDelayOfOneSecond()
	{
		// Arrange
		var options = new RetryOptions();

		// Assert
		options.BaseDelay.ShouldBe(TimeSpan.FromSeconds(1));
	}

	#endregion Default Configuration Tests

	#region Fixed Delay Strategy Tests

	[Fact]
	public async Task UseFixedDelayBetweenRetries()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(10),
			BackoffStrategy = BackoffStrategy.Constant,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		using var cts = new CancellationTokenSource();
		var attemptCount = 0;
		var timestamps = new List<DateTime>();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			timestamps.Add(DateTime.UtcNow);
			if (attemptCount < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test failure", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(3);
	}

	[Fact]
	public async Task NotDelayAfterSuccessOnFirstAttempt()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromSeconds(10),
			BackoffStrategy = BackoffStrategy.Constant,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;
		using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(15));

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(1);
	}

	[Fact]
	public async Task ReturnSuccessImmediatelyOnFirstAttempt()
	{
		// Arrange
		var options = new RetryOptions { MaxRetryAttempts = 5 };
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(1);
	}

	[Fact]
	public async Task RespectFixedDelayConfiguration()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 2,
			BaseDelay = TimeSpan.FromMilliseconds(50),
			BackoffStrategy = BackoffStrategy.Constant,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var stopwatch = Stopwatch.StartNew();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 2)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);
		stopwatch.Stop();

		// Assert
		result.Succeeded.ShouldBeTrue();
		stopwatch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(40); // Some tolerance
	}

	#endregion Fixed Delay Strategy Tests

	#region Linear Delay Strategy Tests

	[Fact]
	public async Task UseLinearDelayIncrease()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(10),
			BackoffStrategy = BackoffStrategy.Linear,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(3);
	}

	[Fact]
	public async Task ApplyLinearBackoffCorrectly()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(20),
			BackoffStrategy = BackoffStrategy.Linear,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var stopwatch = Stopwatch.StartNew();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);
		stopwatch.Stop();

		// Assert - Linear: delay1 = 20ms * 1, delay2 = 20ms * 2 = total ~60ms
		result.Succeeded.ShouldBeTrue();
		stopwatch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(50);
	}

	[Fact]
	public void SupportLinearBackoffStrategy()
	{
		// Arrange
		var options = new RetryOptions
		{
			BackoffStrategy = BackoffStrategy.Linear,
		};

		// Assert
		options.BackoffStrategy.ShouldBe(BackoffStrategy.Linear);
	}

	#endregion Linear Delay Strategy Tests

	#region Exponential Delay Strategy Tests

	[Fact]
	public void UseExponentialBackoffByDefault()
	{
		// Arrange
		var options = new RetryOptions();

		// Assert
		options.BackoffStrategy.ShouldBe(BackoffStrategy.Exponential);
	}

	[Fact]
	public async Task ApplyExponentialBackoffCorrectly()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(10),
			BackoffStrategy = BackoffStrategy.Exponential,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var stopwatch = Stopwatch.StartNew();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);
		stopwatch.Stop();

		// Assert - Exponential: delay1 = 10ms * 2^0, delay2 = 10ms * 2^1 = total ~30ms
		result.Succeeded.ShouldBeTrue();
		stopwatch.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(20);
	}

	[Fact]
	public async Task DoubleDelayOnEachExponentialRetry()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 4,
			BaseDelay = TimeSpan.FromMilliseconds(5),
			BackoffStrategy = BackoffStrategy.Exponential,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 4)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(4);
	}

	[Fact]
	public async Task RetryOnFailedResult()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 2,
			BaseDelay = TimeSpan.FromMilliseconds(1),
			BackoffStrategy = BackoffStrategy.Exponential,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeFalse();
		// MaxRetryAttempts is retries AFTER the first (Excalibur_Dispatch-nrxme3): 2 retries + 1 initial = 3.
		attemptCount.ShouldBe(3);
	}

	#endregion Exponential Delay Strategy Tests

	#region Exponential With Jitter Strategy Tests

	[Fact]
	public async Task ApplyJitterToExponentialBackoff()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(10),
			BackoffStrategy = BackoffStrategy.Exponential,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(3);
	}



	#endregion Exponential With Jitter Strategy Tests

	#region Max Delay Capping Tests

	[Fact]
	public void HaveDefaultMaxDelayOfThirtySeconds()
	{
		// Arrange
		var options = new RetryOptions();

		// Assert
		options.MaxDelay.ShouldBe(TimeSpan.FromSeconds(30));
	}

	[Fact]
	public async Task CapDelayAtMaxDelay()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromSeconds(30),
			MaxDelay = TimeSpan.FromMilliseconds(50),
			BackoffStrategy = BackoffStrategy.Exponential,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;
		using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(15));

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, cancellationSource.Token).ConfigureAwait(false);

		// Assert - with 30s exponential base delay and 15s cancellation, the call only completes
		// if per-attempt delay is properly capped to MaxDelay.
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(3);
	}

	#endregion Max Delay Capping Tests

	#region Max Retries Limit Tests

	[Fact]
	public async Task StopRetryingAfterMaxAttempts()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeFalse();
		// MaxRetryAttempts is retries AFTER the first (Excalibur_Dispatch-nrxme3): 3 retries + 1 initial = 4.
		attemptCount.ShouldBe(4);
	}

	[Fact]
	public async Task PropagateTheOriginalFaultRatherThanRestatingIt()
	{
		// Arrange — InvalidOperationException is in the default non-retryable floor, so this is declined
		// after one attempt rather than exhausted. Either way the fault reaches the caller as itself.
		var options = new RetryOptions
		{
			MaxRetryAttempts = 2,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			throw new InvalidOperationException("Test exception");
		}

		// Act
		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		// Assert — the consumer's own exception, not a retry-shaped substitute their mapper cannot match.
		thrown.Message.ShouldBe("Test exception");
	}

	[Fact]
	public async Task RespectSingleAttemptConfiguration()
	{
		// Arrange
		// MaxRetryAttempts is retries AFTER the first (Excalibur_Dispatch-nrxme3): 0 retries + 1
		// initial = 1 total attempt, matching this test's name. (Before the fix, 1 meant 1 TOTAL try;
		// under the corrected semantics that value now means 2 tries, so the "single attempt" case
		// moved to 0.)
		var options = new RetryOptions
		{
			MaxRetryAttempts = 0,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeFalse();
		attemptCount.ShouldBe(1);
	}

	#endregion Max Retries Limit Tests

	#region Exception Filtering - Retryable Tests

	[Fact]
	public async Task RetrySpecificExceptionTypes()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		_ = options.RetryableExceptions.Add(typeof(TimeoutException));
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 3)
			{
				throw new TimeoutException("Test timeout");
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(3);
	}

	[Fact]
	public async Task NotRetryNonConfiguredExceptionsWhenRetryableListIsSet()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		_ = options.RetryableExceptions.Add(typeof(TimeoutException));
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			throw new IOException("Test IO exception");
		}

		// Act — declining to retry propagates the original fault rather than restating it as a result.
		_ = await Should.ThrowAsync<IOException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		// Assert
		attemptCount.ShouldBe(1);
	}

	[Fact]
	public async Task RetryMultipleExceptionTypes()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 4,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		_ = options.RetryableExceptions.Add(typeof(TimeoutException));
		_ = options.RetryableExceptions.Add(typeof(IOException));
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount == 1)
			{
				throw new TimeoutException("Test timeout");
			}
			if (attemptCount == 2)
			{
				throw new IOException("Test IO");
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(3);
	}

	#endregion Exception Filtering - Retryable Tests

	#region Exception Filtering - Non-Retryable Tests

	[Fact]
	public async Task NotRetryArgumentException()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			throw new ArgumentException("Test argument exception");
		}

		// Act — declining to retry propagates the original fault rather than restating it as a result.
		_ = await Should.ThrowAsync<ArgumentException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		// Assert
		attemptCount.ShouldBe(1);
	}

	[Fact]
	public async Task NotRetryArgumentNullException()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			throw new ArgumentNullException("param", "Test null exception");
		}

		// Act — declining to retry propagates the original fault rather than restating it as a result.
		_ = await Should.ThrowAsync<ArgumentNullException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		// Assert
		attemptCount.ShouldBe(1);
	}

	[Fact]
	public async Task NotRetryCustomNonRetryableException()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		_ = options.NonRetryableExceptions.Add(typeof(NotSupportedException));
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			throw new NotSupportedException("Test not supported");
		}

		// Act — declining to retry propagates the original fault rather than restating it as a result.
		_ = await Should.ThrowAsync<NotSupportedException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		// Assert
		attemptCount.ShouldBe(1);
	}

	#endregion Exception Filtering - Non-Retryable Tests

	#region Cancellation Support Tests

	[Fact]
	public async Task ThrowOperationCanceledWhenCancellationRequested()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 5,
			BaseDelay = TimeSpan.FromSeconds(10),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		using var cts = new CancellationTokenSource();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			cts.Cancel();
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
		}

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(async () =>
			await middleware.InvokeAsync(message, context, NextDelegate, cts.Token).ConfigureAwait(false)).ConfigureAwait(false);
		attemptCount.ShouldBe(1);
	}

	[Fact]
	public async Task RespectAlreadyCancelledToken()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(100),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		using var cts = new CancellationTokenSource();
		cts.Cancel();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			ct.ThrowIfCancellationRequested();
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Test", Status = 500 }));
		}

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(async () =>
			await middleware.InvokeAsync(message, context, NextDelegate, cts.Token).ConfigureAwait(false)).ConfigureAwait(false);
	}

	#endregion Cancellation Support Tests

	#region Null Argument Validation Tests

	[Fact]
	public void ThrowArgumentNullException_WhenOptionsIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new RetryMiddleware(null!, NullTelemetrySanitizer.Instance, _logger));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenLoggerIsNull()
	{
		// Arrange
		var options = Microsoft.Extensions.Options.Options.Create(new RetryOptions());

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new RetryMiddleware(options, NullTelemetrySanitizer.Instance, null!));
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenMessageIsNull()
	{
		// Arrange
		var options = new RetryOptions();
		var middleware = CreateMiddleware(options);
		var context = new FakeMessageContext();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
			=> new ValueTask<IMessageResult>(MessageResult.Success());

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(null!, context, NextDelegate, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenContextIsNull()
	{
		// Arrange
		var options = new RetryOptions();
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
			=> new ValueTask<IMessageResult>(MessageResult.Success());

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(message, null!, NextDelegate, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenNextDelegateIsNull()
	{
		// Arrange
		var options = new RetryOptions();
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(message, context, null!, CancellationToken.None).AsTask());
	}

	#endregion Null Argument Validation Tests

	#region Non-Retryable Exception Tests (Default Behavior)

	[Fact]
	public async Task NotRetryInvalidOperationException()
	{
		// Arrange - InvalidOperationException is non-retryable by default
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			throw new InvalidOperationException("Test invalid operation");
		}

		// Act — declining to retry propagates the original fault rather than restating it as a result.
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		// Assert
		attemptCount.ShouldBe(1);
	}

	#endregion Non-Retryable Exception Tests (Default Behavior)

	#region Result-Based Retry Tests

	[Fact]
	public async Task NotRetrySuccessfulResult()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 5,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(1); // Should not retry successful results
	}

	[Fact]
	public async Task RetryFailedResultUntilSuccess()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 5,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount < 4)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
				{
					Type = "Error",
					Title = $"Failure {attemptCount}",
					Status = 500,
				}));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(4);
	}

	#endregion Result-Based Retry Tests

	#region Mixed Exception and Result Failure Tests

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task ReturnExactFinalFailedResultAfterEarlierRetryableException()
	{
		var options = new RetryOptions
		{
			MaxRetryAttempts = 1,
			BaseDelay = TimeSpan.FromMilliseconds(1),
			BackoffStrategy = BackoffStrategy.Constant,
			UseJitter = false,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var finalResult = MessageResult.Failed(new MessageProblemDetails
		{
			Type = "Error",
			Title = "Final failed result",
			Status = 503,
		});
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount == 1)
			{
				throw new TimeoutException("Earlier exception");
			}

			return new ValueTask<IMessageResult>(finalResult);
		}

		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		result.ShouldBeSameAs(finalResult);
		attemptCount.ShouldBe(2);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task RethrowExactFinalExceptionAfterEarlierFailedResult()
	{
		var options = new RetryOptions
		{
			MaxRetryAttempts = 1,
			BaseDelay = TimeSpan.FromMilliseconds(1),
			BackoffStrategy = BackoffStrategy.Constant,
			UseJitter = false,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var finalException = new TimeoutException("Final exception");
		var earlierResult = MessageResult.Failed(new MessageProblemDetails
		{
			Type = "Error",
			Title = "Earlier failed result",
			Status = 503,
		});
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount == 1)
			{
				return new ValueTask<IMessageResult>(earlierResult);
			}

			throw finalException;
		}

		var exception = await Should.ThrowAsync<TimeoutException>(
			() => middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).AsTask()).ConfigureAwait(false);

		exception.ShouldBeSameAs(finalException);
		attemptCount.ShouldBe(2);
	}

	[Fact]
	public async Task HandleMixedExceptionsAndFailedResults()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 5,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount == 1)
			{
				throw new TimeoutException("First exception");
			}
			if (attemptCount == 2)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
				{
					Type = "Error",
					Title = "Failed result",
					Status = 500,
				}));
			}
			if (attemptCount == 3)
			{
				throw new IOException("Third exception");
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(4);
	}

	#endregion Mixed Exception and Result Failure Tests

	#region Context and Message Preservation Tests

	[Fact]
	public async Task PassSameMessageToAllRetryAttempts()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var capturedMessages = new List<IDispatchMessage>();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			capturedMessages.Add(msg);
			if (capturedMessages.Count < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
				{
					Type = "Error",
					Title = "Test",
					Status = 500,
				}));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		_ = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		capturedMessages.Count.ShouldBe(3);
		capturedMessages.ShouldAllBe(m => ReferenceEquals(m, message));
	}

	[Fact]
	public async Task PassSameContextToAllRetryAttempts()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var capturedContexts = new List<IMessageContext>();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			capturedContexts.Add(ctx);
			if (capturedContexts.Count < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
				{
					Type = "Error",
					Title = "Test",
					Status = 500,
				}));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		_ = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		capturedContexts.Count.ShouldBe(3);
		capturedContexts.ShouldAllBe(c => ReferenceEquals(c, context));
	}

	[Fact]
	public async Task PassCancellationTokenToAllRetryAttempts()
	{
		// Arrange
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		using var cts = new CancellationTokenSource();
		var capturedTokens = new List<CancellationToken>();

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			capturedTokens.Add(ct);
			if (capturedTokens.Count < 3)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
				{
					Type = "Error",
					Title = "Test",
					Status = 500,
				}));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		_ = await middleware.InvokeAsync(message, context, NextDelegate, cts.Token).ConfigureAwait(false);

		// Assert
		capturedTokens.Count.ShouldBe(3);
		capturedTokens.ShouldAllBe(t => t == cts.Token);
	}

	#endregion Context and Message Preservation Tests

	#region Logging Verification Tests

	[Fact]
	public async Task LogSuccessOnSubsequentAttempt()
	{
		// Arrange - Verifies the LogMessageSucceeded path when attempt > 1
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext { MessageId = "test-log-123" };
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			if (attemptCount == 1)
			{
				return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails
				{
					Type = "Error",
					Title = "Test",
					Status = 500,
				}));
			}
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}

		// Act
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue();
		attemptCount.ShouldBe(2); // Exercises the success logging on attempt > 1
	}

	#endregion Logging Verification Tests

	#region S-C1 Result-Status Classification Locks (l9htms — author≠impl)

	[Fact]
	public async Task NotRetryFailedResult_WhenStatusIsUnclassified()
	{
		// S-C1 (l9htms) LOAD-BEARING lock (SA 15534): a Failed result carrying NO transient Status must NOT
		// be retried — the Microsoft/Polly allowlist-transient contract. RED on the pre-fix retry-all
		// behavior (which invoked the delegate MaxAttempts times). The 17 mechanics tests now carry
		// Status=500, so the unclassified→no-retry contract must be pinned POSITIVELY here, not by absence.
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
			BackoffStrategy = BackoffStrategy.Constant,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			// No Status → unclassified failure.
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Unclassified" }));
		}

		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		result.Succeeded.ShouldBeFalse();
		attemptCount.ShouldBe(1, "an unclassified failure (null Status) must not be retried (S-C1 allowlist-transient)");
	}

	[Theory]
	[InlineData(500, 4)] // transient (5xx) → retried to exhaustion (1 initial + MaxRetryAttempts retries)
	[InlineData(503, 4)] // transient (5xx)
	[InlineData(408, 4)] // transient (Request Timeout)
	[InlineData(429, 4)] // transient (Too Many Requests)
	[InlineData(400, 1)] // permanent (4xx) → invoked once, no retry
	[InlineData(403, 1)] // permanent (Forbidden)
	[InlineData(404, 1)] // permanent (Not Found)
	public async Task ClassifyResultStatus_RetryTransientNotPermanent(int status, int expectedAttempts)
	{
		// S-C1 (l9htms): retryable = 5xx OR 408 OR 429; permanent = every other 4xx (invoked exactly once).
		// RED on pre-fix retry-all (every status reached MaxRetryAttempts). The exception path is intentionally
		// NOT exercised — that seam (ShouldRetryException) is untouched by l9htms.
		var options = new RetryOptions
		{
			MaxRetryAttempts = 3,
			BaseDelay = TimeSpan.FromMilliseconds(1),
			BackoffStrategy = BackoffStrategy.Constant,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Classified", Status = status }));
		}

		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		result.Succeeded.ShouldBeFalse();
		attemptCount.ShouldBe(expectedAttempts);
	}

	#endregion S-C1 Result-Status Classification Locks

	#region S-C2 Delay-Overflow Cap Lock (0hj15f — author≠impl)

	[Fact]
	public async Task NotThrowAndCapDelay_WhenExponentialBackoffWouldOverflow()
	{
		// S-C2 (0hj15f): exponential growth can drive the computed delay past TimeSpan.MaxValue (overflow /
		// non-finite) BEFORE any cap is applied. Each backoff calculator must compute the delay as a double
		// and Math.Min it against MaxDelay BEFORE TimeSpan.FromMilliseconds, so InvokeAsync never throws
		// OverflowException. This arm binds the BEHAVIOUR at the middleware boundary rather than any one
		// clamping helper, so it stays correct however the calculators are factored — the earlier comment
		// here named a single private funnel in RetryMiddleware that the retry loop did not actually call.
		// RED on pre-fix (FromMilliseconds(base*2^n) throws). BaseDelay (5e14 ms) is a VALID
		// TimeSpan (< TimeSpan.MaxValue.TotalMilliseconds ≈ 9.22e14) whose *2 (1e15) overflows the TimeSpan
		// range — exactly the unclamped path. MaxDelay is tiny (1ms) so the clamped retries run fast.
		var options = new RetryOptions
		{
			MaxRetryAttempts = 4,
			BaseDelay = TimeSpan.FromMilliseconds(5e14), // valid TimeSpan; base*2 = 1e15 > TimeSpan.MaxValue.TotalMilliseconds (~9.22e14)
			MaxDelay = TimeSpan.FromMilliseconds(1),
			BackoffStrategy = BackoffStrategy.Exponential,
			UseJitter = false,
		};
		var middleware = CreateMiddleware(options);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		var attemptCount = 0;

		ValueTask<IMessageResult> NextDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
		{
			attemptCount++;
			return new ValueTask<IMessageResult>(MessageResult.Failed(new MessageProblemDetails { Type = "Error", Title = "Transient", Status = 500 }));
		}

		// Must complete without OverflowException; the clamped delay keeps the run fast.
		var result = await middleware.InvokeAsync(message, context, NextDelegate, CancellationToken.None).ConfigureAwait(false);

		result.Succeeded.ShouldBeFalse();
		// MaxRetryAttempts is retries AFTER the first (Excalibur_Dispatch-nrxme3): 4 retries + 1 initial
		// = 5. Transient → retried to exhaustion, every delay clamped to MaxDelay.
		attemptCount.ShouldBe(5);
	}

	#endregion S-C2 Delay-Overflow Cap Lock
}
