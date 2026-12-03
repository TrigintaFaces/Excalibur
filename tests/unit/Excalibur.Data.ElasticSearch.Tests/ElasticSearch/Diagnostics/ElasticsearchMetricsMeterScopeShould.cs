// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.Monitoring;

using Microsoft.Extensions.Configuration;

using Tests.Shared.Helpers;

namespace Excalibur.Data.Tests.ElasticSearch.Diagnostics;

/// <summary>
/// <see cref="ElasticsearchMetrics"/> takes its meter from the container's
/// <see cref="System.Diagnostics.Metrics.IMeterFactory"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class ElasticsearchMetricsMeterScopeShould
{
	[Fact]
	public void Create_its_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddElasticsearchMonitoring(new ConfigurationBuilder().Build());
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<ElasticsearchMetrics>();

		provider.ShouldBeCreatedByTheContainersFactory("Excalibur.Data.ElasticSearch");
	}
}
