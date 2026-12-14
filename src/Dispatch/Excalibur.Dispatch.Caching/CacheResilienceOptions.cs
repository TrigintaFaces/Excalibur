// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.Dispatch.Caching;

/// <summary>
/// Configuration options for cache resilience features including circuit breaker and memory limits.
/// </summary>
public sealed class CacheResilienceOptions
{
	/// <summary>
	/// Gets or sets the circuit breaker configuration for cache operations.
	/// </summary>
	/// <value>Circuit breaker configuration for cache operations.</value>
	public CacheCircuitBreakerOptions CircuitBreaker { get; set; } = new();

	/// <summary>
	/// Gets or sets the type name cache configuration.
	/// </summary>
	/// <value>Type name cache configuration.</value>
	public CacheTypeNameOptions TypeNameCache { get; set; } = new();

	/// <summary>
	/// Gets or sets a value indicating whether to enable fallback to direct routing when cache fails. Default is true.
	/// </summary>
	/// <value><see langword="true"/> if fallback to direct routing should be enabled when cache fails; otherwise, <see langword="false"/>.</value>
	public bool EnableFallback { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether to log performance metrics on disposal. Default is true.
	/// </summary>
	/// <value><see langword="true"/> if performance metrics should be logged on disposal; otherwise, <see langword="false"/>.</value>
	public bool LogMetricsOnDisposal { get; set; } = true;
}

/// <summary>
/// Circuit breaker configuration for cache resilience.
/// </summary>
public sealed class CacheCircuitBreakerOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether the circuit breaker is enabled. Default is true.
	/// </summary>
	/// <value><see langword="true"/> if the circuit breaker is enabled; otherwise, <see langword="false"/>.</value>
	public bool Enabled { get; set; } = true;

	// TUNING LIVES ON THE POLICY, NOT HERE, AND THIS TYPE USED TO CLAIM OTHERWISE.
	//
	// Five tuning properties were removed: FailureThreshold, FailureWindow, BreakDuration,
	// HalfOpenTestLimit and HalfOpenSuccessThreshold. Nothing read any of them. The only members of this
	// type the framework reads are Enabled -- at CachingMiddleware.cs:896 and
	// TimeoutDistributedCache.cs:222 -- and the STATE of an injected ICircuitBreakerPolicy, which
	// Excalibur.Dispatch.Resilience.Polly builds from the core Excalibur.Dispatch.Options.Resilience
	// .CircuitBreakerOptions. So a consumer who set FailureThreshold here got the core policy's threshold
	// instead, silently, and had no way to tell.
	//
	// They were also the only circuit-breaker vocabulary in the framework that diverged from Polly's
	// (FailureWindow against SamplingDuration, which 16 files use to this one; FailureThreshold against
	// ConsecutiveFailureThreshold, 8 files to 2). RENAMING them was considered and refused: it would have
	// spent a breaking change on the spelling of a no-op, and a conforming-looking dead vocabulary is
	// harder to notice than a divergent one. Removing them deletes the divergence instead of dressing it.
	//
	// To tune a cache circuit breaker, configure the core CircuitBreakerOptions that the policy actually
	// reads. Enabled stays because it is read, and it is the one switch that belongs to the cache.
}

/// <summary>
/// Type name cache configuration for cache resilience.
/// </summary>
public sealed class CacheTypeNameOptions
{
	/// <summary>
	/// Gets or sets the maximum number of type names to cache. Prevents unbounded memory growth. Default is 10,000.
	/// </summary>
	/// <value>The maximum number of type names to cache.</value>
	[Range(100, 1_000_000)]
	public int MaxCacheSize { get; set; } = 10_000;

	/// <summary>
	/// Gets or sets the TTL for cached type names. Default is 1 hour.
	/// </summary>
	/// <value>The TTL for cached type names.</value>
	public TimeSpan CacheTtl { get; set; } = TimeSpan.FromHours(1);
}
