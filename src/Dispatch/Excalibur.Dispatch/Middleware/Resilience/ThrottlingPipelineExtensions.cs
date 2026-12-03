// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch;

namespace Microsoft.Extensions.DependencyInjection;
/// <summary>
/// Extension methods for adding throttling middleware to the dispatch pipeline.
/// </summary>
public static class ThrottlingPipelineExtensions
{
	/// <summary>
	/// Adds throttling middleware to the dispatch pipeline to protect the system from excessive message processing.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// The throttling middleware enforces configurable rate limits to protect the system
	/// from excessive message processing and prevent resource exhaustion. It supports
	/// per-message-type, per-tenant, and global rate limiting with multiple algorithms
	/// (token bucket, sliding window, fixed window, concurrency).
	/// </para>
	/// <para>
	/// To rate-limit per user, API key or client IP, set <c>RateLimitingOptions.PartitionKeySelector</c> to one of
	/// the keys in <c>RateLimitPartitionKeys</c>.
	/// </para>
	/// <para>
	/// Throttling options must be configured separately via
	/// <c>services.Configure&lt;RateLimitingOptions&gt;()</c>. This method only adds the
	/// middleware to the pipeline.
	/// </para>
	/// <para>
	/// Recommended pipeline order:
	/// <code>
	/// builder.UseExceptionMapping()
	///        .UseAuthentication()
	///        .UseAuthorization()
	///        .UseValidation()
	///        .UseThrottling()   // Before retry to prevent retry amplification
	///        .UseRetry()
	///        .UseCircuitBreaker();
	/// </code>
	/// </para>
	/// </remarks>
	public static IDispatchBuilder UseThrottling(this IDispatchBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		return builder.UseMiddleware<ThrottlingMiddleware>();
	}
}
