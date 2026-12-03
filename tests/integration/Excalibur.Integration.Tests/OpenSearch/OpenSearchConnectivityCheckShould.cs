// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.OpenSearch;
using Excalibur.Data.OpenSearch.Projections;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using OpenSearch.Client;

namespace Excalibur.Integration.Tests.OpenSearch;

/// <summary>
/// The start-up connectivity check against a real OpenSearch node, for each host shape that has a client: it passes
/// when the node its stores are configured with answers, and fails when that node does not. The two are run on
/// hosts that differ only in the node address, so a check that asked some other node, or none, fails one of them.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Database", "OpenSearch")]
[Trait("Component", "Projections")]
[Collection(OpenSearchTestCollection.CollectionName)]
public sealed class OpenSearchConnectivityCheckShould(OpenSearchContainerFixture fixture)
{
	private const string NothingListens = "http://127.0.0.1:1";

	[Theory]
	[InlineData("projections only")]
	[InlineData("concrete client")]
	[InlineData("client interface")]
	public async Task PassWhenTheConfiguredNodeAnswers_AndFailWhenItDoesNot(string shape)
	{
		fixture.Available.ShouldBeTrue(fixture.SkipReason);

		using (var reachable = Build(shape, fixture.Endpoint.ToString()))
		{
			await reachable.VerifyOpenSearchConnectivityAsync();
		}

		using var unreachable = Build(shape, NothingListens);
		var failure = await Should.ThrowAsync<InvalidOperationException>(() => unreachable.VerifyOpenSearchConnectivityAsync());
		failure.Message.ShouldContain("not reachable");
	}

	private static IHost Build(string shape, string node) =>
		new HostBuilder()
			.ConfigureServices(services =>
			{
				switch (shape)
				{
					case "projections only":
						_ = services.AddOpenSearchProjections(node, projections => projections.Add<TestOpenSearchProjection>());
						break;
					case "concrete client":
						_ = services.AddSingleton(new OpenSearchClient(new ConnectionSettings(new Uri(node))));
						break;
					default:
						_ = services.AddSingleton<IOpenSearchClient>(new OpenSearchClient(new ConnectionSettings(new Uri(node))));
						break;
				}
			})
			.Build();
}
