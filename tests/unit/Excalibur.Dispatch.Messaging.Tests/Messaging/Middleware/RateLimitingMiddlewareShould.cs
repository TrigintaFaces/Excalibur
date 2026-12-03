// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Options.Middleware;

using FakeItEasy;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MsOptions = Microsoft.Extensions.Options.Options;

using Excalibur.Dispatch.Resilience;
namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// Unit tests for the <see cref="ThrottlingMiddleware"/> class.
/// </summary>
/// <remarks>
/// Sprint 414 - Task T414.4: ThrottlingMiddleware tests (0% → 50%+).
/// Tests rate limiting pattern implementation for resilience.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class ThrottlingMiddlewareShould : IDisposable
{
	private readonly ILogger<ThrottlingMiddleware> _logger;
	private readonly IDispatchMessage _message;
	private readonly IMessageContext _context;
	private readonly DispatchRequestDelegate _successDelegate;
	private readonly List<ThrottlingMiddleware> _middlewaresToDispose = [];

	public ThrottlingMiddlewareShould()
	{
		_logger = A.Fake<ILogger<ThrottlingMiddleware>>();
		_message = A.Fake<IDispatchMessage>();
		_context = A.Fake<IMessageContext>();

		_ = A.CallTo(() => _context.MessageId).Returns("test-message-id");
		// Set up Items and Features dictionaries for extension method support
		_ = A.CallTo(() => _context.Items).Returns(new Dictionary<string, object>());
		_ = A.CallTo(() => _context.Features).Returns(new Dictionary<Type, object>());

		_successDelegate = (msg, ctx, ct) => new ValueTask<IMessageResult>(MessageResult.Success());
	}

	public void Dispose()
	{
		foreach (var middleware in _middlewaresToDispose)
		{
			middleware.Dispose();
		}
	}

	private ThrottlingMiddleware CreateMiddleware(RateLimitingOptions options)
	{
		var middleware = new ThrottlingMiddleware(MsOptions.Create(options), _logger);
		_middlewaresToDispose.Add(middleware);
		return middleware;
	}

	#region Constructor Tests

	[Fact]
	public void ThrowArgumentNullException_WhenOptionsIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new ThrottlingMiddleware(null!, _logger));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenLoggerIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new RateLimitingOptions());

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new ThrottlingMiddleware(options, null!));
	}

	#endregion

	#region Stage Tests

	[Fact]
	public void HavePreProcessingStage()
	{
		// Arrange
		var middleware = CreateMiddleware(new RateLimitingOptions());

		// Assert
		middleware.Stage.ShouldBe(DispatchMiddlewareStage.PreProcessing);
	}

	[Fact]
	public void HaveActionAndEventApplicableMessageKinds()
	{
		// Arrange
		var middleware = CreateMiddleware(new RateLimitingOptions());

		// Assert
		middleware.ApplicableMessageKinds.ShouldBe(MessageKinds.Action | MessageKinds.Event);
	}

	#endregion

	#region InvokeAsync Parameter Validation Tests

	[Fact]
	public async Task ThrowArgumentNullException_WhenMessageIsNull()
	{
		// Arrange
		var middleware = CreateMiddleware(new RateLimitingOptions());

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(null!, _context, _successDelegate, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenContextIsNull()
	{
		// Arrange
		var middleware = CreateMiddleware(new RateLimitingOptions());

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(_message, null!, _successDelegate, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenNextDelegateIsNull()
	{
		// Arrange
		var middleware = CreateMiddleware(new RateLimitingOptions());

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(_message, _context, null!, CancellationToken.None).AsTask());
	}

	#endregion

	#region Disabled Rate Limiting Tests

	[Fact]
	public async Task PassThroughDirectly_WhenDisabled()
	{
		// Arrange
		var middleware = CreateMiddleware(new RateLimitingOptions { Enabled = false });

		// Act
		var result = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
	}

	#endregion

	#region Bypass Rate Limiting Tests

	[Fact]
	public async Task BypassRateLimiting_WhenMessageTypeIsInBypassList()
	{
		// Arrange
		var options = new RateLimitingOptions
		{
			Enabled = true,
			BypassRateLimitingForTypes = [_message.GetType().Name],
			DefaultLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.TokenBucket,
				TokenLimit = 1,
				TokensPerPeriod = 0, // No replenishment
				ReplenishmentPeriod = TimeSpan.FromHours(1)
			}
		};
		var middleware = CreateMiddleware(options);

		// Act - Should not be rate limited even with token limit of 1
		var result1 = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);
		var result2 = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);
		var result3 = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result1.Succeeded.ShouldBeTrue();
		result2.Succeeded.ShouldBeTrue();
		result3.Succeeded.ShouldBeTrue();
	}

	#endregion

	#region Rate Limit Enforcement Tests

	[Fact]
	public async Task AllowRequest_WhenWithinRateLimit()
	{
		// Arrange
		var options = new RateLimitingOptions
		{
			Enabled = true,
			DefaultLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.TokenBucket,
				TokenLimit = 100,
				TokensPerPeriod = 100,
				ReplenishmentPeriod = TimeSpan.FromSeconds(1)
			},
			GlobalLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.TokenBucket,
				TokenLimit = 1000,
				TokensPerPeriod = 1000,
				ReplenishmentPeriod = TimeSpan.FromSeconds(1)
			}
		};
		var middleware = CreateMiddleware(options);

		// Act
		var result = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task ThrowRateLimitExceededException_WhenRateLimitExceeded()
	{
		// Arrange - Use fixed window with permit limit of 1 to ensure we exceed the limit
		var options = new RateLimitingOptions
		{
			Enabled = true,
			DefaultLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.FixedWindow,
				PermitLimit = 1,
				Window = TimeSpan.FromHours(1) // Long window so permits won't replenish
			},
			GlobalLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.FixedWindow,
				PermitLimit = 1000,
				Window = TimeSpan.FromSeconds(1)
			}
		};
		var middleware = CreateMiddleware(options);

		// Act - First request succeeds
		var result1 = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);

		// Assert first request
		result1.Succeeded.ShouldBeTrue();

		// Second request should be rate limited
		_ = await Should.ThrowAsync<RateLimitExceededException>(
			middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None).AsTask());
	}

	#endregion

	#region Per-Tenant Rate Limiting Tests

	[Fact]
	public async Task UsePerTenantRateLimiting_WhenEnabled()
	{
		// Arrange - Use fixed window to avoid TokensPerPeriod validation
		var options = new RateLimitingOptions
		{
			Enabled = true,
			EnablePerTenantLimiting = true,
			DefaultLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.FixedWindow,
				PermitLimit = 1,
				Window = TimeSpan.FromHours(1)
			},
			GlobalLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.FixedWindow,
				PermitLimit = 1000,
				Window = TimeSpan.FromSeconds(1)
			}
		};
		var middleware = CreateMiddleware(options);

		// The tenant is read from the context's identity feature.
		var context1 = new MessageContext();
		context1.GetOrCreateIdentityFeature().TenantId = "tenant1";

		var context2 = new MessageContext();
		context2.GetOrCreateIdentityFeature().TenantId = "tenant2";

		// Act - First request for tenant1 succeeds
		var result1 = await middleware.InvokeAsync(_message, context1, _successDelegate, CancellationToken.None);

		// First request for tenant2 should also succeed (different tenant)
		var result2 = await middleware.InvokeAsync(_message, context2, _successDelegate, CancellationToken.None);

		// Assert
		result1.Succeeded.ShouldBeTrue();
		result2.Succeeded.ShouldBeTrue();

		// Each tenant has its own budget of one: a second message from tenant1 is refused.
		_ = await Should.ThrowAsync<RateLimitExceededException>(
			middleware.InvokeAsync(_message, context1, _successDelegate, CancellationToken.None).AsTask());
	}

	#endregion

	#region Rate Limit Algorithm Tests

	[Theory]
	[InlineData(RateLimitAlgorithm.TokenBucket)]
	[InlineData(RateLimitAlgorithm.SlidingWindow)]
	[InlineData(RateLimitAlgorithm.FixedWindow)]
	public async Task SupportDifferentAlgorithms(RateLimitAlgorithm algorithm)
	{
		// Arrange
		var options = new RateLimitingOptions
		{
			Enabled = true,
			DefaultLimit = new RateLimitOptions
			{
				Algorithm = algorithm,
				TokenLimit = 100,
				TokensPerPeriod = 100,
				ReplenishmentPeriod = TimeSpan.FromSeconds(1),
				PermitLimit = 100,
				Window = TimeSpan.FromSeconds(1),
				SegmentsPerWindow = 4
			},
			GlobalLimit = new RateLimitOptions
			{
				Algorithm = algorithm,
				TokenLimit = 1000,
				TokensPerPeriod = 1000,
				ReplenishmentPeriod = TimeSpan.FromSeconds(1),
				PermitLimit = 1000,
				Window = TimeSpan.FromSeconds(1),
				SegmentsPerWindow = 4
			}
		};
		var middleware = CreateMiddleware(options);

		// Act
		var result = await middleware.InvokeAsync(_message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
	}

	#endregion

	#region Dispose Tests

	[Fact]
	public void DisposeWithoutException()
	{
		// Arrange
		var options = new RateLimitingOptions
		{
			Enabled = true,
			DefaultLimit = new RateLimitOptions
			{
				Algorithm = RateLimitAlgorithm.TokenBucket,
				TokenLimit = 100,
				TokensPerPeriod = 100,
				ReplenishmentPeriod = TimeSpan.FromSeconds(1)
			}
		};
		var middleware = new ThrottlingMiddleware(MsOptions.Create(options), _logger);

		// Act & Assert - Should not throw
		Should.NotThrow(() => middleware.Dispose());
	}

	#endregion
}
