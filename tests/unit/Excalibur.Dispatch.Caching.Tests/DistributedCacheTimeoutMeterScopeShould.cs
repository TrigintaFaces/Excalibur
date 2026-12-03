// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Caching.Diagnostics;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// The latency bound placed around a distributed cache counts its timeouts on a meter from the
/// container's <see cref="IMeterFactory"/>. Resolving the factory optionally meant a host that had not
/// registered metrics itself got no timeout counter at all, so a backend timing out on every request
/// was invisible.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
public sealed class DistributedCacheTimeoutMeterScopeShould
{
	[Fact]
	public void Create_the_timeout_counter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		services.AddSingleton(new DispatchJsonSerializer());
		// A real backend; the in-process MemoryDistributedCache is deliberately not bounded.
		_ = services.AddSingleton(A.Fake<IDistributedCache>());
		services.AddDispatchCaching(o => o.CacheMode = CacheMode.Distributed);
		using var provider = services.BuildServiceProvider();

		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == DispatchCachingTelemetryConstants.MeterName && instrument.Name == "dispatch.cache.timeouts")
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		_ = provider.GetRequiredService<IDistributedCache>();

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the caching registration must register the container's meter factory");
		lock (meters)
		{
			meters.ShouldNotBeEmpty("the bounded cache must create its timeout counter");
			// The listener is process-wide, so other tests' containers may publish the same meter name too.
			meters.ShouldContain(m => ReferenceEquals(m.Scope, factory));
		}
	}
}
