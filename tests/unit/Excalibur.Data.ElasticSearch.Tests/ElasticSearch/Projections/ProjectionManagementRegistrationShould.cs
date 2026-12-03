// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;

using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Projections;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Data.Tests.ElasticSearch.Projections;

/// <summary>
/// The projection-management registration, taken alone through the real container.
/// </summary>
/// <remarks>
/// Every other arm that resolves these services calls the index-management registration first, which is
/// what supplies the alias manager. A host that calls only the projection-management registration is the
/// case none of them built, and it is the one a consumer writes from the method's name.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class ProjectionManagementRegistrationShould
{
	private static ServiceCollection Host()
	{
		var services = new ServiceCollection();
#pragma warning disable CA2000 // Owned by the container for the lifetime of the arm.
		services.AddSingleton(new ElasticsearchClient(
			new ElasticsearchClientSettings(new Uri("http://localhost:9200"))));
#pragma warning restore CA2000
		_ = services.AddLogging();
		_ = services.AddMetrics();
		return services;
	}

	/// <summary>
	/// Start-up validation is on, as it is for a host in the Development environment: a registered
	/// service whose constructor cannot be satisfied refuses the build.
	/// </summary>
	[Fact]
	public void Build_and_resolve_every_service_it_registers_without_an_index_management_call()
	{
		var services = Host();
		_ = services.AddElasticSearchProjectionManagement(new ConfigurationBuilder().Build());

		using var provider = services.BuildServiceProvider(
			new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

		provider.GetRequiredService<ISchemaEvolutionHandler>().ShouldNotBeNull();
		provider.GetRequiredService<IProjectionRebuildManager>().ShouldNotBeNull();
		provider.GetRequiredService<IProjectionErrorHandler>().ShouldNotBeNull();
		provider.GetRequiredService<IEventualConsistencyTracker>().ShouldNotBeNull();
	}

	/// <summary>
	/// The alias manager is added only when absent, so one a host registered first is the one used.
	/// </summary>
	[Fact]
	public void Keep_an_alias_manager_the_host_registered_first()
	{
		var services = Host();
		var mine = A.Fake<IIndexAliasManager>();
		services.AddSingleton(mine);
		_ = services.AddElasticSearchProjectionManagement(new ConfigurationBuilder().Build());

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IIndexAliasManager>().ShouldBeSameAs(mine);
	}
}
