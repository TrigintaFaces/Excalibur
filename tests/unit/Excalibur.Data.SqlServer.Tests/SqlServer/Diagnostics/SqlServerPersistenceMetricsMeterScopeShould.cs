// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.SqlServer.Persistence;

using Tests.Shared.Helpers;

namespace Excalibur.Data.Tests.SqlServer.Diagnostics;

/// <summary>
/// <see cref="SqlServerPersistenceMetrics"/> takes its meter from the container's
/// <see cref="System.Diagnostics.Metrics.IMeterFactory"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class SqlServerPersistenceMetricsMeterScopeShould
{
	[Fact]
	public void Create_its_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSqlServerPersistence(static o => o.ConnectionString = "Server=localhost;Database=meter_scope;Integrated Security=true;TrustServerCertificate=true");
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<SqlServerPersistenceMetrics>();

		provider.ShouldBeCreatedByTheContainersFactory("Excalibur.Data.SqlServer.Persistence");
	}
}
