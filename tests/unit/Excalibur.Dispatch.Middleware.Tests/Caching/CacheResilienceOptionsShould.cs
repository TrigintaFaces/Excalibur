// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Caching;

namespace Excalibur.Dispatch.Middleware.Tests.Caching;

/// <summary>
/// Unit tests for <see cref="CacheResilienceOptions"/> and related options.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class CacheResilienceOptionsShould : UnitTestBase
{
	[Fact]
	public void Create_WithDefaults_HasExpectedValues()
	{
		// Arrange & Act
		var options = new CacheResilienceOptions();

		// Assert
		options.EnableFallback.ShouldBeTrue();
		options.LogMetricsOnDisposal.ShouldBeTrue();
		options.CircuitBreaker.ShouldNotBeNull();
		options.TypeNameCache.ShouldNotBeNull();
	}

	[Fact]
	public void CircuitBreakerOptions_HasExpectedDefaults()
	{
		// Arrange & Act
		var options = new CacheCircuitBreakerOptions();

		// Assert -- Enabled is the only member the framework reads, so it is the only default worth
		// asserting. The five tuning properties that used to be checked here were removed: nothing acted
		// on them, so their "defaults" described no behaviour.
		options.Enabled.ShouldBeTrue();
	}

	[Fact]
	public void TypeNameCacheOptions_HasExpectedDefaults()
	{
		// Arrange & Act
		var options = new CacheTypeNameOptions();

		// Assert
		options.MaxCacheSize.ShouldBe(10_000);
		options.CacheTtl.ShouldBe(TimeSpan.FromHours(1));
	}

	[Fact]
	public void EnableFallback_CanBeDisabled()
	{
		// Arrange
		var options = new CacheResilienceOptions { EnableFallback = false };

		// Assert
		options.EnableFallback.ShouldBeFalse();
	}

	[Fact]
	public void LogMetricsOnDisposal_CanBeDisabled()
	{
		// Arrange
		var options = new CacheResilienceOptions { LogMetricsOnDisposal = false };

		// Assert
		options.LogMetricsOnDisposal.ShouldBeFalse();
	}

	[Fact]
	public void CircuitBreaker_CanBeDisabled()
	{
		// Arrange -- Enabled is the only member the framework reads; the five tuning properties this arm
		// used to set were removed because nothing acted on them. Tuning is configured on the core
		// CircuitBreakerOptions that the injected ICircuitBreakerPolicy is actually built from.
		var options = new CacheCircuitBreakerOptions { Enabled = false };

		// Assert
		options.Enabled.ShouldBeFalse();
	}

	[Fact]
	public void TypeNameCache_CanBeConfigured()
	{
		// Arrange
		var options = new CacheTypeNameOptions
		{
			MaxCacheSize = 50_000,
			CacheTtl = TimeSpan.FromHours(2),
		};

		// Assert
		options.MaxCacheSize.ShouldBe(50_000);
		options.CacheTtl.ShouldBe(TimeSpan.FromHours(2));
	}
}
