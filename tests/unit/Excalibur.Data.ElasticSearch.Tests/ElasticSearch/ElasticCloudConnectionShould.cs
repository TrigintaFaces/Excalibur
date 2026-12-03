// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

namespace Excalibur.Data.Tests.ElasticSearch;

/// <summary>
/// A configured Elastic Cloud identifier is decoded into the deployment's address, not used as an address itself,
/// and is refused without the credentials a cloud deployment requires.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class ElasticCloudConnectionShould
{
	// An Elastic Cloud identifier is "<name>:" followed by Base64 of "<host>$<elasticsearch id>$<kibana id>".
	private static readonly string CloudId =
		"my-deployment:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("cloud.example.test$es0123$kb4567"));

	[Fact]
	public void ConnectToTheDeploymentTheCloudIdNames()
	{
		using var provider = Provider(new()
		{
			["ElasticSearch:CloudId"] = CloudId,
			["ElasticSearch:Connection:ApiKey"] = "an-api-key",
		});

		var node = provider.GetRequiredService<ElasticsearchClient>().ElasticsearchClientSettings.NodePool.Nodes.ShouldHaveSingleItem();

		node.Uri.Scheme.ShouldBe("https");
		node.Uri.Host.ShouldBe("es0123.cloud.example.test");
	}

	[Fact]
	public void RefuseACloudIdWithoutCredentials_NamingTheSettingsThatSupplyThem()
	{
		using var provider = Provider(new() { ["ElasticSearch:CloudId"] = CloudId });

		var failure = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<ElasticsearchClient>());

		failure.Message.ShouldContain("CloudId");
		failure.Message.ShouldContain("ApiKey");
	}

	[Fact]
	public void StillConnectToAConfiguredUrl_WithoutCredentials()
	{
		// Liveness for the refusal above: it concerns a cloud identifier only.
		using var provider = Provider(new() { ["ElasticSearch:Url"] = "http://localhost:9200" });

		provider.GetRequiredService<ElasticsearchClient>().ElasticsearchClientSettings.NodePool.Nodes
			.ShouldHaveSingleItem().Uri.ShouldBe(new Uri("http://localhost:9200"));
	}

	[Fact]
	public void RefuseABuilderCloudIdWithoutCredentials_WhenTheServicesAreRegistered()
	{
		var failure = Should.Throw<InvalidOperationException>(() =>
			new ServiceCollection().AddExcaliburElasticSearch(es => es.CloudId(CloudId)));

		failure.Message.ShouldContain("credentials");
	}

	[Fact]
	public void ConnectToTheDeploymentABuilderCloudIdNames_WhenItIsGivenCredentials()
	{
		var services = new ServiceCollection();
		_ = services.AddExcaliburElasticSearch(es => es.CloudId(CloudId, new ApiKey("an-api-key")));
		using var provider = services.BuildServiceProvider();

		var node = provider.GetRequiredService<ElasticsearchClient>().ElasticsearchClientSettings.NodePool.Nodes.ShouldHaveSingleItem();

		node.Uri.Scheme.ShouldBe("https");
		node.Uri.Host.ShouldBe("es0123.cloud.example.test");
	}

	private static ServiceProvider Provider(Dictionary<string, string?> settings)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddElasticsearchServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), registry: null);
		return services.BuildServiceProvider();
	}
}
