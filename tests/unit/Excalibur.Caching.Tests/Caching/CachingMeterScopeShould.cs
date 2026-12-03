// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Caching.AdaptiveTtl;
using Excalibur.Caching.Diagnostics;
using Excalibur.Caching.Projections;

using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Distributed;

using Tests.Shared.Helpers;

namespace Excalibur.Tests.Caching;

/// <summary>
/// The caching instruments come from the container's <see cref="System.Diagnostics.Metrics.IMeterFactory"/>, so
/// two hosts in one process do not share them.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
public sealed class CachingMeterScopeShould
{
	[Fact]
	public void Create_adaptive_ttl_instruments_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDistributedMemoryCache();
		_ = services.AddAdaptiveTtlCache();
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<IDistributedCache>().ShouldBeOfType<AdaptiveTtlCache>();

		provider.ShouldBeCreatedByTheContainersFactory(CachingTelemetryConstants.MeterName);
	}

	[Fact]
	public void Create_projection_invalidation_instruments_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDistributedMemoryCache();
		_ = services.AddSingleton(A.Fake<ICacheInvalidationService>());
		_ = services.AddExcaliburProjectionCaching();
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<IProjectionCacheInvalidator>();

		provider.ShouldBeCreatedByTheContainersFactory(CachingTelemetryConstants.MeterName);
	}
}
