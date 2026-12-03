// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Diagnostics;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Diagnostics;

/// <summary>
/// <see cref="DispatchTelemetryOptions.GlobalTags"/> reaches the sources and meters the provider hands out,
/// resolved through the real registration.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class DispatchTelemetryGlobalTagsShould
{
	[Fact]
	public void TagEveryActivitySourceAndMeterWithTheConfiguredTags()
	{
		using var services = Build(options => options.GlobalTags["deployment.environment"] = "staging");
		var provider = services.GetRequiredService<IDispatchTelemetryProvider>();

		var source = provider.GetActivitySource("Tagged.Component");
		var meter = provider.GetMeter("Tagged.Component");

		source.Tags.ShouldNotBeNull();
		source.Tags.ShouldContain(new KeyValuePair<string, object?>("deployment.environment", "staging"));
		meter.Tags.ShouldNotBeNull();
		meter.Tags.ShouldContain(new KeyValuePair<string, object?>("deployment.environment", "staging"));
	}

	[Fact]
	public void TagTheSourceHandedOutWhenTracingIsDisabled()
	{
		using var services = Build(options =>
		{
			options.EnableTracing = false;
			options.GlobalTags["deployment.environment"] = "staging";
		});

		var source = services.GetRequiredService<IDispatchTelemetryProvider>().GetActivitySource("Tagged.Component");

		source.Tags.ShouldNotBeNull();
		source.Tags.ShouldContain(new KeyValuePair<string, object?>("deployment.environment", "staging"));
	}

	[Fact]
	public void LeaveSourcesAndMetersUntaggedWhenNoneAreConfigured()
	{
		using var services = Build(static _ => { });
		var provider = services.GetRequiredService<IDispatchTelemetryProvider>();

		provider.GetActivitySource("Untagged.Component").Tags.ShouldBeNull();
		(provider.GetMeter("Untagged.Component").Tags ?? []).ShouldBeEmpty();
	}

	private static ServiceProvider Build(Action<DispatchTelemetryOptions> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddDispatchTelemetry(configure);
		return services.BuildServiceProvider();
	}
}
