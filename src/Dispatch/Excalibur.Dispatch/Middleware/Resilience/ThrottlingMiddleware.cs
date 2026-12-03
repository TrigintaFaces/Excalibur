// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Threading.RateLimiting;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Options.Middleware;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Excalibur.Dispatch.Resilience;
namespace Excalibur.Dispatch.Middleware.Resilience;

/// <summary>
/// Middleware that implements throughput throttling to protect the system from excessive message processing and prevent resource exhaustion.
/// </summary>
/// <remarks>
/// <para>
/// This middleware provides system-level throughput protection using per-message-type, per-tenant,
/// and global rate limiting with multiple algorithms (token bucket, sliding window, fixed window, concurrency).
/// </para>
/// <para>
/// Every throttled message takes exactly one permit from its own partition and one from the global limiter.
/// A partition is the message type, and additionally the tenant when per-tenant limiting is enabled and the
/// context carries one, so each tenant has a separate budget for each message type and that budget is the
/// one configured for the type, whichever message arrives first. Partitions are held by a
/// <see cref="PartitionedRateLimiter{TResource}" />: one is created on first use and released once it has been
/// idle with its full budget, so the number of distinct tenants does not grow the limiter set without bound.
/// </para>
/// <para>
/// To charge by another identity -- user, API key, client IP, or a key of your own -- set
/// <see cref="RateLimitingOptions.PartitionKeySelector" /> (see <see cref="RateLimitPartitionKeys" />); a selected
/// partition is then the whole key, with its limit from <see cref="RateLimitingOptions.PartitionLimits" />.
/// </para>
/// </remarks>
[AppliesTo(MessageKinds.Action | MessageKinds.Event)]
public sealed partial class ThrottlingMiddleware : IDispatchMiddleware, IAsyncDisposable, IDisposable
{
	private readonly RateLimitingOptions _options;
	private readonly ILogger<ThrottlingMiddleware> _logger;
	private readonly PartitionedRateLimiter<ThrottleKey> _partitionLimiter;
	private readonly PartitionedRateLimiter<ThrottleKey> _globalLimiter;

	/// <summary>
	/// The partition limiter chained with the global one: a permit from each, or neither.
	/// </summary>
	private readonly PartitionedRateLimiter<ThrottleKey> _limiter;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="ThrottlingMiddleware" /> class.
	/// </summary>
	public ThrottlingMiddleware(
		IOptions<RateLimitingOptions> options,
		ILogger<ThrottlingMiddleware> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_logger = logger;

		// The limiter factories are created once here so that resolving a partition allocates nothing per message.
		Func<ThrottleKey, RateLimiter> createPartitionLimiter = CreatePartitionLimiter;
		Func<int, RateLimiter> createGlobalLimiter = _ => CreateRateLimiter(_options.GlobalLimit);

		_partitionLimiter = PartitionedRateLimiter.Create<ThrottleKey, ThrottleKey>(
			key => RateLimitPartition.Get(key, createPartitionLimiter));
		_globalLimiter = PartitionedRateLimiter.Create<ThrottleKey, int>(
			_ => RateLimitPartition.Get(0, createGlobalLimiter));
		_limiter = PartitionedRateLimiter.CreateChained(_partitionLimiter, _globalLimiter);
	}

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.Action | MessageKinds.Event;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		if (!_options.Enabled)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		if (BypassesRateLimiting(message))
		{
			LogBypassesRateLimiting(message.GetType().Name);
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var key = SelectKey(message, context);

		// Read-only: this activity belongs to the caller. Disposing it would call Stop(),
		// ending the caller's span here and reparenting everything downstream.
		var activity = Activity.Current;
		if (activity is not null)
		{
			_ = activity.SetTag("ratelimit.key", key.ToString());
			_ = activity.SetTag("ratelimit.message_type", message.GetType().Name);
		}

		using var lease = await _limiter.AcquireAsync(key, 1, cancellationToken).ConfigureAwait(false);

		if (!lease.IsAcquired)
		{
			var rateLimiterKey = key.ToString();
			var retryAfter = GetRetryAfter(lease);

			LogRateLimitExceeded(rateLimiterKey, message.GetType().Name);
			_ = activity?.SetTag("ratelimit.exceeded", value: true);

			context.SetItem("RateLimit.Exceeded", value: true);
			context.SetItem("RateLimit.RetryAfter", retryAfter);

			throw new RateLimitExceededException(
				$"Rate limit exceeded for {rateLimiterKey}. Retry after {retryAfter}")
			{
				RetryAfter = retryAfter,
				RateLimiterKey = rateLimiterKey,
			};
		}

		_ = activity?.SetTag("ratelimit.exceeded", value: false);

		// Guarded so the key is only rendered to a string when something will read it.
		if (_logger.IsEnabled(LogLevel.Debug))
		{
			LogRateLimitLeaseAcquired(key.ToString(), message.GetType().Name);
		}

		return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Disposes all rate limiters synchronously.
	/// </summary>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		// The chained limiter does not own the two it chains, so each is released here.
		_limiter.Dispose();
		_partitionLimiter.Dispose();
		_globalLimiter.Dispose();
	}

	/// <summary>
	/// Disposes all rate limiters asynchronously.
	/// </summary>
	public ValueTask DisposeAsync()
	{
		Dispose();
		return ValueTask.CompletedTask;
	}

	private static TimeSpan? GetRetryAfter(RateLimitLease lease) =>
		lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : TimeSpan.FromSeconds(1);

	private static RateLimiter CreateRateLimiter(RateLimitOptions config) =>
		config.Algorithm switch
		{
			RateLimitAlgorithm.TokenBucket => new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
			{
				TokenLimit = config.TokenLimit,
				ReplenishmentPeriod = config.ReplenishmentPeriod,
				TokensPerPeriod = config.TokensPerPeriod,
				AutoReplenishment = true,
			}),
			RateLimitAlgorithm.SlidingWindow => new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
			{
				PermitLimit = config.PermitLimit,
				Window = config.Window,
				SegmentsPerWindow = config.SegmentsPerWindow,
				AutoReplenishment = true,
			}),
			RateLimitAlgorithm.FixedWindow => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
			{
				PermitLimit = config.PermitLimit,
				Window = config.Window,
				AutoReplenishment = true,
			}),
			_ => new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = config.PermitLimit }),
		};

	[LoggerMessage(MiddlewareEventId.RateLimitPermitted, LogLevel.Debug,
		"Message type {MessageType} bypasses rate limiting")]
	private partial void LogBypassesRateLimiting(string messageType);

	[LoggerMessage(MiddlewareEventId.RateLimitRejected, LogLevel.Warning,
		"Rate limit exceeded for key {RateLimiterKey} processing message {MessageType}")]
	private partial void LogRateLimitExceeded(string rateLimiterKey, string messageType);

	[LoggerMessage(MiddlewareEventId.RateLimitLeaseAcquired, LogLevel.Debug,
		"Rate limit lease acquired for key {RateLimiterKey} processing message {MessageType}")]
	private partial void LogRateLimitLeaseAcquired(string rateLimiterKey, string messageType);

	private bool BypassesRateLimiting(IDispatchMessage message)
	{
		var messageType = message.GetType();

		if (messageType.GetCustomAttributes(typeof(BypassRateLimitingAttribute), inherit: true).Length != 0)
		{
			return true;
		}

		return _options.BypassRateLimitingForTypes?.Contains(messageType.Name) == true;
	}

	// The limit is a function of the key alone: the message type selects it and is part of the key,
	// so a partition's limit cannot depend on which message created it.
	private RateLimiter CreatePartitionLimiter(ThrottleKey key) =>
		CreateRateLimiter(key.Partition is { } partition
			? _options.PartitionLimits.GetValueOrDefault(partition) ?? _options.DefaultLimit
			: _options.MessageTypeLimits?.GetValueOrDefault(key.MessageType!.Name) ?? _options.DefaultLimit);

	// A selected partition is the whole key, as in ASP.NET Core's partitioned limiter: its limit is its own. The
	// default partition keeps the tenant and the message type, and the type selects the limit.
	private ThrottleKey SelectKey(IDispatchMessage message, IMessageContext context)
	{
		if (_options.PartitionKeySelector?.Invoke(message, context) is { Length: > 0 } partition)
		{
			return new ThrottleKey(partition, null, null);
		}

		var tenantId = _options.EnablePerTenantLimiting ? context.GetTenantId() : null;
		return new ThrottleKey(null, string.IsNullOrEmpty(tenantId) ? null : tenantId, message.GetType());
	}

	/// <summary>
	/// Identifies a partition: the message type, within a tenant when one applies.
	/// </summary>
	private readonly record struct ThrottleKey(string? Partition, string? TenantId, Type? MessageType)
	{
		/// <summary>
		/// The label reported in logs, activity tags and <see cref="RateLimitExceededException.RateLimiterKey"/>.
		/// It is a diagnostic label, not the partition key; the message type is reported alongside it.
		/// </summary>
		public override string ToString() =>
			Partition ?? (TenantId is null ? $"type:{MessageType!.Name}" : $"tenant:{TenantId}");
	}
}
