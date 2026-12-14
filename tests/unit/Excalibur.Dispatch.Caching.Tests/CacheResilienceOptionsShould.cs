// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Caching;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// Unit tests for <see cref="CacheResilienceOptions"/> class.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
[Trait("Feature", "Resilience")]
public sealed class CacheResilienceOptionsShould : UnitTestBase
{
	[Fact]
	public void HaveCircuitBreakerEnabled_ByDefault()
	{
		// Arrange & Act
		var options = new CacheResilienceOptions();

		// Assert
		options.CircuitBreaker.Enabled.ShouldBeTrue();
	}

	// REMOVED: five arms asserting the DEFAULTS of CacheCircuitBreakerOptions.FailureThreshold,
	// FailureWindow, BreakDuration, HalfOpenTestLimit and HalfOpenSuccessThreshold. Nothing in the
	// framework read any of them -- the cache circuit breaker's tuning comes from the core
	// CircuitBreakerOptions that Excalibur.Dispatch.Resilience.Polly builds the policy from -- so these
	// arms asserted defaults that were never applied to any breaker. They could not be flipped, only
	// removed with the properties. CacheCircuitBreakerOptions.Enabled IS read, and its arms remain.

	[Fact]
	public void HaveMaxTypeNameCacheSizeOf10000_ByDefault()
	{
		// Arrange & Act
		var options = new CacheResilienceOptions();

		// Assert
		options.TypeNameCache.MaxCacheSize.ShouldBe(10_000);
	}

	[Fact]
	public void HaveOneHourTypeNameCacheTtl_ByDefault()
	{
		// Arrange & Act
		var options = new CacheResilienceOptions();

		// Assert
		options.TypeNameCache.CacheTtl.ShouldBe(TimeSpan.FromHours(1));
	}

	[Fact]
	public void HaveFallbackEnabled_ByDefault()
	{
		// Arrange & Act
		var options = new CacheResilienceOptions();

		// Assert
		options.EnableFallback.ShouldBeTrue();
	}

	[Fact]
	public void HaveLogMetricsOnDisposalEnabled_ByDefault()
	{
		// Arrange & Act
		var options = new CacheResilienceOptions();

		// Assert
		options.LogMetricsOnDisposal.ShouldBeTrue();
	}

	[Fact]
	public void AllowSettingCircuitBreakerEnabled()
	{
		// Act
		var options = new CacheResilienceOptions();
		options.CircuitBreaker.Enabled = false;

		// Assert
		options.CircuitBreaker.Enabled.ShouldBeFalse();
	}

	// REMOVED with the properties: three arms asserting that the removed tuning properties were
	// SETTABLE. A set-then-read arm on an auto-property asserts the compiler, not the framework -- it
	// passes whether or not anything acts on the value, which is why five of these existed beside five
	// default-value arms for a breaker none of them configured.
}
