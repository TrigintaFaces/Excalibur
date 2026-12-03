// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Caching.Diagnostics;

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// The tag tracker <c>AddDispatchCaching</c> registers takes its meter from the container's
/// <see cref="System.Diagnostics.Metrics.IMeterFactory"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
public sealed class InMemoryCacheTagTrackerMeterScopeShould
{
	[Fact]
	public void Create_its_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatchCaching();
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<ICacheTagTracker>().ShouldBeOfType<InMemoryCacheTagTracker>();

		provider.ShouldBeCreatedByTheContainersFactory(DispatchCachingTelemetryConstants.MeterName);
	}
}
